using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace ClaudeUO.Host;

/// <summary>
/// Step 9: moves a shard onto the current build (server/Distribution, after a dotnet build) safely. The new build is
/// first test-loaded against the shard's own saves in a throwaway copy; only then is it switched in, with the old
/// build kept in ClaudeUO-Builds/previous for a rollback. Fetching ModernUO's changes into the build stays a
/// separate step the owner approves.
/// </summary>
public static class Updates
{
    public static string BuildFolder(string root) => Path.Join(root, "server", "Distribution");

    private static string Previous(Shard shard) => Path.Join(shard.Folder, "ClaudeUO-Builds", "previous");

    private static string Record(Shard shard) => Path.Join(Previous(shard), "update.json");

    /// <summary>The files and folders of a build: everything but a shard's own data and settings.</summary>
    public static IEnumerable<string> BuildEntries(string folder) =>
        Directory.GetFileSystemEntries(folder).Where(e => Array.IndexOf(Wizard.NotBuild, Path.GetFileName(e)) < 0);

    /// <summary>Build files that differ between the current build and the shard's (new, changed or gone).</summary>
    public static List<string> Changes(string root, Shard shard)
    {
        // An added shard runs its owner's own build: nothing here applies to it.
        if (shard.Added)
        {
            return [];
        }

        var build = Files(BuildFolder(root));
        var mine = Files(shard.Folder);
        var changes = build.Where(f => !mine.TryGetValue(f.Key, out var m) || m != f.Value).Select(f => f.Key).ToList();
        changes.AddRange(mine.Keys.Where(k => !build.ContainsKey(k)));
        return changes;
    }

    // File.Copy keeps the write time, so size + write time tells a copied file from a rebuilt one.
    private static Dictionary<string, (long, DateTime)> Files(string folder)
    {
        var files = new Dictionary<string, (long, DateTime)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in BuildEntries(folder))
        {
            foreach (var file in Directory.Exists(entry) ? Directory.GetFiles(entry, "*", SearchOption.AllDirectories) : [entry])
            {
                var info = new FileInfo(file);
                files[Path.GetRelativePath(folder, file)] = (info.Length, info.LastWriteTimeUtc);
            }
        }

