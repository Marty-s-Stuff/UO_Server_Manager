using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace ClaudeUO.Host;

public static class Program
{
    private const string Usage = """
        uosm <command> [shard]
          setup            apply uosm.json (make the shard, login server and website settings; asks for passwords)
          run <shard>      run a shard in this window (type save / stop / restart or a [command; Ctrl+C = save and stop)
          start <shard>    run a shard in the background (no window)
          stop <shard>     save, then stop
          restart <shard>  save, then restart
          save <shard>     save now
          ping <shard>     check the shard answers
          backup <shard>   save, then copy Saves/ to ClaudeUO-Backups/manual_<time> (never auto-deleted)
          backups <shard>  list backups and their save checks
          verify <shard> <backup>   test-load a backup in a throwaway copy
          restore <shard> <backup>  replace the (stopped) shard's saves with a backup; the old saves are kept
          new <name> <port> <era>   make a new shard (accounts come from the login server) (era: None T2A UOR UOTD LBR AOS SE ML SA HS TOL EJ)
          import <name> <folder> <port>  import a world you built yourself from ModernUO (its Distribution folder); runs it there, never updated by uosm
          get-dotnet                the .NET SDK that import needs (one-time download from Microsoft into dotnet\)
          delete <name>             take a stopped shard out (its folder moves to deleted\, so it can be put back)
          update-check <shard>  list build files that differ from the current build (server\Distribution)
          update <shard>   test the current build on a copy of the shard's saves, then switch to it
          rollback <shard> go back to the build before the last update
          login start|stop|status   the login server players connect to (port in login\login.json, default 8443)
          login run        run the login server in this window
          login account <name> <level>   add an account, or set its password and level (password asked for)
          login backup | backups | restore <backup>   back up accounts and login settings, list, put one back (stopped)
          panel            run the web panel on http://127.0.0.1:8793/ (this PC only)
          panel-password   set the panel owner's username and password
          status           list every shard
          status <shard> [--json]   health and status of one shard (--json for tools and the panel)
        """;

