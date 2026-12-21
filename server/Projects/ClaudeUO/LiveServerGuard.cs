using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using Server.Json;

namespace Server.ClaudeUO;

/// <summary>
/// Refuses to start a ClaudeUO shard that would use a port or folder that belongs to another server on this machine (Data/claudeuo/live-guard.json).
/// Rules live in Data/claudeuo/live-guard.json; a missing or unreadable file, or a missing list, also refuses (fail safe).
/// </summary>
public static class LiveServerGuard
{
    private const string RulesPath = "Data/claudeuo/live-guard.json";

    // EX_CONFIG from sysexits.h. The host treats it as "never retry": restarting can't fix a forbidden config.
    public const int RefusedExitCode = 78;

    // Every ModernUO setting that names a folder the server writes to; unset ones fall back under BaseDirectory.
    private static readonly string[] _pathSettings =
    [
        "world.savePath",
        "world.tempSavePath",
        "autoArchive.archivePath",
        "autoArchive.backupPath",
        "autoArchive.tempArchivePath",
        "netstate.packetLoggingPath",
        "claudeuo.analytics.path"
    ];

    internal sealed class GuardRules
    {
        [JsonPropertyName("forbiddenPorts")]
        public int[] ForbiddenPorts { get; set; }

        [JsonPropertyName("forbiddenFolders")]
        public string[] ForbiddenFolders { get; set; }
    }

    // Priority 1: right after the engine's own first-boot prompts (priority 0) have filled in the listeners,
    // and before World.Load reads saves or NetState opens any port.
    [CallPriority(1)]
    public static void ConfigurePrompts()
    {
        var rules = JsonConfig.Deserialize<GuardRules>(Path.Join(Core.BaseDirectory, RulesPath));
        // A missing list means a typo or a wrong key, so it refuses; an empty one ([]) means nothing else to protect.
        var problems = rules?.ForbiddenPorts == null || rules.ForbiddenFolders == null
            ? [$"guard rules missing or unreadable: {RulesPath}"]
            : FindProblems(rules);

        if (problems.Count == 0)
        {
            return;
        }

        // Pre-Serilog phase, so Console is the only safe output here.
        Utility.PushColor(ConsoleColor.Red);
        Console.WriteLine("ClaudeUO live-server guard refused to start this shard:");
        foreach (var problem in problems)
        {
            Console.WriteLine($" - {problem}");
        }
        Utility.PopColor();

        Environment.Exit(RefusedExitCode);
    }

    internal static List<string> FindProblems(GuardRules rules)
    {
        var problems = new List<string>();

        foreach (var listener in ServerConfiguration.Listeners)
        {
            if (Array.IndexOf(rules.ForbiddenPorts, listener.Port) >= 0)
            {
                problems.Add($"listener {listener} uses a live server port");
            }
        }

        var paths = new List<string> { Core.BaseDirectory };
        paths.AddRange(ServerConfiguration.DataDirectories);
        paths.AddRange(ServerConfiguration.AssemblyDirectories);
        foreach (var key in _pathSettings)
        {
            var value = ServerConfiguration.GetSetting(key, (string)null);
            if (value != null)
            {
                paths.Add(value);
            }
        }

        foreach (var path in paths)
        {
            var fullPath = PathUtility.GetFullPath(path, Core.BaseDirectory);
            foreach (var folder in rules.ForbiddenFolders)
            {
                if (IsInsideFolder(fullPath, folder))
                {
                    problems.Add($"{fullPath} is inside live folder {folder}");
                }
            }
        }

        return problems;
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> itself or anything under it.</summary>
    internal static bool IsInsideFolder(string path, string folder)
    {
        // Windows paths are case-insensitive; Linux (WSL) paths are not, except Windows drives seen under /mnt
        // (/mnt/d/otherserver is the same folder as /mnt/d/OtherServer).
        var comparison = OperatingSystem.IsWindows() || folder.StartsWith("/mnt/", StringComparison.Ordinal)
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

        // The trailing separator keeps a look-alike such as D:\OtherServer2 from matching D:\OtherServer.
        return path.Equals(folder, comparison) ||
               path.StartsWith(folder + Path.DirectorySeparatorChar, comparison);
    }
}
