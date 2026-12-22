using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeUO.Host;

/// <summary>
/// One shard = one folder under shards/, holding its own build copy, Configuration, Saves and Logs. An added shard
/// (AddShard.Add) runs in the owner's own ModernUO folder instead: shards/&lt;name&gt;/folder.txt names it.
/// </summary>
public sealed class Shard
{
    public const string LinkFile = "folder.txt";

    public string Name { get; }
    public string Folder { get; }

    /// <summary>Runs the owner's own ModernUO build, which UOSM never updates or replaces.</summary>
    public bool Added { get; }

    public Shard(string root, string name)
    {
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains(".."))
        {
            throw new HostException($"bad shard name: {name}");
        }

        Name = name;
        var link = Path.Join(root, "shards", name, LinkFile);
        Added = File.Exists(link);
        Folder = Added ? File.ReadAllText(link).Trim() : Path.Join(root, "shards", name);
        if (!File.Exists(ServerExe))
        {
            throw new HostException($"no shard at {Folder} (missing {Path.GetFileName(ServerExe)})");
        }
    }

    public string ServerExe => Path.Join(Folder, OperatingSystem.IsWindows() ? "ModernUO.exe" : "ModernUO");
    public string ConfigFile => Path.Join(Folder, "Configuration", "modernuo.json");
    public string TokenFile => Path.Join(Folder, "Configuration", "claudeuo-control.token");
    public string RestartRequestFile => Path.Join(Folder, "Configuration", "claudeuo-restart.request");
    public string LockFile => Path.Join(Folder, "host.lock");
    public string LogFolder => Path.Join(Folder, "Logs");

    // Same setting and default as ClaudeUO's PlaySessions on the server side.
    public string AnalyticsFolder =>
        Path.GetFullPath(ReadConfig()["settings"]?["claudeuo.analytics.path"]?.GetValue<string>() ?? "Analytics", Folder);

    public int GamePort()
    {
        var listeners = ReadConfig()["listeners"]?.AsArray();
        var first = listeners is { Count: > 0 } ? listeners[0]?.GetValue<string>() : null;
        return first != null && int.TryParse(first[(first.LastIndexOf(':') + 1)..], out var port)
            ? port
            : throw new HostException($"{ConfigFile} has no listener");
    }

    public string ReadToken() =>
        File.Exists(TokenFile) ? File.ReadAllText(TokenFile).Trim() : throw new HostException("shard has no control token yet");

    /// <summary>Writes the host's settings into the shard's modernuo.json and a fresh control token.</summary>
    public void PrepareForLaunch(HostSettings settings)
    {
        var config = ReadConfig();
        var values = config["settings"] as JsonObject ?? new JsonObject();
        config["settings"] = values;
        values["claudeuo.controlPort"] = settings.ControlPort.ToString();
        values["server.restartExitCode"] = settings.RestartExitCode.ToString();
        // Hosted shards take players only through the login server (LoginLink refuses direct logins).
        values["claudeuo.loginServerOnly"] = "true";
        // Where [Map sends players: the world map lives on the login server's sign-up site.
        var root = Path.GetDirectoryName(Path.GetDirectoryName(Folder))!;
        var signupUrl = LoginServer.LoadSettings(root).SignupUrl;
        values["claudeuo.mapUrl"] = signupUrl.Length > 0 ? $"{signupUrl.TrimEnd('/')}/worldmap" : "";
        // uosm.json's client lock applies to every shard, from its next start (ClientLock; empty = any client).
        values["claudeuo.clientTag"] = Setup.Load(root).ClientTag;
        values["claudeuo.motd"] = settings.Motd;
        File.WriteAllText(ConfigFile, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        File.Delete(RestartRequestFile);

        // A new token every launch, so a copied or leaked token file stops working at the next start.
        File.WriteAllText(TokenFile, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
    }

    /// <summary>True while a host holds this shard's lock (the lock is released by the OS if the host dies).</summary>
    public bool IsHosted()
    {
        if (!File.Exists(LockFile))
        {
            return false;
        }

        try
        {
            using var probe = new FileStream(LockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    // A running server reads modernuo.json only at startup, so a change here applies at its next start.
    public string? ServerSetting(string key) => (ReadConfig()["settings"] as JsonObject)?[key]?.GetValue<string>();

    public void SetServerSetting(string key, string value)
    {
        var config = ReadConfig();
        var values = config["settings"] as JsonObject ?? new JsonObject();
        config["settings"] = values;
        values[key] = value;
        File.WriteAllText(ConfigFile, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private JsonObject ReadConfig() =>
        JsonNode.Parse(File.ReadAllText(ConfigFile)) as JsonObject ?? throw new HostException($"{ConfigFile} is not a JSON object");
}

public sealed class HostException(string message) : Exception(message);