        return files;
    }

    public static string HistoryFile(Shard shard) => Path.Join(shard.LogFolder, "updates.jsonl");

    /// <summary>When a build was made: the newest of its main program files.</summary>
    public static DateTime? BuildTime(string folder) =>
        new[] { "ModernUO.dll", "Server.dll", Path.Join("Assemblies", "UOContent.dll"), Path.Join("Assemblies", "ClaudeUO.dll") }
            .Select(f => Path.Join(folder, f)).Where(File.Exists).Select(File.GetLastWriteTimeUtc)
            .DefaultIfEmpty().Max() is var time && time != default ? time : null;

    public static DateTime? PreviousBuildTime(Shard shard) => File.Exists(Record(shard)) ? BuildTime(Previous(shard)) : null;

    public static void Update(string root, Shard shard, Action<string> say) => Recorded(shard, "update", () => DoUpdate(root, shard, say));

    public static void Rollback(string root, Shard shard, Action<string> say) => Recorded(shard, "rollback", () => DoRollback(root, shard, say));

    // Every update and rollback, worked or not, goes in Logs/updates.jsonl for the panel's history.
    private static void Recorded(Shard shard, string what, Action action)
    {
        string? error = null;
        try
        {
            action();
        }
        catch (HostException e)
        {
            error = e.Message.Split('\n')[0];
            throw;
        }
        finally
        {
            Directory.CreateDirectory(shard.LogFolder);
            File.AppendAllText(HistoryFile(shard), new JsonObject
            {
                ["utc"] = DateTime.UtcNow, ["what"] = what, ["ok"] = error == null, ["note"] = error
            }.ToJsonString() + "\n");
        }
    }

    private static void DoUpdate(string root, Shard shard, Action<string> say)
    {
        if (shard.Added)
        {
            throw new HostException($"{shard.Name} runs its own ModernUO build: update it there, not with uosm");
        }

        var changes = Changes(root, shard);
        if (changes.Count == 0)
        {
            say($"{shard.Name} already runs the current build.");
            return;
        }

        say($"{changes.Count} build file(s) changed. Testing the new build against {shard.Name}'s saves first...");
        var settings = HostSettings.Load(shard);
        var running = shard.IsHosted();
        var backup = $"before-update_{DateTime.Now:yyyy-MM-dd_HHmmss}";
        var backupPath = Path.Join(Backups.Folder(shard), backup);
        if (running)
        {
            var error = Backups.Run(shard, settings, backup);
            if (error != null)
            {
                throw new HostException($"could not back up first ({error}); nothing changed");
            }
        }
        else
        {
            var saves = Path.Join(shard.Folder, "Saves");
            Directory.CreateDirectory(backupPath);
            if (Directory.Exists(saves))
            {
                SaveCheck.CopyFolder(saves, backupPath);
            }
        }

        var broken = SaveCheck.Verify(root, shard, backupPath, settings.Backups.CheckTimeoutSeconds, BuildFolder(root));
        if (broken != null)
        {
            throw new HostException($"the new build did not load {shard.Name}'s saves, so nothing was switched:\n{broken}");
        }

        say("The new build loads its saves. Switching...");
        if (running && Program.Command(shard, "stop") != 0)
        {
            throw new HostException("the shard did not stop; nothing was switched");
        }

        Swap(shard, BuildFolder(root), copy: true);
        File.WriteAllText(Record(shard), new JsonObject { ["switchedUtc"] = DateTime.UtcNow, ["backup"] = backup }.ToJsonString());

        if (running && Program.Start(root, shard) != 0)
        {
            throw new HostException("switched, but it did not start again; see its Logs/host-console.log");
        }

        say($"{shard.Name} now runs the current build. The old one is kept: uosm rollback {shard.Name}");
    }

    /// <summary>
    /// Puts the previous build back. Saves written by the newer build are kept if the old build can load them;
    /// otherwise the backup taken just before the update is restored (the newer saves are kept as pre-restore_...).
    /// </summary>
    private static void DoRollback(string root, Shard shard, Action<string> say)
    {
        if (shard.Added)
        {
            throw new HostException($"{shard.Name} runs its own ModernUO build: update it there, not with uosm");
        }

        if (!File.Exists(Record(shard)))
        {
            throw new HostException($"{shard.Name} has no previous build to go back to");
        }

        var running = shard.IsHosted();
        if (running && Program.Command(shard, "stop") != 0)
        {
            throw new HostException("the shard did not stop; nothing was rolled back");
        }

        var record = JsonNode.Parse(File.ReadAllText(Record(shard)))!;
        var saves = Path.Join(shard.Folder, "Saves");
        var settings = HostSettings.Load(shard);

        // Test a copy (the check marks the folder it tests), which also stays as a backup of the newer saves.
        var current = Path.Join(Backups.Folder(shard), $"before-rollback_{DateTime.Now:yyyy-MM-dd_HHmmss}");
        Directory.CreateDirectory(current);
        if (Directory.Exists(saves))
        {
            SaveCheck.CopyFolder(saves, current);
        }

        var keepSaves = SaveCheck.Verify(root, shard, current, settings.Backups.CheckTimeoutSeconds, Previous(shard)) == null;

        // Swap moves the previous build in and the current one out to "previous", so a second rollback undoes the first.
        var staging = Path.Join(shard.Folder, "ClaudeUO-Builds", "rolling-back");
        if (Directory.Exists(staging))
        {
            Directory.Delete(staging, true);
        }

        Directory.Move(Previous(shard), staging);
        Swap(shard, staging, copy: false);
        Directory.Delete(staging, true);
        File.WriteAllText(Record(shard), record.ToJsonString());

        if (keepSaves)
        {
            say("Previous build back. It loads the current saves, so they were kept.");
        }
        else
        {
            var backup = Path.Join(Backups.Folder(shard), record["backup"]!.GetValue<string>());
            var undo = SaveCheck.Restore(shard, backup);
            say($"Previous build back. It could not load the newer saves, so {Path.GetFileName(backup)} was restored (newer saves kept as {Path.GetFileName(undo)}).");
        }

        if (running && Program.Start(root, shard) != 0)
        {
            throw new HostException("rolled back, but it did not start again; see its Logs/host-console.log");
        }
    }

    // Moves the shard's build into ClaudeUO-Builds/previous, then brings the given build in (copied, or moved).
    private static void Swap(Shard shard, string from, bool copy)
    {
        var previous = Previous(shard);
        if (Directory.Exists(previous))
        {
            Directory.Delete(previous, true);
        }

        Directory.CreateDirectory(previous);
        foreach (var entry in BuildEntries(shard.Folder).ToList())
        {
            var target = Path.Join(previous, Path.GetFileName(entry));
            if (Directory.Exists(entry))
            {
                Directory.Move(entry, target);
            }
            else
            {
                File.Move(entry, target);
            }
        }

        foreach (var entry in BuildEntries(from).ToList())
        {
            var name = Path.GetFileName(entry);
            var target = Path.Join(shard.Folder, name);
            if (name == "update.json")
            {
                continue;
            }

            if (Directory.Exists(entry))
            {
                if (copy)
                {
                    SaveCheck.CopyFolder(entry, target);
                }
                else
                {
                    Directory.Move(entry, target);
                }
            }
            else if (copy)
            {
                File.Copy(entry, target);
            }
            else
            {
                File.Move(entry, target);
            }
        }
    }
}
