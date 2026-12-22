using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;

namespace ClaudeUO.Host;

/// <summary>
/// Step 6: test-loads a backup in a throwaway copy of the shard (shards/&lt;name&gt;/.verify) and restores backups.
/// The result is left in the backup folder as "verified.json" or "BROKEN.txt", so the panel can show it.
/// </summary>
public static class SaveCheck
{
    // Folders in a shard that aren't part of its build and must not be copied into the throwaway copy.
    private static readonly string[] _notBuild =
        ["Saves", "Saves.next", "ClaudeUO-Backups", "ClaudeUO-Builds", "Backups", "Archives", "Logs", "Analytics", "temp", ".verify", ".verify.lock"];

    public static string VerifiedFile(string backup) => Path.Join(backup, "verified.json");

    // Outside Saves, so a character package is never mistaken for part of the world or copied into a backup.
    public static string ExportFile(Shard shard) => Path.Join(shard.Folder, "Configuration", "claudeuo-restore-player.bin");
    public static string BrokenFile(string backup) => Path.Join(backup, "BROKEN.txt");

    // A lock file rather than a lock statement: the panel, the CLI and each shard's supervisor are separate processes.
    private static FileStream WaitForGate(Shard shard)
    {
        while (true)
        {
            try
            {
                return new FileStream(Path.Join(shard.Folder, ".verify.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException)
            {
                Thread.Sleep(1000);
            }
        }
    }

    /// <summary>
    /// Returns null when the backup loads, or the reason it doesn't. With newBuild, the copy runs that build (with the
    /// shard's own Configuration) instead of the shard's: that's how an update is tested before it's switched in.
    /// With exportCharacter, the copy also packs that character (PlayerRestore) into ExportFile(shard).
    /// </summary>
    public static string? Verify(string root, Shard shard, string backup, int timeoutSeconds, string? newBuild = null, string? exportCharacter = null)
    {
        // A run that also exports a character says why it failed, but never marks the backup broken: that run did more
        // than load the world, so its failure isn't the backup's.
        string Failed(string reason) => exportCharacter == null ? Fail(backup, reason) : throw new HostException(reason);

        // Checks of one shard share .verify, so a second one (another click, the CLI, the scheduler) waits its turn.
        using var gate = WaitForGate(shard);
        var work = Path.Join(shard.Folder, ".verify");
        if (Directory.Exists(work))
        {
            Directory.Delete(work, true);
        }

        try
        {
            // Made up front: Linux lists a folder in no set order, so a file may come before any subfolder copy makes it.
            Directory.CreateDirectory(work);
            foreach (var entry in Directory.GetFileSystemEntries(shard.Folder))
            {
                var name = Path.GetFileName(entry);
                if (Array.IndexOf(_notBuild, name) >= 0 || name is "host.json" or "host.lock" || newBuild != null && name != "Configuration")
                {
                    continue;
                }

                if (Directory.Exists(entry))
                {
                    CopyFolder(entry, Path.Join(work, name));
                }
                else
                {
                    File.Copy(entry, Path.Join(work, name));
                }
            }

            foreach (var entry in newBuild == null ? Array.Empty<string>() : Updates.BuildEntries(newBuild))
            {
                if (Directory.Exists(entry))
                {
                    CopyFolder(entry, Path.Join(work, Path.GetFileName(entry)));
                }
                else
                {
                    File.Copy(entry, Path.Join(work, Path.GetFileName(entry)));
                }
            }

            CopyFolder(backup, Path.Join(work, "Saves"));
            File.Delete(Path.Join(work, "Saves", "verified.json"));
            File.Delete(Path.Join(work, "Saves", "BROKEN.txt"));

            // The copy must not seed accounts, sample analytics or open the control channel: it only loads and exits.
            File.Delete(Path.Join(work, "Configuration", "claudeuo-test-accounts.json"));
            var configFile = Path.Join(work, "Configuration", "modernuo.json");
            var config = JsonNode.Parse(File.ReadAllText(configFile))!.AsObject();
            var settings = config["settings"]!.AsObject();
            settings["claudeuo.verifyOnly"] = "true";
            settings["claudeuo.controlPort"] = "0";
            settings["claudeuo.analytics.enabled"] = "false";
            if (exportCharacter != null)
            {
                settings["claudeuo.exportCharacter"] = exportCharacter;
            }

            // A broken save crashes the load; the crash handler must not relaunch it or copy files around.
            settings["crashGuard.restartServer"] = "false";
            settings["crashGuard.saveBackup"] = "false";
            settings["crashGuard.generateReport"] = "false";
            File.WriteAllText(configFile, config.ToJsonString());

            var info = new ProcessStartInfo(Path.Join(work, Path.GetFileName(shard.ServerExe)))
            {
                WorkingDirectory = work,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            info.Environment["DOTNET_ROOT"] = Path.Join(root, "dotnet");

            using var server = Process.Start(info) ?? throw new HostException("could not start the check");
            var output = server.StandardOutput.ReadToEndAsync();
            var errors = server.StandardError.ReadToEndAsync();
            if (!server.WaitForExit(TimeSpan.FromSeconds(timeoutSeconds)))
            {
                server.Kill(true);
                return Failed($"did not finish loading within {timeoutSeconds}s");
            }

            var resultFile = Path.Join(work, "Configuration", "claudeuo-verify.result");
            if (server.ExitCode != 0 || !File.Exists(resultFile))
            {
                return Failed($"the world did not load (server exit code {server.ExitCode}):\n{Tail(output.Result + errors.Result)}");
            }

            File.WriteAllText(VerifiedFile(backup), File.ReadAllText(resultFile));
            File.Delete(BrokenFile(backup));
            if (exportCharacter != null)
            {
                var exported = File.ReadAllText(Path.Join(work, "Configuration", "claudeuo-export.result"));
                if (!exported.StartsWith("ok ", StringComparison.Ordinal))
                {
                    throw new HostException(exported.Replace("error ", ""));
                }

                File.Move(Path.Join(work, "Configuration", "claudeuo-export.bin"), ExportFile(shard), true);
            }

            return null;
        }
        finally
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, true);
            }
        }
    }

    /// <summary>
    /// Replaces the shard's Saves/ with a backup. The shard must be stopped. The current saves are kept as a
    /// pre-restore backup first, so a restore can always be undone.
    /// </summary>
    public static string Restore(Shard shard, string backup)
    {
        if (shard.IsHosted())
        {
            throw new HostException($"stop {shard.Name} first");
        }

        if (File.Exists(BrokenFile(backup)))
        {
            throw new HostException($"{Path.GetFileName(backup)} failed its save check; not restoring it");
        }

        return ReplaceSaves(shard, backup, "pre-restore");
    }

    /// <summary>
    /// Restore's work, also used by a world copy while its own host has the server down between runs. Returns the undo
    /// copy (&lt;undoPrefix&gt;_&lt;time&gt; in the backups folder) of the saves it replaced.
    /// </summary>
    internal static string ReplaceSaves(Shard shard, string backup, string undoPrefix)
    {
        var saves = Path.Join(shard.Folder, "Saves");
        var undo = Path.Join(Backups.Folder(shard), $"{undoPrefix}_{DateTime.Now:yyyy-MM-dd_HHmmss}");
        if (Directory.Exists(saves))
        {
            Directory.CreateDirectory(Backups.Folder(shard));
            Directory.Move(saves, undo);
        }

        // A staged save left by a crash would be promoted over the restored one at the next start.
        var staged = Path.Join(shard.Folder, "Saves.next");
        if (Directory.Exists(staged))
        {
            Directory.Delete(staged, true);
        }

        CopyFolder(backup, saves);
        File.Delete(Path.Join(saves, "verified.json"));
        File.Delete(Path.Join(saves, "BROKEN.txt"));
        return undo;
    }

    private static string Fail(string backup, string reason)
    {
        File.WriteAllText(BrokenFile(backup), reason);
        File.Delete(VerifiedFile(backup));
        return reason;
    }

    private static string Tail(string text)
    {
        var lines = text.TrimEnd().Split('\n');
        return string.Join('\n', lines[Math.Max(0, lines.Length - 12)..]);
    }

    internal static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Join(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }
}
