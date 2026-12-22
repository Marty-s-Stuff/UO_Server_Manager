using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeUO.Host;

/// <summary>
/// Who did what: every action taken in the panel (written here, to staff-log.jsonl next to panel.json) merged with
/// the staff commands used in the game, which ModernUO already writes to each shard's Logs\Commands.
/// </summary>
public static partial class StaffLog
{
    public sealed record Entry(DateTime Utc, string Who, string Shard, string What, string Where);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly object Writing = new(); // the panel answers requests in parallel

    private static string File(string root) => Path.Join(root, "staff-log.jsonl");

    public static void Record(string root, string who, string shard, string what)
    {
        var line = JsonSerializer.Serialize(new Entry(DateTime.UtcNow, who, shard, what, "panel"), Json) + "\n";
        lock (Writing)
        {
            System.IO.File.AppendAllText(File(root), line);
        }
    }

    /// <summary>The last days of both, newest first, at most 2000; shard "" = every shard.</summary>
    public static List<Entry> Read(string root, string shard, int days)
    {
        var since = DateTime.UtcNow.AddDays(-days);
        var entries = new List<Entry>();
        if (System.IO.File.Exists(File(root)))
        {
            foreach (var line in Lines(File(root)))
            {
                if (JsonSerializer.Deserialize<Entry>(line, Json) is { } e && e.Utc >= since && (shard.Length == 0 || e.Shard == shard))
                {
                    entries.Add(e);
                }
            }
        }

        var shards = Path.Join(root, "shards");
        foreach (var folder in shard.Length > 0 ? [Path.Join(shards, shard)] : Directory.Exists(shards) ? Directory.GetDirectories(shards) : [])
        {
            var logs = Path.Join(folder, "Logs", "Commands");
            // Only the daily files: the per-level subfolders hold the same lines again, sorted by staff member.
            foreach (var file in Directory.Exists(logs) ? Directory.GetFiles(logs, "*.log") : [])
            {
                if (System.IO.File.GetLastWriteTimeUtc(file) >= since)
                {
                    entries.AddRange(ReadGameLog(file, Path.GetFileName(folder), since));
                }
            }
        }

        return entries.OrderByDescending(e => e.Utc).Take(2000).ToList();
    }

    // Shared reading: a running shard keeps its day's command log open for writing, and Record appends meanwhile.
    private static IEnumerable<string> Lines(string file)
    {
        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    // Lines look like: 12/21/2026 23:30:04: 127.0.0.1: GameMaster 0x00000123 "Name" ('account') used command 'tele '
    // ModernUO writes the time (UTC) in this machine's culture, so it is read back in the same one.
    private static IEnumerable<Entry> ReadGameLog(string file, string shard, DateTime since)
    {
        foreach (var line in Lines(file))
        {
            var m = GameLine().Match(line);
            if (m.Success && DateTime.TryParse(m.Groups["time"].Value, CultureInfo.CurrentCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc) && utc >= since)
            {
                var account = m.Groups["account"].Value.Trim('\'');
                yield return new Entry(utc, account is "" or "no account" ? m.Groups["name"].Value : $"{m.Groups["name"].Value} ({account})", shard, m.Groups["what"].Value, "game");
            }
        }
    }

    [GeneratedRegex("""^(?<time>.+?(?:\d|[AP]M)): .*?: \w+ 0x[0-9A-Fa-f]+ "(?<name>[^"]*)"(?: \((?<account>[^)]*)\))? (?<what>.+)$""")]
    private static partial Regex GameLine();
}
