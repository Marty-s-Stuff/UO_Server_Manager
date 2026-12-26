using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace ClaudeUO.Host;

/// <summary>
/// Step 9b: the login server in front of every shard. Players log in here (accounts live only here), pick a shard
/// from the list, and the picked shard is asked over its control channel for a one-time id ("vouch"). The client
/// then reconnects here with that id and is relayed to the shard, which listens on 127.0.0.1 only.
/// Its own background program, so closing the panel never stops logins; stopping it drops everyone playing.
/// </summary>
public static class LoginServer
{
    // PublicAddress: what friends type to reach this PC (a Tailscale name, say); empty = Address.
    public sealed record Settings(string Address = "127.0.0.1", int Port = 8443, int SignupPort = 8444, string PublicAddress = "")
    {
        [JsonIgnore]
        public string FriendsAddress => PublicAddress.Length > 0 ? PublicAddress : Address;

        // The sign-up page's address for invite links when it sits behind a proxy (https://signup.example.com);
        // empty = http://FriendsAddress:SignupPort.
        public string SignupUrl { get; init; } = "";

        // true: the sign-up page makes accounts only with an invite code. Read on every sign-up, like RequestAccounts.
        public bool InviteOnly { get; init; }

        // true: the sign-up page asks for an account instead of making one. The account waits, locked, until the
        // operator answers the email sent to ApproverEmail (empty = the sending mailbox). Read on every sign-up, so a
        // change to login.json takes effect without a restart.
        public bool RequestAccounts { get; init; }
        public string ApproverEmail { get; init; } = "";

        // true: a name and password typed in the game client that match no account make one, at Player level, as plain
        // ModernUO does. AutoCreatePerAddress caps how many one address may make in a day, so the open port can't be
        // used to flood accounts. Read at each such login, so a change takes effect without a restart.
        public bool AutoCreateAccounts { get; init; }
        public int AutoCreatePerAddress { get; init; } = 2;

        // Backups of accounts and settings (LoginBackups): same times and keep count as a shard's, default daily.
        public HostSettings.BackupSettings Backups { get; init; } = new();
    }
    // Email: where a lost-password link goes; empty for accounts made in the panel.
    public sealed record Account(string Username, string Password, string AccessLevel, bool Banned, string Email = "");

