using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Server.Commands;
using Server.Logging;
using Server.Network;

namespace Server.ClaudeUO;

/// <summary>
/// Loopback-only command channel for the ClaudeUO host (and later the panel).
/// ModernUO disables console commands when stdin is piped (headless), so the host talks to the server here.
/// Protocol: one line per message. The first line from a client must be the token; then one command per line,
/// one reply line per command. Socket I/O runs on a background thread; every command that touches game
/// state is posted to the game loop.
/// </summary>
public static class ControlChannel
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(ControlChannel));

    private const string TokenPath = "Configuration/claudeuo-control.token";

    // ModernUO's crash handler exits with the same restart code, so the host only treats a restart as asked-for
    // (no crash back-off) when this marker exists. Must match Shard.RestartRequestFile in the host.
    private const string RestartRequestPath = "Configuration/claudeuo-restart.request";

    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromMinutes(2);

    private static int _port;
    private static byte[] _token;

    // Set on the loop once a stop or restart has been asked for; a second request is ignored.
    private static bool? _exitAfterSave;

    public static void Configure()
    {
        // 0 = off, so a shard started without the host behaves like plain ModernUO.
        _port = ServerConfiguration.GetSetting("claudeuo.controlPort", 0);
        if (_port == 0)
        {
            return;
        }

        var tokenFile = Path.Join(Core.BaseDirectory, TokenPath);
        if (!File.Exists(tokenFile))
        {
            logger.Error("Control channel off: {Path} is missing", TokenPath);
            _port = 0;
            return;
        }

        _token = Encoding.UTF8.GetBytes(File.ReadAllText(tokenFile).Trim());
        EventSink.ServerStarted += Start;
    }

    // Opened only once the world is loaded and the game listeners are up, so a "pong" means "ready".
    private static void Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, _port);
        listener.Start();
        logger.Information("Control channel listening on {EndPoint}", listener.LocalEndpoint);

        new Thread(() => AcceptLoop(listener)) { IsBackground = true, Name = "ClaudeUO Control Channel" }.Start();
    }

    private static void AcceptLoop(TcpListener listener)
    {
        while (true)
        {
            try
            {
                using var client = listener.AcceptTcpClient();
                Serve(client);
            }
            catch (Exception e)
            {
                logger.Warning(e, "Control channel client failed");
            }
        }
    }

    private static void Serve(TcpClient client)
    {
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

        var token = reader.ReadLine();
        if (token == null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token.Trim()), _token))
        {
            writer.WriteLine("error bad token");
            return;
        }

        writer.WriteLine("ok");

        string line;
        while ((line = reader.ReadLine()) != null)
        {
            writer.WriteLine(Handle(line.Trim()));
        }
    }

    // Runs on the channel thread: answers must not read game state, they only queue work for the loop.
    private static string Handle(string command)
    {
        // "motd <text>": a message of the day changed in the panel while the shard runs; "motd" alone clears it.
        if (command.Equals("motd", StringComparison.OrdinalIgnoreCase) || command.StartsWith("motd ", StringComparison.OrdinalIgnoreCase))
        {
            return Motd.Set(command[4..]);
        }

        // "broadcast <text>": the host's restart warnings. 0x482 is the hue ModernUO's own [broadcast uses.
        if (command.StartsWith("broadcast ", StringComparison.OrdinalIgnoreCase))
        {
            var text = command[10..];
            Core.LoopContext.Post(() => World.Broadcast(0x482, false, text));
            return "ok broadcast";
        }

        // "[DoorGen" and the like: a game command run by the console's staff character.
        if (command.StartsWith(CommandSystem.Prefix, StringComparison.Ordinal))
        {
            return ConsoleCommands.Run(command);
        }

        // "restoreplayer <0|1 skills> <backup> <file>": the Backups page's Restore a player, after the host packed them.
        if (command.StartsWith("restoreplayer ", StringComparison.OrdinalIgnoreCase))
        {
            var parts = command.Split(' ', 4);
            if (parts.Length < 4)
            {
                return "error usage: restoreplayer <0|1> <backup> <file>";
            }

            // An exception must not escape a posted callback onto the game loop, and a big package can take a while.
            var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Core.LoopContext.Post(() =>
            {
                try
                {
                    answer.SetResult(PlayerRestore.Import(parts[3], parts[2], parts[1] == "1"));
                }
                catch (Exception e)
                {
                    answer.SetResult($"error restoring failed: {e.Message}");
                }
            });
            return answer.Task.Wait(TimeSpan.FromSeconds(60)) ? answer.Task.Result : "error the game loop stayed busy for a minute";
        }

        // "kick <account>": the panel's Kick and Ban buttons drop every connection of that account.
        if (command.StartsWith("kick ", StringComparison.OrdinalIgnoreCase))
        {
            var account = command[5..];
            var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Core.LoopContext.Post(() => answer.SetResult(Kick(account)));
            return answer.Task.Wait(StatusTimeout) ? answer.Task.Result : "error the game loop is busy";
        }

        if (command.StartsWith("vouch ", StringComparison.OrdinalIgnoreCase))
        {
            return LoginLink.Vouch(command[6..]);
        }

        // The web world map, served by the login server's sign-up site.
        if (command.StartsWith("mapcode ", StringComparison.OrdinalIgnoreCase))
        {
            return WorldMap.Redeem(command[8..]);
        }

        if (command.StartsWith("mappos ", StringComparison.OrdinalIgnoreCase))
        {
            var account = command[7..];
            var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Core.LoopContext.Post(() => answer.SetResult(WorldMap.Position(account)));
            return answer.Task.Wait(StatusTimeout) ? answer.Task.Result : "error the game loop is busy";
        }

        // The public My UO page on the sign-up site
        if (command.StartsWith("paperdoll ", StringComparison.OrdinalIgnoreCase))
        {
            var name = command[10..];
            var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Core.LoopContext.Post(() => answer.SetResult(MyUO.Paperdoll(name)));
            return answer.Task.Wait(StatusTimeout) ? answer.Task.Result : "error the game loop is busy";
        }

        switch (command.ToLowerInvariant())
        {
            case "ping":
                {
                    return "pong";
                }
            case "status":
                {
                    // Game state is read on the loop; this thread only waits for the finished line.
                    var report = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Core.LoopContext.Post(() => report.SetResult(ShardStatus.Build()));
                    return report.Task.Wait(StatusTimeout) ? report.Task.Result : "error the game loop is busy";
                }
            case "save":
                {
                    Core.LoopContext.Post(World.Save);
                    return "ok saving";
                }
            case "savewait":
                {
                    return SaveAndWait();
                }
            case "stop":
                {
                    Core.LoopContext.Post(() => SaveThenExit(false));
                    return "ok stopping after save";
                }
            case "restart":
                {
                    Core.LoopContext.Post(() => SaveThenExit(true));
                    return "ok restarting after save";
                }
            default:
                {
                    return $"error unknown command: {command}";
                }
        }
    }

    // Must run on the game loop. Disconnect() only marks a NetState, so the instances list can be walked meanwhile.
    private static string Kick(string account)
    {
        var kicked = 0;
        foreach (var ns in NetState.Instances)
        {
            if (string.Equals(ns.Account?.Username, account, StringComparison.OrdinalIgnoreCase))
            {
                ns.Disconnect("Kicked from the panel");
                kicked++;
            }
        }

        return kicked > 0 ? $"ok kicked {kicked}" : $"error {account} is not online";
    }

    /// <summary>
    /// Saves and answers only once the save is fully on disk, so the host can copy Saves/ for a backup.
    /// Runs on the channel thread: the save is started on the loop, the waiting happens here.
    /// </summary>
    private static string SaveAndWait()
    {
        var snapshotTaken = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Core.LoopContext.Post(() =>
            {
                if (!World.Running)
                {
                    snapshotTaken.SetResult(false);
                    return;
                }

                if (World.WorldState == WorldState.WritingSave)
                {
                    // A save's snapshot was just taken; waiting for its write below is enough.
                    snapshotTaken.SetResult(true);
                    return;
                }

                void OnSaved()
                {
                    EventSink.WorldSave -= OnSaved;
                    snapshotTaken.TrySetResult(true);
                }

                EventSink.WorldSave += OnSaved;
                World.Save();
            }
        );

        if (!snapshotTaken.Task.Wait(SaveTimeout) || !snapshotTaken.Task.Result)
        {
            return "error the save did not happen (world not running, save failed, or timed out)";
        }

        return World.WaitForWriteCompletion(SaveTimeout) ? "ok saved" : "error the save is still writing";
    }

    // ModernUO's own shutdown abandons a save that is still pending, so exit only once the snapshot is taken.
    // From then on shutdown waits for the disk write (World.WaitForWriteOnShutdown).
    private static void SaveThenExit(bool restart)
    {
        if (_exitAfterSave != null || !World.Running)
        {
            return;
        }

        _exitAfterSave = restart;

        if (World.WorldState == WorldState.WritingSave)
        {
            // The last save's snapshot is already taken and only its disk write is left.
            Exit(restart);
            return;
        }

        logger.Information(restart ? "Restart requested: saving first" : "Stop requested: saving first");
        EventSink.WorldSave += OnWorldSaved;

        // A no-op while a save is already pending; that save's WorldSave event still releases us.
        World.Save();
    }

    private static void OnWorldSaved()
    {
        EventSink.WorldSave -= OnWorldSaved;
        Exit(_exitAfterSave == true);
    }

    private static void Exit(bool restart)
    {
        if (restart)
        {
            File.WriteAllText(Path.Join(Core.BaseDirectory, RestartRequestPath), "");
        }

        Core.Kill(restart);
    }
}