    public static int Main(string[] args)
    {
        // The host lives in <root>/host, next to shards/ and dotnet/.
        var root = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, ".."));
        try
        {
            return args switch
            {
                ["run", var name]                                          => new Supervisor(root, new Shard(root, name)).Run(),
                ["run", var name, "--background"]                          => new Supervisor(root, new Shard(root, name), true).Run(),
                ["start", var name]                                        => Start(root, new Shard(root, name)),
                [var cmd, var name] when cmd is "stop" or "restart" or "save" or "ping" => Command(new Shard(root, name), cmd),
                ["status"]                                                 => Status(root),
                ["panel"]                                                  => Panel.Run(root),
                ["login", "run"]                                           => LoginServer.Run(root),
                // Started hidden by "login start", whose window it would otherwise keep writing into; login.log has it all.
                ["login", "run", "--background"]                           => Run(() => Console.SetOut(TextWriter.Null)) + LoginServer.Watch(root),
                ["login", "serve", var watcher]                            => Run(() => Console.SetOut(TextWriter.Null)) + LoginServer.Serve(root, int.Parse(watcher)),
                ["login", "start"]                                         => LoginServer.Start(root),
                ["login", "stop"]                                          => LoginServer.Stop(root),
                ["login", "account", var user, var level]                  => Run(() => LoginServer.SetAccount(root, user, ReadPassword(), level, null,
                    !LoginServer.LoadAccounts(root).Any(a => a.Username.Equals(user, StringComparison.OrdinalIgnoreCase)))),
                ["login", "backup"]                                        => Run(() => { var name = Backups.ManualName(); LoginBackups.Make(root, name); Console.WriteLine($"Login backup {name} made."); }),
                ["login", "backups"]                                       => Run(() => LoginBackups.List(root).ForEach(Console.WriteLine)),
                ["login", "restore", var backup]                           => Run(() => { LoginBackups.Restore(root, backup); Console.WriteLine($"Restored {backup}; the files it replaced are kept as a pre-restore backup."); }),
                ["login", "status"]                                        => Run(() => Console.WriteLine(LoginServer.IsRunning(root)
                    ? $"login server running on port {LoginServer.LoadSettings(root).Port}" : "login server stopped")),
                ["update", var name]                                       => Run(() => Updates.Update(root, new Shard(root, name), Console.WriteLine)),
                ["rollback", var name]                                     => Run(() => Updates.Rollback(root, new Shard(root, name), Console.WriteLine)),
                ["update-check", var name]                                 => UpdateCheck(root, new Shard(root, name)),
                ["setup"]                                                  => Setup.Run(root),
                ["panel-password"]                                         => Panel.SetPassword(root),
                ["new", var name, var port, var era]                       => Wizard.Create(root, name, ParsePort(port), era),
                ["import", var name, var folder, var port]                 => AddShard.AddExisting(root, name, folder, ParsePort(port)),
                ["get-dotnet"]                                             => Run(() => { AddShard.GetDotnet(root); Console.WriteLine(".NET SDK ready"); }),
                ["delete", var name]                                       => Run(() => Console.WriteLine($"{name} deleted; its folder is kept at {Wizard.Delete(root, name)}")),
                ["backup", var name]                                       => Backup(root, new Shard(root, name)),
                ["backups", var name]                                      => ListBackups(new Shard(root, name)),
                ["verify", var name, var backup]                           => Verify(root, new Shard(root, name), backup),
                ["restore", var name, var backup]                          => Restore(new Shard(root, name), backup),
                ["status", var name]                                       => Detail(new Shard(root, name), false),
                ["status", var name, "--json"]                             => Detail(new Shard(root, name), true),
                _                                                          => Fail(Usage)
            };
        }
        catch (HostException e)
        {
            return Fail(e.Message);
        }
    }

    /// <summary>
    /// Starts this host again in the background. On Linux it goes into a session of its own (setsid): closing the
    /// terminal, SSH window or wsl.exe call that started it hangs up its whole session, which would stop the shards.
    /// </summary>
    internal static ProcessStartInfo Background(string[] args) =>
        OperatingSystem.IsWindows()
            ? new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = false, CreateNoWindow = true }
            : new ProcessStartInfo("setsid", [Environment.ProcessPath!, .. args]) { UseShellExecute = false };

    internal static int Start(string root, Shard shard)
    {
        if (shard.IsHosted())
        {
            return Fail($"{shard.Name} is already running.");
        }

        // A hidden, detached host so no console window is left behind; its output goes to Logs/host-console.log.
        Process.Start(Background(["run", shard.Name, "--background"]));

        for (var i = 0; i < 50 && !shard.IsHosted(); i++)
        {
            Thread.Sleep(100);
        }

        Console.WriteLine(shard.IsHosted() ? $"{shard.Name} starting in the background." : $"{shard.Name} did not start; see its Logs/host-console.log.");
        return shard.IsHosted() ? 0 : 1;
    }

    internal static int Command(Shard shard, string command)
    {
        var settings = HostSettings.Load(shard);
        var reply = ControlClient.Send(settings.ControlPort, shard.ReadToken(), command);
        if (reply == null)
        {
            return Fail($"{shard.Name} is not reachable (not running, still loading, or restarting).");
        }

        Console.WriteLine(reply);
        if (command != "stop" || !reply.StartsWith("ok"))
        {
            return reply.StartsWith("ok") || reply == "pong" ? 0 : 1;
        }

        // Wait for the host to let go, so "stopped" really means the save is on disk and the server is gone.
        var deadline = DateTime.UtcNow.AddSeconds(settings.StopTimeoutSeconds);
        while (shard.IsHosted() && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(250);
        }

        if (shard.IsHosted())
        {
            return Fail($"{shard.Name} has not stopped after {settings.StopTimeoutSeconds}s; check its Logs/host-console.log.");
        }

        Console.WriteLine($"{shard.Name} stopped.");
        return 0;
    }

    private static int Backup(string root, Shard shard)
    {
        var settings = HostSettings.Load(shard);
        var name = Backups.ManualName();
        var error = Backups.Run(shard, settings, name);
        if (error != null)
        {
            return Fail($"backup failed: {error}");
        }

        Console.WriteLine($"backup done: {Path.Join(Backups.Folder(shard), name)}");
        return settings.Backups.CheckAfterBackup ? Verify(root, shard, name) : 0;
    }

    private static int ListBackups(Shard shard)
    {
        var folder = Backups.Folder(shard);
        if (!Directory.Exists(folder))
        {
            Console.WriteLine("No backups yet.");
            return 0;
        }

        foreach (var backup in Directory.GetDirectories(folder))
        {
            var check = File.Exists(SaveCheck.BrokenFile(backup)) ? "BROKEN"
                : File.Exists(SaveCheck.VerifiedFile(backup)) ? "checked ok"
                : "not checked";
            Console.WriteLine($"{Path.GetFileName(backup),-36} {check}");
        }

        return 0;
    }

    private static int Verify(string root, Shard shard, string backup)
    {
        var path = BackupPath(shard, backup);
        Console.WriteLine($"checking {backup} (loading it in a throwaway copy)...");
        var broken = SaveCheck.Verify(root, shard, path, HostSettings.Load(shard).Backups.CheckTimeoutSeconds);
        if (broken != null)
        {
            return Fail($"BROKEN: {broken}");
        }

        Console.WriteLine($"ok: {File.ReadAllText(SaveCheck.VerifiedFile(path))}");
        return 0;
    }

    private static int Restore(Shard shard, string backup)
    {
        var undo = SaveCheck.Restore(shard, BackupPath(shard, backup));
        Console.WriteLine($"restored {backup}. The previous saves are kept as {Path.GetFileName(undo)}.");
        return 0;
    }

    private static string BackupPath(Shard shard, string backup)
    {
        var path = Path.Join(Backups.Folder(shard), backup);
        if (backup.IndexOfAny(['/', '\\']) >= 0 || backup.Contains("..") || !Directory.Exists(path))
        {
            throw new HostException($"no backup named {backup} (see: uosm backups {shard.Name})");
        }

        return path;
    }

    private static int Status(string root)
    {
        var shards = Path.Join(root, "shards");
        if (!Directory.Exists(shards))
        {
            Console.WriteLine("No shards yet.");
            return 0;
        }

        foreach (var folder in Directory.GetDirectories(shards))
        {
            var name = Path.GetFileName(folder);
            try
            {
                var shard = new Shard(root, name);
                var state = !shard.IsHosted()
                    ? "stopped"
                    : ControlClient.Send(HostSettings.Load(shard).ControlPort, shard.ReadToken(), "ping") == "pong"
                        ? "running"
                        : "starting or restarting";
                Console.WriteLine($"{name,-20} port {shard.GamePort(),-6} {state}");
            }
            catch (HostException e)
            {
                Console.WriteLine($"{name,-20} {e.Message}");
            }
        }

        return 0;
    }

    /// <summary>The host's view (host-state.json, process memory) merged with the server's own status report.</summary>
    private static int Detail(Shard shard, bool json)
    {
        var report = ShardReport.Build(shard);
        if (json)
        {
            Console.WriteLine(report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        var hosted = shard.IsHosted();
        var hostState = report["state"]!.GetValue<string>();
        var server = report["server"];
        var memoryMB = report["memoryMB"]?.GetValue<long>();
        var state = HostState.Read(shard);

        Console.WriteLine($"{shard.Name} (port {shard.GamePort()}): {hostState}");
        if (server != null)
        {
            var uptime = TimeSpan.FromSeconds(server["uptimeSeconds"]!.GetValue<long>());
            Console.WriteLine($"  players online  {server["playersOnline"]} ({server["staffOnline"]} staff), {server["accounts"]} accounts");
            if (server["online"] is JsonArray { Count: > 0 } online)
            {
                Console.WriteLine($"  who             {string.Join(", ", online)}");
            }
            Console.WriteLine($"  uptime          {uptime:d\\.hh\\:mm\\:ss}");
            Console.WriteLine($"  last save       {server["lastSaveUtc"]?.GetValue<DateTime>().ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "never"}");
            Console.WriteLine($"  world           {server["items"]} items, {server["mobiles"]} mobiles, {server["worldState"]}");
            Console.WriteLine($"  era             {server["expansion"]}");
        }
        else if (hosted)
        {
            Console.WriteLine("  server not answering yet (loading or restarting)");
        }

        if (memoryMB != null)
        {
            Console.WriteLine($"  memory          {memoryMB} MB");
        }

        if (state != null)
        {
            Console.WriteLine($"  restarts        {state.Restarts}, last exit code {state.LastExitCode?.ToString() ?? "-"}");
            Console.WriteLine($"  errors          {state.Errors}{(state.LastError != null ? $" (last: {state.LastError})" : "")}");
        }

        return 0;
    }

    private static int Run(Action action)
    {
        action();
        return 0;
    }

    private static int UpdateCheck(string root, Shard shard)
    {
        var changes = Updates.Changes(root, shard);
        Console.WriteLine(changes.Count == 0 ? $"{shard.Name} runs the current build." : $"{changes.Count} build file(s) differ:");
        foreach (var file in changes.Take(30))
        {
            Console.WriteLine($"  {file}");
        }

        return 0;
    }

    // From stdin, never the command line, so a password doesn't end up in the shell's history.
    private static string ReadPassword()
    {
        Console.Write("Password: ");
        return Console.ReadLine() ?? "";
    }

    private static int ParsePort(string text) =>
        int.TryParse(text, out var port) ? port : throw new HostException($"not a port number: {text}");

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
