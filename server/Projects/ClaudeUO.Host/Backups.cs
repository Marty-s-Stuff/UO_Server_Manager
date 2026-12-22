using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ClaudeUO.Host;

/// <summary>
/// ClaudeUO's operator-scheduled backups: a full copy of the shard's Saves/ folder in
/// shards/&lt;name&gt;/ClaudeUO-Backups/&lt;yyyy-MM-dd_HHmm&gt; (scheduled) or manual_&lt;yyyy-MM-dd_HHmmss&gt;.
/// ModernUO's own AutoArchive keeps running beside this with its own settings in modernuo.json.
/// </summary>
public static class Backups
{
    private const string SlotFormat = "yyyy-MM-dd_HHmm";

    public static string Folder(Shard shard) => Path.Join(shard.Folder, "ClaudeUO-Backups");

    /// <summary>The newest scheduled slot at or before now (today's or yesterday's times), or null if none are set.</summary>
    public static DateTime? LatestDueSlot(HostSettings.BackupSettings settings, DateTime now)
    {
        DateTime? latest = null;
        foreach (var text in settings.Times)
        {
            if (!TimeSpan.TryParseExact(text, @"hh\:mm", CultureInfo.InvariantCulture, out var time))
            {
                continue;
            }

            var slot = now.Date + time;
            if (slot > now)
            {
                slot = slot.AddDays(-1);
            }

            if (latest == null || slot > latest)
            {
                latest = slot;
            }
        }

        return latest;
    }

    public static bool Exists(Shard shard, DateTime slot) => Directory.Exists(Path.Join(Folder(shard), slot.ToString(SlotFormat)));

    public static string ScheduledName(DateTime slot) => slot.ToString(SlotFormat);

    public static bool IsScheduled(string backup) =>
        DateTime.TryParseExact(Path.GetFileName(backup), SlotFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    public static string ManualName() => $"manual_{DateTime.Now:yyyy-MM-dd_HHmmss}";

    /// <summary>
    /// Saves (waiting until it's on disk), then copies Saves/. If another save lands during the copy the copy is
    /// thrown away and tried again, so a backup is never a mix of two saves. Returns an error message, or null.
    /// </summary>
    public static string? Run(Shard shard, HostSettings settings, string name)
    {
        var target = Path.Join(Folder(shard), name);
        var saves = Path.Join(shard.Folder, "Saves");

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var reply = ControlClient.Send(settings.ControlPort, shard.ReadToken(), "savewait", 150);
            if (reply != "ok saved")
            {
                return $"save before backup failed: {reply ?? "server not reachable"}";
            }

            var savedAt = Directory.GetLastWriteTimeUtc(saves);
            var temp = target + ".partial";
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, true);
            }

            try
            {
                CopyFolder(saves, temp);
            }
            catch (IOException)
            {
                // ModernUO's AutoArchive moves Saves/ aside on each save, so files can vanish mid-copy.
                savedAt = DateTime.MinValue;
            }

            if (Directory.GetLastWriteTimeUtc(saves) == savedAt)
            {
                Directory.Move(temp, target);
                return null;
            }

            Directory.Delete(temp, true);
        }

        return "saves kept changing during the copy (3 tries)";
    }

    /// <summary>Deletes the oldest scheduled backups beyond the keep count. Manual backups are left alone.</summary>
    public static void Prune(Shard shard, HostSettings.BackupSettings settings, Action<string> say) => Prune(Folder(shard), settings.Keep, say);

    /// <summary>The same for any backups folder (the login server's too).</summary>
    public static void Prune(string folder, int keep, Action<string> say)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        var scheduled = Directory.GetDirectories(folder)
            .Where(IsScheduled)
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
            .Skip(Math.Max(keep, 1));

        foreach (var old in scheduled)
        {
            Directory.Delete(old, true);
            say($"deleted old backup {Path.GetFileName(old)}");
        }
    }

    private static void CopyFolder(string from, string to)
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
