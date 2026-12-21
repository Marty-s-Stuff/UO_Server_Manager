using System;
using System.Buffers;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using Server.Accounting;
using Server.Logging;
using Server.Network;

namespace Server.ClaudeUO;

/// <summary>
/// The shard's half of the ClaudeUO login server. The login server checks the password, then asks here over the
/// control channel for a one-time id for that account; the client brings the id back through the login server,
/// which relays the game connection from 127.0.0.1. The shard never sees a password: accounts made here get a
/// random one, and their access level follows the login server's.
/// </summary>
public static class LoginLink
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(LoginLink));
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    // ModernUO's auth-id window is internal to UOContent. Reached by reflection so no ModernUO file needs a hook;
    // if an upstream merge renames it, vouches fail with this message instead of the build breaking.
    private static readonly Func<IAccount, IPAddress, ClientVersion, int> _register =
        typeof(IncomingAccountPackets).GetMethod("RegisterAuthId", BindingFlags.NonPublic | BindingFlags.Static)
            ?.CreateDelegate<Func<IAccount, IPAddress, ClientVersion, int>>();

    /// <summary>
    /// A hosted shard sits behind the login server, so a password login typed straight at its port (0x80) is refused:
    /// otherwise anyone reaching the port could skip the login server's accounts, bans and lockouts. Vouched players
    /// never send 0x80 here (the login server answers it), only the 0x91 game login with their one-time id.
    /// Runs in Initialize so it replaces UOContent's handler, which is registered in Configure.
    /// </summary>
    public static unsafe void Initialize()
    {
        if (ServerConfiguration.GetSetting("claudeuo.loginServerOnly", false))
        {
            IncomingPackets.Register(0x80, &RefuseDirectLogin, 62, outgameOnly: true);
        }
    }

    private static void RefuseDirectLogin(NetState state, SpanReader reader)
    {
        logger.Information("Login: {NetState} direct login refused; players log in through the login server", state);
        state.SendAccountLoginRejected(ALRReason.BadComm);
        state.Disconnect("Direct login refused: this shard is behind the login server.");
    }

    /// <summary>"vouch &lt;username&gt; &lt;accessLevel&gt; &lt;client version&gt;" from the control channel thread.</summary>
    public static string Vouch(string args)
    {
        // The version is the four numbers of the client's 0xEF seed, as the login server read them.
        var parts = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var v = parts.Length == 3 ? Array.ConvertAll(parts[2].Split('.'), s => int.TryParse(s, out var n) ? n : -1) : [];
        if (v.Length != 4 || Array.IndexOf(v, -1) >= 0 || !Enum.TryParse<AccessLevel>(parts[1], true, out var level))
        {
            return "error usage: vouch <username> <accessLevel> <a.b.c.d version>";
        }

        if (_register == null)
        {
            return "error this ModernUO has no RegisterAuthId; LoginLink needs updating";
        }

        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Core.LoopContext.Post(() => reply.SetResult(Issue(parts[0], level, new ClientVersion(v[0], v[1], v[2], v[3]))));
        return reply.Task.Wait(Timeout) ? reply.Task.Result : "error the game loop is busy";
    }

    // On the loop: accounts and the auth-id window are game state.
    private static string Issue(string username, AccessLevel level, ClientVersion version)
    {
        if (Accounts.GetAccount(username) is not Account account)
        {
            account = new Account(username, Guid.NewGuid().ToString("N"));
            logger.Information("Login server: account {Username} made on first entry", username);
        }

        if (account.Banned)
        {
            return "error banned on this shard";
        }

        account.AccessLevel = level;
        return $"ok {_register(account, IPAddress.Loopback, version)}";
    }
}