    // ModernUO's AccessLevel names, lowest first.
    public static readonly string[] Levels = ["Player", "Counselor", "GameMaster", "Seer", "Administrator", "Developer", "Owner"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    // Same settings as ModernUO's Argon2PasswordProtection, so a hash means the same thing on both sides.
    private static readonly Argon2PasswordHasher Hasher = new(time: 1, memory: 16384, parallel: 1,
        type: Argon2Type.Argon2id, rng: RandomNumberGenerator.Create());

    private static readonly ConcurrentDictionary<int, (Shard Shard, DateTime Expires)> Passes = new();
    private static readonly ConcurrentDictionary<string, (int Fails, DateTime Until)> Tries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock AccountsLock = new();

    public static string Folder(string root) => Path.Join(root, "login");
    private static string SettingsFile(string root) => Path.Join(Folder(root), "login.json");
    private static string AccountsFile(string root) => Path.Join(Folder(root), "accounts.json");
    private static string LockFile(string root) => Path.Join(Folder(root), "login.lock");
    private static string PidFile(string root) => Path.Join(Folder(root), "login.pid");
    public static string LogFile(string root) => Path.Join(Folder(root), "login.log");

    public static Settings LoadSettings(string root) =>
        File.Exists(SettingsFile(root)) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsFile(root)), Json)! : new Settings();

    public static void SaveSettings(string root, Settings settings)
    {
        if (!IPAddress.TryParse(settings.Address, out _))
        {
            throw new HostException($"not an IP address: {settings.Address}");
        }

        if (settings.Port == settings.SignupPort)
        {
            throw new HostException("the game port and the sign-up port must differ");
        }

        if (settings.PublicAddress.Any(char.IsWhiteSpace))
        {
            throw new HostException("the address friends use can't have spaces");
        }

        if (settings.SignupUrl.Length > 0 && !(Uri.TryCreate(settings.SignupUrl, UriKind.Absolute, out var url) &&
            url.Scheme is "http" or "https" && url.Query.Length == 0 && url.Fragment.Length == 0))
        {
            throw new HostException("the sign-up link must be a web address such as https://signup.example.com");
        }

        if (settings.AutoCreatePerAddress is < 1 or > 100)
        {
            throw new HostException("allow 1 to 100 new accounts per address a day");
        }

        // Same rule as the live-server guard, which only guards shards: the login server must keep off them too.
        var rules = JsonNode.Parse(File.ReadAllText(Path.Join(Updates.BuildFolder(root), "Data", "claudeuo", "live-guard.json")))!;
        foreach (var port in new[] { settings.Port, settings.SignupPort })
        {
            if (port is < 1024 or > 65535)
            {
                throw new HostException("pick ports between 1024 and 65535");
            }

            if (rules["forbiddenPorts"]!.AsArray().Any(p => p!.GetValue<int>() == port))
            {
                throw new HostException($"port {port} belongs to a live server");
            }

            if (Shards(root).Any(s => s.GamePort() == port))
            {
                throw new HostException($"port {port} is a shard's game port");
            }
        }

        Directory.CreateDirectory(Folder(root));
        File.WriteAllText(SettingsFile(root), JsonSerializer.Serialize(settings, Json));
    }

    public static List<Account> LoadAccounts(string root) =>
        File.Exists(AccountsFile(root)) ? JsonSerializer.Deserialize<List<Account>>(File.ReadAllText(AccountsFile(root)), Json) ?? [] : [];

    /// <summary>Adds an account, or changes one: a null argument keeps that part as it is.</summary>
    public static void SetAccount(string root, string username, string? password, string? level, bool? banned, bool mustBeNew, string? email = null)
    {
        if (username.Length is < 1 or > 30 || !username.All(char.IsAsciiLetterOrDigit))
        {
            throw new HostException("an account name is 1-30 letters or digits");
        }

        // The UO client sends at most 30 ASCII characters for a password.
        if (password != null && (password.Length is < 6 or > 30 || !password.All(c => c is > ' ' and <= '~')))
        {
            throw new HostException("a password is 6-30 characters, no spaces");
        }

        if (level != null && !Levels.Contains(level))
        {
            throw new HostException($"unknown access level {level}; use one of: {string.Join(", ", Levels)}");
        }

        lock (AccountsLock)
        {
            var list = LoadAccounts(root);
            var i = list.FindIndex(a => a.Username.Equals(username, StringComparison.OrdinalIgnoreCase));
            if (i >= 0 && mustBeNew)
            {
                throw new HostException($"account {username} already exists");
            }

            if (i < 0 && (password == null || !mustBeNew))
            {
                throw new HostException($"no account {username}");
            }

            var old = i >= 0 ? list[i] : new Account(username, "", "Player", false);
            var updated = new Account(old.Username, password != null ? Hasher.Hash(password) : old.Password,
                level ?? old.AccessLevel, banned ?? old.Banned, email ?? old.Email);
            if (i >= 0)
            {
                list[i] = updated;
            }
            else
            {
                list.Add(updated);
            }

            Directory.CreateDirectory(Folder(root));
            File.WriteAllText(AccountsFile(root), JsonSerializer.Serialize(list, Json));
        }

        // A new password also lifts a wrong-password lockout.
        if (password != null)
        {
            Tries.TryRemove(username, out _);
        }
    }

    public static void RemoveAccount(string root, string username)
    {
        lock (AccountsLock)
        {
            var list = LoadAccounts(root);
            if (list.RemoveAll(a => a.Username.Equals(username, StringComparison.OrdinalIgnoreCase)) == 0)
            {
                throw new HostException($"no account {username}");
            }

            File.WriteAllText(AccountsFile(root), JsonSerializer.Serialize(list, Json));
        }
    }

    /// <summary>True while a login server holds the lock (released by the OS if it dies).</summary>
    public static bool IsRunning(string root)
    {
        try
        {
            using var probe = new FileStream(LockFile(root), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    public static int Start(string root)
    {
        if (IsRunning(root))
        {
            throw new HostException("the login server is already running");
        }

        Process.Start(Program.Background(["login", "run", "--background"]));

        for (var i = 0; i < 50 && !IsRunning(root); i++)
        {
            Thread.Sleep(100);
        }

        if (!IsRunning(root))
        {
            throw new HostException($"the login server did not start; see {LogFile(root)}");
        }

        Console.WriteLine($"Login server starting in the background on port {LoadSettings(root).Port}.");
        return 0;
    }

    // Nothing to save (accounts are written as they change), so stopping is ending the process.
    public static int Stop(string root)
    {
        if (!IsRunning(root))
        {
            throw new HostException("the login server is not running");
        }

        using var process = Process.GetProcessById(int.Parse(File.ReadAllText(PidFile(root))));
        if (!process.ProcessName.Equals("uosm", StringComparison.OrdinalIgnoreCase))
        {
            throw new HostException("the login server's process id is stale; stop it from its own window");
        }

        // With its tree: in the background that is the watcher and the server it runs.
        process.Kill(true);
        process.WaitForExit(5000);
        Console.WriteLine("Login server stopped.");
        return 0;
    }

    /// <summary>
    /// Takes the lock and pid file, and runs the backup schedule: in the foreground server, or in the background
    /// watcher (so a server restart after a crash doesn't restart the schedule).
    /// </summary>
    private static FileStream Hold(string root)
    {
        Directory.CreateDirectory(Folder(root));
        var hold = new FileStream(LockFile(root), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        File.WriteAllText(PidFile(root), Environment.ProcessId.ToString());
        LoginBackups.StartSchedule(root, text => Log(root, text));
        return hold;
    }

    public static int Run(string root)
    {
        using var hold = Hold(root);
        return Listen(root);
    }

    /// <summary>
    /// The background login server: a watcher that runs the server as a child ("login serve") and starts it again if
    /// it dies. Up to 5 quick deaths in a row (each within a minute of starting) before it gives up, waiting
    /// 5, 10, 20, 40 s between them, so a server that can't start (its port taken, say) doesn't spin.
    /// Stop kills the watcher with its child.
    /// </summary>
    public static int Watch(string root)
    {
        using var hold = Hold(root);
        new Thread(() => Alerts.WatchDisk(root)) { IsBackground = true, Name = "disk check" }.Start();
        var quickDeaths = 0;
        while (true)
        {
            var started = DateTime.UtcNow;
            using (var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["login", "serve", Environment.ProcessId.ToString()])
                       { UseShellExecute = false, CreateNoWindow = true })!)
            {
                child.WaitForExit();
                quickDeaths = DateTime.UtcNow - started < TimeSpan.FromMinutes(1) ? quickDeaths + 1 : 0;
                if (quickDeaths > 5)
                {
                    Log(root, $"login server died {quickDeaths - 1} times in a row soon after starting (last exit code {child.ExitCode}); giving up");
                    Alerts.Send(root, $"the login server died {quickDeaths - 1} times in a row and is DOWN: nobody can log in. Start it again from the panel's Login server page.").Wait(TimeSpan.FromSeconds(60));
                    return 1;
                }

                var delay = quickDeaths == 0 ? 0 : 5 << (quickDeaths - 1);
                Log(root, $"login server stopped unexpectedly (exit code {child.ExitCode}); starting it again in {delay}s");
                Alerts.Send(root, $"the login server stopped unexpectedly (exit code {child.ExitCode}); everyone playing was disconnected. It starts again in {delay}s.");
                Thread.Sleep(TimeSpan.FromSeconds(delay));
            }
        }
    }

    /// <summary>The watcher's child. Ends with its watcher, so a killed watcher never leaves a server it can't stop.</summary>
    public static int Serve(string root, int watcherPid)
    {
        var watcher = Process.GetProcessById(watcherPid);
        new Thread(() => { watcher.WaitForExit(); Environment.Exit(0); }) { IsBackground = true }.Start();
        return Listen(root);
    }

    private static int Listen(string root)
    {
        var settings = LoadSettings(root);
        var listener = new TcpListener(IPAddress.Parse(settings.Address), settings.Port);
        listener.Start();
        Log(root, $"login server on {listener.LocalEndpoint}");

        // If the sign-up page can't run (its port taken, say), logins still work; the log says why.
        Signup.Start(root, settings, text => Log(root, text)).ContinueWith(t => Log(root, $"sign-up page stopped: {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted);
        Log(root, $"sign-up page on http://{settings.Address}:{settings.SignupPort}/");

        while (true)
        {
            var client = listener.AcceptTcpClient();
            _ = Task.Run(() => Serve(root, client));
        }
    }

    private static async Task Serve(string root, TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var s = client.GetStream();
                using var idle = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                var first = await Read(s, 4, idle.Token);

                // Not the 0xEF seed: the reconnect after a pick, whose first 4 bytes are the one-time id.
                if (first[0] != 0xEF)
                {
                    if (Passes.TryRemove(BinaryPrimitives.ReadInt32BigEndian(first), out var pass) && pass.Expires > DateTime.UtcNow)
                    {
                        await Relay(s, first, pass.Shard);
                    }

                    return;
                }

                // 0xEF seed (21 bytes, with the client version), then the 0x80 account login (62 bytes).
                var seed = first.Concat(await Read(s, 17, idle.Token)).ToArray();
                var version = string.Join('.', Enumerable.Range(0, 4).Select(i => BinaryPrimitives.ReadInt32BigEndian(seed.AsSpan(5 + 4 * i))));
                var login = await Read(s, 62, idle.Token);
                if (login[0] != 0x80)
                {
                    return;
                }

                var user = Text(login, 1);
                var (reason, account) = Check(root, user, Text(login, 31));
                if (account == null && reason == 0)
                {
                    account = AutoCreate(root, user, Text(login, 31), ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString());
                }

                if (account == null)
                {
                    await s.WriteAsync(new byte[] { 0x82, reason });
                    return;
                }

                var shards = Shards(root);
                await s.WriteAsync(ShardList(shards));

                // Until the pick, skip the other packets a client sends at the login screen.
                while (true)
                {
                    switch ((await Read(s, 1, idle.Token))[0])
                    {
                        case 0xA0:
                            {
                                var index = BinaryPrimitives.ReadUInt16BigEndian(await Read(s, 2, idle.Token));
                                await Pick(root, s, client, account, version, index < shards.Count ? shards[index] : null);
                                return;
                            }
                        case 0xA4:
                            {
                                await Read(s, 148, idle.Token); // system info
                                break;
                            }
                        case 0xD9:
                            {
                                await Read(s, 0x10B, idle.Token); // hardware info
                                break;
                            }
                        case 0x73:
                            {
                                await Read(s, 1, idle.Token); // ping
                                break;
                            }
                        case 0xBD:
                            {
                                var length = BinaryPrimitives.ReadUInt16BigEndian(await Read(s, 2, idle.Token));
                                await Read(s, length - 3, idle.Token); // client version
                                break;
                            }
                        default:
                            {
                                return;
                            }
                    }
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException)
            {
                // A dropped or slow connection just ends; the client shows its own message.
            }
        }
    }

    private static async Task Pick(string root, NetworkStream s, TcpClient client, Account account, string version, Shard? shard)
    {
        var reply = shard is { } picked && picked.IsHosted()
            ? ControlClient.Send(HostSettings.Load(picked).ControlPort, picked.ReadToken(), $"vouch {account.Username} {account.AccessLevel} {version}", 5)
            : null;
        if (reply == null || !reply.StartsWith("ok ") || !int.TryParse(reply[3..], out var id))
        {
            Log(root, $"{account.Username} could not enter {shard?.Name ?? "?"}: {reply ?? "shard not running"}");
            await s.WriteAsync(new byte[] { 0x82, 2 }); // the client says the shard can't be reached
            return;
        }

        foreach (var old in Passes.Where(p => p.Value.Expires < DateTime.UtcNow))
        {
            Passes.TryRemove(old.Key, out _);
        }

        Passes[id] = (shard!, DateTime.UtcNow.AddSeconds(90));
        Log(root, $"{account.Username} enters {shard!.Name}");

        // 0x8C: reconnect to this same address and port with the id; the relay then reaches the shard.
        var here = (IPEndPoint)client.Client.LocalEndPoint!;
        var relay = new byte[11];
        relay[0] = 0x8C;
        here.Address.MapToIPv4().GetAddressBytes().CopyTo(relay, 1);
        BinaryPrimitives.WriteUInt16BigEndian(relay.AsSpan(5), (ushort)here.Port);
        BinaryPrimitives.WriteInt32BigEndian(relay.AsSpan(7), id);
        await s.WriteAsync(relay);
    }

    // The shard sees every player as 127.0.0.1, which is also the address its one-time id was issued for.
    private static async Task Relay(NetworkStream down, byte[] first, Shard shard)
    {
        using var server = new TcpClient { NoDelay = true };
        await server.ConnectAsync(IPAddress.Loopback, shard.GamePort());
        var up = server.GetStream();
        await up.WriteAsync(first);
        await Task.WhenAny(down.CopyToAsync(up), up.CopyToAsync(down));
    }

    // 0 = no account, 2 = blocked, 3 = bad password: ModernUO's own login-rejected reasons.
    internal static (byte Reason, Account? Account) Check(string root, string user, string password)
    {
        if (Tries.TryGetValue(user, out var tries) && tries.Until > DateTime.UtcNow)
        {
            return (3, null);
        }

        var account = LoadAccounts(root).FirstOrDefault(a => a.Username.Equals(user, StringComparison.OrdinalIgnoreCase));
        if (account == null)
        {
            return (0, null);
        }

        if (account.Banned)
        {
            return (2, null);
        }

        if (Hasher.Verify(account.Password, password))
        {
            Tries.TryRemove(user, out _);
            return (255, account);
        }

        // 5 wrong passwords lock that account's logins for 5 minutes.
        var fails = Tries.TryGetValue(user, out tries) ? tries.Fails + 1 : 1;
        Tries[user] = (fails % 5, fails >= 5 ? DateTime.UtcNow.AddMinutes(5) : DateTime.MinValue);
        Log(root, $"wrong password for {user}");
        return (3, null);
    }

    private static readonly ConcurrentDictionary<string, (int Count, DateTime Since)> Made = new();

    /// <summary>
    /// AutoCreateAccounts: makes a Player account for a game login whose name matches none. Null when the option is
    /// off, the address has made its day's share, or the name or password breaks the account rules.
    /// </summary>
    public static Account? AutoCreate(string root, string user, string password, string address)
    {
        var settings = LoadSettings(root);
        var made = Made.TryGetValue(address, out var m) && DateTime.UtcNow - m.Since < TimeSpan.FromDays(1) ? m : (Count: 0, Since: DateTime.UtcNow);
        if (!settings.AutoCreateAccounts || made.Count >= settings.AutoCreatePerAddress)
        {
            return null;
        }

        try
        {
            SetAccount(root, user, password, "Player", false, true);
        }
        catch (HostException)
        {
            return null;
        }

        Made[address] = (made.Count + 1, made.Since);
        Log(root, $"{user} made an account by logging in from {address}");
        return LoadAccounts(root).Find(a => a.Username.Equals(user, StringComparison.OrdinalIgnoreCase));
    }

    public static List<Shard> Shards(string root)
    {
        var list = new List<Shard>();
        var folder = Path.Join(root, "shards");
        foreach (var dir in Directory.Exists(folder) ? Directory.GetDirectories(folder).Order().ToArray() : [])
        {
            try
            {
                list.Add(new Shard(root, Path.GetFileName(dir)));
            }
            catch (HostException)
            {
                // Not a complete shard folder.
            }
        }

        return list;
    }

    private static byte[] ShardList(List<Shard> list)
    {
        var p = new byte[6 + 40 * list.Count];
        p[0] = 0xA8;
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(1), (ushort)p.Length);
        p[3] = 0x5D;
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(4), (ushort)list.Count);
        for (var i = 0; i < list.Count; i++)
        {
            var o = 6 + 40 * i;
            BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(o), (ushort)i);
            var shown = HostSettings.Load(list[i]).DisplayName is { Length: > 0 } d ? d : list[i].Name;
            var name = list[i].IsHosted() ? shown : $"{shown} (offline)";
            Encoding.Latin1.GetBytes(name.Length > 31 ? name[..31] : name).CopyTo(p, o + 2);
            new byte[] { 1, 0, 0, 127 }.CopyTo(p, o + 36); // unused: the client reconnects here
        }

        return p;
    }

    private static string Text(byte[] b, int at) => Encoding.Latin1.GetString(b, at, 30).Split('\0')[0];

    private static async Task<byte[]> Read(Stream s, int n, CancellationToken ct)
    {
        var b = new byte[n];
        await s.ReadExactlyAsync(b, ct);
        return b;
    }

    private static void Log(string root, string text)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}";
        Console.WriteLine(line);
        lock (AccountsLock)
        {
            File.AppendAllText(LogFile(root), line + Environment.NewLine);
        }
    }
}
