using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClaudeUO.Host;

/// <summary>
/// What the supervisor knows about its shard, in shards/&lt;name&gt;/Logs/host-state.json. Other processes
/// (the status command, later the panel) read it, since they can't see the supervisor's memory.
/// </summary>
public sealed class HostState
{
    [JsonPropertyName("state")]
    public string State { get; set; } = "stopped";

    [JsonPropertyName("hostPid")]
    public int HostPid { get; set; }

    [JsonPropertyName("serverPid")]
    public int? ServerPid { get; set; }

    [JsonPropertyName("serverStartedUtc")]
    public DateTime? ServerStartedUtc { get; set; }

    [JsonPropertyName("restarts")]
    public int Restarts { get; set; }

    [JsonPropertyName("lastExitCode")]
    public int? LastExitCode { get; set; }

    [JsonPropertyName("lastExitUtc")]
    public DateTime? LastExitUtc { get; set; }

    // Error and fatal log lines since this host started (ModernUO's "[hh:mm:ss ERR]" / "FTL" lines).
    [JsonPropertyName("errors")]
    public int Errors { get; set; }

    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }

    private static readonly JsonSerializerOptions _options = new() { WriteIndented = true };

    public static string PathFor(Shard shard) => Path.Join(shard.LogFolder, "host-state.json");

    public static HostState? Read(Shard shard)
    {
        try
        {
            return JsonSerializer.Deserialize<HostState>(File.ReadAllText(PathFor(shard)), _options);
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Write-then-rename, so a reader never sees a half-written file.</summary>
    public void Write(Shard shard)
    {
        var path = PathFor(shard);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, _options));
        File.Move(temp, path, true);
    }
}
