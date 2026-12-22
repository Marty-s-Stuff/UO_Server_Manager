using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace ClaudeUO.Host;

/// <summary>
/// Runs one shard in the foreground: starts it, mirrors its console to the screen and Logs/host-console.log,
/// forwards typed commands to the control channel, and restarts it after a crash with back-off.
/// </summary>
public sealed class Supervisor(string root, Shard shard, bool background = false)
{
    // Matches LiveServerGuard.RefusedExitCode in ClaudeUO.dll.
    private const int GuardRefusedExitCode = 78;

    private readonly HostSettings _settings = HostSettings.Load(shard);
    private StreamWriter? _log;
    private Process? _server;
    private volatile bool _stopRequested;

    // Written from the supervisor thread and both output-reader threads, hence the lock.
    private readonly HostState _state = new() { HostPid = Environment.ProcessId };
    private readonly Lock _stateLock = new();

    public int Run()
    {
        // Held for the host's whole life; the OS frees it if the host dies, so a stale lock can't block a start.
        FileStream hostLock;
        try
        {
            hostLock = new FileStream(shard.LockFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            Console.Error.WriteLine($"{shard.Name} is already running under another host.");
            return 1;
        }

        using (hostLock)
        {
            Directory.CreateDirectory(shard.LogFolder);
            Update(s => s.State = "starting");
            using (_log = new StreamWriter(Path.Join(shard.LogFolder, "host-console.log"), append: true) { AutoFlush = true })
            {
                new Thread(SampleOnlinePlayers) { IsBackground = true, Name = "Analytics sampler" }.Start();
                new Thread(RunScheduledBackups) { IsBackground = true, Name = "Backup scheduler" }.Start();
                new Thread(RunScheduledRestarts) { IsBackground = true, Name = "Restart scheduler" }.Start();
                new Thread(RunScheduledMessages) { IsBackground = true, Name = "Message scheduler" }.Start();
                new Thread(RunWorldCopies) { IsBackground = true, Name = "World copier" }.Start();
                if (!background)
                {
                    Console.CancelKeyPress += OnCancel;
                    new Thread(ForwardTypedCommands) { IsBackground = true, Name = "Host input" }.Start();
                }
                var exitCode = Supervise();
                Update(s => s.ServerPid = null);
                return exitCode;
            }
        }
    }

    private int Supervise()
    {
        var fastFailures = 0;
        var crash = _settings.CrashRestart;

        while (true)
        {
            shard.PrepareForLaunch(_settings);
            var started = Stopwatch.StartNew();
            var exitCode = RunServerOnce();
            var uptime = started.Elapsed;

            if (exitCode == 0 || _stopRequested)
            {
                Say($"{shard.Name} stopped (exit {exitCode}).");
                Update(s => s.State = "stopped");
                return 0;
            }

            if (exitCode == GuardRefusedExitCode)
            {
                Alert($"{shard.Name} was refused by the live-server guard. Not restarting: fix its config.", true);
                Update(s => s.State = "refused by guard");
                return exitCode;
            }

            // Exit code alone is ambiguous (ModernUO's crash handler uses the restart code too); the marker isn't.
            var requested = exitCode == _settings.RestartExitCode && File.Exists(shard.RestartRequestFile);
            File.Delete(shard.RestartRequestFile);
            if (requested)
            {
                if (_worldCopy is { } copy)
                {
                    _worldCopy = null;
                    SwapInWorld(copy);
                }

                fastFailures = 0;
                Say($"{shard.Name} asked for a restart. Restarting now.");
                Update(s => { s.State = "restarting"; s.Restarts++; });
                continue;
            }

            if (!crash.Enabled)
            {
                Alert($"{shard.Name} exited with code {exitCode}. Crash restart is off, so it stays down.", true);
                Update(s => s.State = "crashed (crash restart off)");
                return exitCode;
            }

            // Only a run that dies young counts towards giving up; a long healthy run resets the count.
            fastFailures = uptime.TotalSeconds < crash.FastFailSeconds ? fastFailures + 1 : 0;
            if (fastFailures > crash.MaxFastFailures)
            {
                Alert($"{shard.Name} failed {fastFailures} times in a row within {crash.FastFailSeconds}s. Giving up: it stays down.", true);
                Update(s => s.State = "gave up after repeated crashes");
                return exitCode;
            }

            var delay = fastFailures == 0
                ? 0
                : Math.Min(crash.BackoffStartSeconds << Math.Min(fastFailures - 1, 16), crash.BackoffMaxSeconds);
            Alert($"{shard.Name} exited unexpectedly (code {exitCode}, up {uptime:hh\\:mm\\:ss}). Restarting in {delay}s.");
            Update(s => { s.State = "restarting after crash"; s.Restarts++; });

            for (var waited = 0; waited < delay * 10 && !_stopRequested; waited++)
            {
                Thread.Sleep(100);
            }

            if (_stopRequested)
            {
                Say($"{shard.Name} stays stopped.");
                Update(s => s.State = "stopped");
                return 0;
            }
        }
    }

    private int RunServerOnce()
    {
        var info = new ProcessStartInfo(shard.ServerExe)
        {
            WorkingDirectory = shard.Folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Piped stdin makes ModernUO headless: no console prompts (they'd hang), commands go over the control channel.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        // The shard runs on ClaudeUO's own .NET, never the system's or the live server's.
        info.Environment["DOTNET_ROOT"] = Path.Join(root, "dotnet");

        using var server = Process.Start(info) ?? throw new HostException("could not start the server");
        _server = server;
        server.OutputDataReceived += (_, e) => Mirror(e.Data);
        server.ErrorDataReceived += (_, e) => Mirror(e.Data);
        server.BeginOutputReadLine();
        server.BeginErrorReadLine();
        Say($"{shard.Name} started (pid {server.Id}).");
        Update(s => { s.State = "running"; s.ServerPid = server.Id; s.ServerStartedUtc = DateTime.UtcNow; });

        server.WaitForExit();
        _server = null;
        Update(s => { s.ServerPid = null; s.LastExitCode = server.ExitCode; s.LastExitUtc = DateTime.UtcNow; });
        return server.ExitCode;
    }

    /// <summary>
    /// Every analytics.sampleSeconds, records players and staff online in Analytics/online-yyyy-MM.jsonl,
    /// and once a day deletes analytics files older than analytics.keepDays.
    /// </summary>
    private void SampleOnlinePlayers()
    {
        var analytics = _settings.Analytics;
        var lastCleanup = DateTime.MinValue;

        while (true)
        {
            Thread.Sleep(TimeSpan.FromSeconds(Math.Max(analytics.SampleSeconds, 10)));
            if (_server == null)
            {
                continue;
            }

            try
            {
                var reply = ControlClient.Send(_settings.ControlPort, shard.ReadToken(), "status");
                if (reply == null || !reply.StartsWith('{'))
                {
                    continue;
                }

                var status = JsonNode.Parse(reply)!;
                var now = DateTime.UtcNow;
                var sample = new JsonObject
                {
                    ["utc"] = now,
                    ["players"] = status["playersOnline"]!.GetValue<int>(),
                    ["staff"] = status["staffOnline"]!.GetValue<int>()
                };

                Directory.CreateDirectory(shard.AnalyticsFolder);
                File.AppendAllText(Path.Join(shard.AnalyticsFolder, $"online-{now:yyyy-MM}.jsonl"), sample.ToJsonString() + "\n");

                if (now - lastCleanup > TimeSpan.FromDays(1))
                {
                    lastCleanup = now;
                    DeleteOldAnalytics(now.AddDays(-analytics.KeepDays));
                }
            }
            catch (Exception e) when (e is IOException or JsonException or HostException)
            {
                Say($"analytics sample failed: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Restarts the shard at each restarts.times, warning players first. A restart missed while the shard was down is
    /// not made up later: unlike a backup, there is nothing to catch up on.
    /// </summary>
    private void RunScheduledRestarts()
    {
        var restarts = _settings.Restarts;
        var times = restarts.Times
            .Select(t => TimeSpan.TryParseExact(t, @"hh\:mm", CultureInfo.InvariantCulture, out var time) ? time : (TimeSpan?)null)
            .OfType<TimeSpan>().ToArray();
        DateTime? target = null;
        var warned = new HashSet<int>();

        while (times.Length > 0)
        {
            Thread.Sleep(TimeSpan.FromSeconds(15));
            var now = DateTime.Now;
            if (target == null)
            {
                target = times.Select(t => DateTime.Today + t > now ? DateTime.Today + t : DateTime.Today.AddDays(1) + t).Min();
                warned.Clear();
            }

            if (_server == null)
            {
                continue;
            }

            var left = (target.Value - now).TotalMinutes;
            foreach (var mark in new[] { restarts.WarnMinutes, 5, 1 })
            {
                // Each warning once, and only in its own minute, so a host started late doesn't fire old warnings.
                if (mark <= restarts.WarnMinutes && left <= mark && left > mark - 1 && warned.Add(mark))
                {
                    Say($"warned players: restart in {mark} min.");
                    Send($"broadcast The server restarts in {mark} minute{(mark == 1 ? "" : "s")}.");
                }
            }

            if (left <= 0)
            {
                Say("scheduled restart.");
                Send("restart");
                target = null;
            }
        }
    }

    // Each message at its daily times (once, in that minute, so a late start doesn't send old ones) and every N
    // minutes, counted from when the host started; only while the server is up.
    private void RunScheduledMessages()
    {
        var messages = _settings.Messages;
        var lastSent = messages.Select(_ => DateTime.Now).ToArray();
        var sentAt = new HashSet<string>();
        while (messages.Count > 0)
        {
            Thread.Sleep(TimeSpan.FromSeconds(15));
            var now = DateTime.Now;
            if (_server == null)
            {
                continue;
            }

            for (var i = 0; i < messages.Count; i++)
            {
                var m = messages[i];
                var atTime = m.Times.Any(t => t == now.ToString("HH:mm", CultureInfo.InvariantCulture)) && sentAt.Add($"{i} {now:yyyy-MM-dd HH:mm}");
                var due = m.EveryMinutes > 0 && (now - lastSent[i]).TotalMinutes >= m.EveryMinutes;
                if (atTime || due)
                {
                    lastSent[i] = now;
                    Say($"sent scheduled message: {m.Text}");
                    Send($"broadcast {m.Text}");
                }
            }
        }
    }

    // A checked copy of the other shard's backup, swapped in while the server is down for the restart it asked for.
    private volatile string? _worldCopy;

    /// <summary>
    /// copyWorldFrom: when the other shard has a new scheduled backup that passed its save check, copies it here, checks
    /// that it loads with this shard's own build, warns players, and restarts into it. Each backup is tried once.
    /// </summary>
    private void RunWorldCopies()
    {
        var from = _settings.CopyWorldFrom;
        var done = Path.Join(shard.Folder, "copied-world.txt");
        while (from.Length > 0)
        {
            Thread.Sleep(TimeSpan.FromSeconds(30));
            if (_server == null || _worldCopy != null)
            {
                continue;
            }

            try
            {
                var source = new Shard(root, from);
                var newest = Directory.Exists(Backups.Folder(source))
                    ? Directory.GetDirectories(Backups.Folder(source))
                        .Where(d => Backups.IsScheduled(d) && File.Exists(SaveCheck.VerifiedFile(d)))
                        .Max(StringComparer.Ordinal)
                    : null;
                var name = $"{from} {Path.GetFileName(newest)}";
                if (newest == null || File.Exists(done) && File.ReadAllText(done) == name)
                {
                    continue;
                }

                // Marked first: a backup that doesn't load here is reported once, not retried every 30 seconds.
                File.WriteAllText(done, name);
                var copy = Path.Join(Backups.Folder(shard), "world-copy");
                if (Directory.Exists(copy))
                {
                    Directory.Delete(copy, true);
                }

                SaveCheck.CopyFolder(newest, copy);
                File.Delete(SaveCheck.VerifiedFile(copy));
                var broken = SaveCheck.Verify(root, shard, copy, _settings.Backups.CheckTimeoutSeconds);
                if (broken != null)
                {
                    Alert($"world copy from {name} doesn't load with this shard's build, so the world stays as it is: {broken}");
                    Update(s => { s.Errors++; s.LastError = $"world copy from {from} doesn't load here"; });
                    continue;
                }

                foreach (var minutes in new[] { 5, 1 })
                {
                    Send($"broadcast This world is replaced with a copy of {from} in {minutes} minute{(minutes == 1 ? "" : "s")}.");
                    for (var waited = 0; waited < (minutes == 5 ? 4 : 1) * 60 && !_stopRequested; waited++)
                    {
                        Thread.Sleep(1000);
                    }
                }

                if (_stopRequested || _server == null)
                {
                    File.Delete(done);
                    continue;
                }

                Say($"replacing the world with {name}.");
                _worldCopy = copy;
                Send("restart");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or HostException)
            {
                Alert($"world copy from {from} failed: {e.Message}");
            }
        }
    }

    // Only the newest undo copy is kept: a test world replaced every day would otherwise fill the disk.
    private void SwapInWorld(string copy)
    {
        try
        {
            foreach (var old in Directory.GetDirectories(Backups.Folder(shard), "pre-copy_*"))
            {
                Directory.Delete(old, true);
            }

            var undo = SaveCheck.ReplaceSaves(shard, copy, "pre-copy");
            Directory.Delete(copy, true);
            Say($"world replaced; the previous one is kept as {Path.GetFileName(undo)}.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Alert($"world copy failed, so the world stays as it was: {e.Message}");
            Update(s => { s.Errors++; s.LastError = "world copy failed"; });
        }
    }

    private void Send(string command) => ControlClient.Send(_settings.ControlPort, shard.ReadToken(), command);

    /// <summary>
    /// Backs up at each operator-set time. If the shard was down at that time, the missed slot is caught up once
    /// the shard is answering again (only the latest missed slot, not every one).
    /// </summary>
    private void RunScheduledBackups()
    {
        var backups = _settings.Backups;
        while (backups.Enabled)
        {
            Thread.Sleep(TimeSpan.FromSeconds(30));
            var slot = Backups.LatestDueSlot(backups, DateTime.Now);
            if (_server == null || slot == null || Backups.Exists(shard, slot.Value))
            {
                continue;
            }

            try
            {
                var error = Backups.Run(shard, _settings, Backups.ScheduledName(slot.Value));
                if (error != null)
                {
                    Alert($"scheduled backup {Backups.ScheduledName(slot.Value)} failed: {error}");
                    Update(s => { s.Errors++; s.LastError = $"backup failed: {error}"; });
                    continue;
                }

                Say($"scheduled backup {Backups.ScheduledName(slot.Value)} done.");

                if (backups.CheckAfterBackup)
                {
                    var broken = SaveCheck.Verify(root, shard, Path.Join(Backups.Folder(shard), Backups.ScheduledName(slot.Value)), backups.CheckTimeoutSeconds);
                    Say(broken == null ? "backup passed its save check." : $"BACKUP FAILED ITS SAVE CHECK: {broken}");
                    if (broken != null)
                    {
                        Alerts.Send(root, $"{shard.Name}: backup {Backups.ScheduledName(slot.Value)} FAILED ITS SAVE CHECK, so it may not restore: {broken}");
                        Update(s => { s.Errors++; s.LastError = "backup failed its save check"; });
                        continue;
                    }
                }

                // Only after the new one checks out, so a broken backup never pushes out the last good one.
                Backups.Prune(shard, backups, Say);

                if (backups.CopyTo.Length > 0)
                {
                    try
                    {
                        Backups.CopyOffsite(root, Path.Join(Backups.Folder(shard), Backups.ScheduledName(slot.Value)), backups.CopyTo, shard.Name, backups.Keep, Say);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or HostException)
                    {
                        Alert($"backup {Backups.ScheduledName(slot.Value)} was made, but copying it to {backups.CopyTo} failed: {e.Message}");
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or HostException)
            {
                Alert($"scheduled backup failed: {e.Message}");
            }
        }
    }

    // Files are monthly, so a file goes once its whole month is older than the cutoff.
    private void DeleteOldAnalytics(DateTime cutoff)
    {
        foreach (var file in Directory.GetFiles(shard.AnalyticsFolder, "*-????-??.jsonl"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (DateTime.TryParseExact(name[^7..], "yyyy-MM", null, System.Globalization.DateTimeStyles.AssumeUniversal, out var month) &&
                month.AddMonths(1) < cutoff)
            {
                File.Delete(file);
                Say($"deleted old analytics file {Path.GetFileName(file)}");
            }
        }
    }

    private void ForwardTypedCommands()
    {
        string? line;
        while ((line = Console.ReadLine()) != null)
        {
            var command = line.Trim();
            if (command.Length == 0)
            {
                continue;
            }

            if (command is "stop" or "shutdown")
            {
                _stopRequested = true;
            }

            // "[DoorGen" and the like run as game commands, and some ([Decorate) take minutes.
            var reply = ControlClient.Send(_settings.ControlPort, shard.ReadToken(), command, command.StartsWith('[') ? 660 : 10);
            Say(reply ?? "(server not reachable right now)");
        }
    }

    // Ctrl+C asks for a clean save-and-stop instead of killing the server.
    private void OnCancel(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        _stopRequested = true;
        Say("Stopping after a save (Ctrl+C)...");
        if (_server != null)
        {
            Say(ControlClient.Send(_settings.ControlPort, shard.ReadToken(), "stop") ?? "(server not reachable right now)");
        }
    }

    private void Mirror(string? line)
    {
        if (line == null)
        {
            return;
        }

        // A background host has no console (the one that started it may be gone), so it only writes the log.
        if (!background)
        {
            Console.WriteLine(line);
        }

        _log?.WriteLine(line);

        // ModernUO's Serilog console lines look like "[23:04:17 ERR] ...".
        if (line.Contains(" ERR] ") || line.Contains(" FTL] "))
        {
            Update(s => { s.Errors++; s.LastError = line; });
        }
    }

    private void Update(Action<HostState> change)
    {
        lock (_stateLock)
        {
            change(_state);
            _state.Write(shard);
        }
    }

    private void Say(string message) => Mirror($"[host {DateTime.Now:HH:mm:ss}] {message}");

    // Said, and sent to the owner (Alerts). When the host is about to end, it waits for the alert to go out first.
    private void Alert(string message, bool beforeExit = false)
    {
        Say(message);
        var sent = Alerts.Send(root, message.StartsWith(shard.Name, StringComparison.Ordinal) ? message : $"{shard.Name}: {message}");
        if (beforeExit)
        {
            sent.Wait(TimeSpan.FromSeconds(60));
        }
    }
}
