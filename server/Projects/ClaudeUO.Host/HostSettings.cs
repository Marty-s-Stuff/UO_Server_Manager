using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClaudeUO.Host;

/// <summary>
/// Per-shard operator settings, in shards/&lt;name&gt;/host.json. Every time, count and limit is here, nothing is
/// hard-coded; a missing file or key gets the default below and the file is rewritten so the operator can see it.
/// </summary>
public sealed class HostSettings
{
    // The name players see in the login server's shard list; empty = the folder name (which commands keep using).
    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = "";

    [JsonPropertyName("controlPort")]
    public int ControlPort { get; set; }

    // The exit code ModernUO uses to ask for a restart (its server.restartExitCode). Any 1-255 code no one else uses.
    [JsonPropertyName("restartExitCode")]
    public int RestartExitCode { get; set; } = 75;

    [JsonPropertyName("stopTimeoutSeconds")]
    public int StopTimeoutSeconds { get; set; } = 120;

    [JsonPropertyName("backups")]
    public BackupSettings Backups { get; set; } = new();

    public sealed class BackupSettings
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        // Local times of day ("HH:mm") to back up at. Default: once a day.
        [JsonPropertyName("times")]
        public string[] Times { get; set; } = ["04:00"];

        // Scheduled backups kept; older ones are deleted. Manual backups are never deleted automatically.
        [JsonPropertyName("keep")]
        public int Keep { get; set; } = 7;

        // Test-load every new backup in a throwaway copy, so a broken one is flagged before it's needed.
        [JsonPropertyName("checkAfterBackup")]
        public bool CheckAfterBackup { get; set; } = true;

        [JsonPropertyName("checkTimeoutSeconds")]
        public int CheckTimeoutSeconds { get; set; } = 300;

        // A second folder (another drive, a USB disk, a network share) that gets a copy of every scheduled backup, in
        // <copyTo>\<shard>, kept to the same count: a dead disk then doesn't take the backups with it. Empty = off.
        [JsonPropertyName("copyTo")]
        public string CopyTo { get; set; } = "";
    }

    [JsonPropertyName("restarts")]
    public RestartSettings Restarts { get; set; } = new();

    // Another shard (its folder name) whose newest checked scheduled backup replaces this shard's world each time a new
    // one appears, as for a test shard that follows a main one. Empty = off.
    [JsonPropertyName("copyWorldFrom")]
    public string CopyWorldFrom { get; set; } = "";

    // Shown to each player as they enter the world. Empty = none.
    [JsonPropertyName("motd")]
    public string Motd { get; set; } = "";

    // Broadcasts to everyone playing, each at its own daily times and/or every so many minutes.
    [JsonPropertyName("messages")]
    public List<ScheduledMessage> Messages { get; set; } = [];

    public sealed class ScheduledMessage
    {
        [JsonPropertyName("text")]
        public string Text { get; set; } = "";

        // Local times of day ("HH:mm").
        [JsonPropertyName("times")]
        public string[] Times { get; set; } = [];

        // 0 = only at its times.
        [JsonPropertyName("everyMinutes")]
        public int EveryMinutes { get; set; }
    }

    public sealed class RestartSettings
    {
        // Local times of day ("HH:mm") to restart at. Default: none; a restart is only scheduled when the operator asks.
        [JsonPropertyName("times")]
        public string[] Times { get; set; } = [];

        // Players get a broadcast this many minutes before, then at 5 and 1 minutes.
        [JsonPropertyName("warnMinutes")]
        public int WarnMinutes { get; set; } = 10;
    }

    [JsonPropertyName("analytics")]
    public AnalyticsSettings Analytics { get; set; } = new();

    public sealed class AnalyticsSettings
    {
        // How often the host records how many players are online (the "online over time" and peak-hours graphs).
        [JsonPropertyName("sampleSeconds")]
        public int SampleSeconds { get; set; } = 300;

        // Analytics files (sessions and online samples) older than this are deleted.
        [JsonPropertyName("keepDays")]
        public int KeepDays { get; set; } = 365;
    }

    [JsonPropertyName("crashRestart")]
    public CrashRestartSettings CrashRestart { get; set; } = new();

    public sealed class CrashRestartSettings
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        // A run shorter than this counts as a fast failure; a longer run resets the back-off.
        [JsonPropertyName("fastFailSeconds")]
        public int FastFailSeconds { get; set; } = 60;

        // Give up after this many fast failures in a row, so a broken shard doesn't restart forever.
        [JsonPropertyName("maxFastFailures")]
        public int MaxFastFailures { get; set; } = 5;

        [JsonPropertyName("backoffStartSeconds")]
        public int BackoffStartSeconds { get; set; } = 5;

        [JsonPropertyName("backoffMaxSeconds")]
        public int BackoffMaxSeconds { get; set; } = 300;
    }

    private static readonly JsonSerializerOptions _options = new() { WriteIndented = true };

    public static HostSettings Load(Shard shard)
    {
        var path = Path.Join(shard.Folder, "host.json");
        var settings = File.Exists(path)
            ? JsonSerializer.Deserialize<HostSettings>(File.ReadAllText(path), _options) ?? new HostSettings()
            : new HostSettings();

        if (settings.ControlPort == 0)
        {
            // Game port + 1000 keeps each shard's control port next to its game port and easy to spot.
            settings.ControlPort = shard.GamePort() + 1000;
        }

        settings.Save(shard);
        return settings;
    }

    public static HostSettings Parse(string json) =>
        JsonSerializer.Deserialize<HostSettings>(json, _options) ?? throw new HostException("settings are empty");

    public void Save(Shard shard) => File.WriteAllText(Path.Join(shard.Folder, "host.json"), JsonSerializer.Serialize(this, _options));

    public string ToJson() => JsonSerializer.Serialize(this, _options);
}
