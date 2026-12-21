using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeUO.Host;

/// <summary>
/// Step 7: makes a ready-to-start shard folder: a copy of the current build, its settings, its era and its first
/// admin account, so it starts headless with no console questions.
/// </summary>
public static class Wizard
{
    // Expansion order in Data/expansions.json (ModernUO's Expansion enum).
    private static readonly string[] _eras = ["None", "T2A", "UOR", "UOTD", "LBR", "AOS", "SE", "ML", "SA", "HS", "TOL", "EJ"];

    // Not part of a build: per-shard data that a new shard must not inherit.
    internal static readonly string[] NotBuild =
        ["Saves", "Saves.next", "Logs", "Backups", "Archives", "temp", "Configuration", "Analytics", "ClaudeUO-Backups", "ClaudeUO-Builds", ".verify", ".verify.lock", "host.json", "host.lock"];

    /// <summary>
    /// Takes a stopped shard out of ClaudeUO by moving its folder (world, backups, settings) to deleted\&lt;name&gt;_&lt;time&gt;,
    /// so a slip can still be undone by moving it back. Returns where it went. An added shard's own folder stays where
    /// it is, given back as it was (its listeners, without ClaudeUO.dll), so it runs on its own again.
    /// </summary>
    public static string Delete(string root, string name)
    {
        var shard = new Shard(root, name);
        if (shard.IsHosted())
        {
            throw new HostException($"stop {name} first");
        }

        var to = Path.Join(root, "deleted", $"{name}_{DateTime.Now:yyyy-MM-dd_HHmmss}");
        Directory.CreateDirectory(Path.Join(root, "deleted"));
        try
        {
            // shards\<name> itself: for an added shard that's only its link, so the owner's own folder stays put.
            if (shard.Added)
            {
                Release(shard, Path.Join(root, "shards", name));
            }

            Directory.Move(Path.Join(root, "shards", name), to);
        }
        catch (IOException e)
        {
            throw new HostException($"could not move {name} (is a file in it open?): {e.Message}");
        }

        return shard.Added ? shard.Folder : to;
    }

    // Undoes what Add changed in the owner's folder.
    private static void Release(Shard shard, string link)
    {
        var configFile = Path.Join(shard.Folder, "Configuration", "modernuo.json");
        var json = JsonNode.Parse(File.ReadAllText(configFile))!.AsObject();
        json["listeners"] = JsonNode.Parse(File.ReadAllText(Path.Join(link, OriginalListeners)));
        File.WriteAllText(configFile, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var assemblies = Path.Join(shard.Folder, "Data", "assemblies.json");
        var list = JsonNode.Parse(File.ReadAllText(assemblies))!.AsArray();
        list.Remove(list.FirstOrDefault(a => a!.GetValue<string>() == "ClaudeUO.dll"));
        File.WriteAllText(assemblies, list.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    public static int Create(string root, string name, int port, string era)
    {
        Make(root, name, port, era);
        Console.WriteLine($"Shard {name} created: port {port}, era {era}. Players reach it through the login server.");
        Console.WriteLine($"Start it with: uosm start {name}");
        return 0;
    }

    // Kept beside an added shard's link: its listeners before Add, put back by Delete.
    private const string OriginalListeners = "original-listeners.json";

    public static int AddExisting(string root, string name, string folder, int port)
    {
        Add(root, name, folder, port, Console.WriteLine);
        Console.WriteLine($"Shard {name} added: it runs in {folder} on port {port}, behind the login server.");
        Console.WriteLine($"Start it with: uosm start {name}");
        return 0;
    }

    /// <summary>
    /// Adds a shard the owner built themselves from ModernUO, run in place in its folder (their Distribution folder,
    /// with ModernUO.exe in it). UOSM's ClaudeUO.dll is compiled against that build's own DLLs, so it fits it exactly;
    /// a build without UOSM's Mobile.NoClientMessage hook gets it without console-command replies. The shard is set to
    /// listen on 127.0.0.1:port behind the login server. Its build is never updated or replaced by uosm.
    /// </summary>
    public static void Add(string root, string name, string folder, int port, Action<string> say)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var link = Path.Join(root, "shards", name);
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('.'))
        {
            throw new HostException($"bad shard name: {name}");
        }

        if (Directory.Exists(link))
        {
            throw new HostException($"shard {name} already exists");
        }

        var exe = OperatingSystem.IsWindows() ? "ModernUO.exe" : "ModernUO";
        foreach (var file in new[] { exe, "Server.dll", "Logger.dll", Path.Join("Assemblies", "UOContent.dll"), Path.Join("Data", "assemblies.json") })
        {
            if (!File.Exists(Path.Join(folder, file)))
            {
                throw new HostException($"{folder} isn't a built ModernUO folder (no {file}); pick the Distribution folder");
            }
        }

        var config = Path.Join(folder, "Configuration");
        if (!File.Exists(Path.Join(config, "modernuo.json")) || !File.Exists(Path.Join(config, "expansion.json")))
        {
            throw new HostException("start this ModernUO once on its own first, so it has its settings and era, then stop it and add it");
        }

        if (Inside(folder, Path.Join(root, "shards")) || Inside(folder, Path.Join(root, "server")))
        {
            throw new HostException("pick a ModernUO folder outside UO Shard Manager's own folders");
        }

        CheckPort(root, Path.Join(root, "server", "Distribution"), port);
        foreach (var other in Directory.Exists(Path.Join(root, "shards")) ? Directory.GetDirectories(Path.Join(root, "shards")) : [])
        {
            if (File.Exists(Path.Join(other, Shard.LinkFile)) &&
                Path.GetFullPath(File.ReadAllText(Path.Join(other, Shard.LinkFile)).Trim()).Equals(folder, StringComparison.OrdinalIgnoreCase))
            {
                throw new HostException($"that folder is already shard {Path.GetFileName(other)}");
            }
        }

        say("Building UO Shard Manager's part for this ModernUO...");
        BuildClaudeUO(root, folder);

        // ModernUO loads the DLLs listed here; the guard needs its rules next to the shard's other data.
        var assemblies = Path.Join(folder, "Data", "assemblies.json");
        var list = JsonNode.Parse(File.ReadAllText(assemblies))!.AsArray();
        if (!list.Any(a => a!.GetValue<string>() == "ClaudeUO.dll"))
        {
            list.Add("ClaudeUO.dll");
            File.WriteAllText(assemblies, list.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }

        Directory.CreateDirectory(Path.Join(folder, "Data", "claudeuo"));
        File.Copy(Path.Join(root, "server", "Distribution", "Data", "claudeuo", "live-guard.json"),
            Path.Join(folder, "Data", "claudeuo", "live-guard.json"), true);

        // Players come in through the login server only, which relays them from 127.0.0.1.
        var configFile = Path.Join(config, "modernuo.json");
        var json = JsonNode.Parse(File.ReadAllText(configFile))!.AsObject();
        var listeners = json["listeners"]?.ToJsonString() ?? "[]";
        json["listeners"] = new JsonArray($"127.0.0.1:{port}");
        File.WriteAllText(configFile, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        if (!File.Exists(Path.Join(config, "claudeuo-test-accounts.json")))
        {
            WritePlaceholderAccount(config);
        }

        Directory.CreateDirectory(link);
        File.WriteAllText(Path.Join(link, OriginalListeners), listeners);
        File.WriteAllText(Path.Join(link, Shard.LinkFile), folder);
        HostSettings.Load(new Shard(root, name));
    }

    private static bool Inside(string path, string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return path.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // Compiles ClaudeUO.dll into the folder's Assemblies against its own Server, Logger and UOContent DLLs: first with
    // UOSM's hook, then without it (a plain ModernUO). Fails with the compiler's words if neither fits.
    private static void BuildClaudeUO(string root, string folder)
    {
        var temp = Path.Join(root, "temp", "add-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var output = "";
            foreach (var hook in new[] { "true", "false" })
            {
                var info = new ProcessStartInfo(Path.Join(root, "dotnet", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"),
                [
                    "build", Path.Join(root, "server", "Projects", "ClaudeUO", "ClaudeUO.csproj"), "-c", "Release", "--nologo", "-v", "q",
                    $"-p:ModernUOFolder={folder}", $"-p:NoClientMessageHook={hook}", $"-p:OutDir={Path.Join(folder, "Assemblies")}{Path.DirectorySeparatorChar}",
                    $"-p:BaseIntermediateOutputPath={temp}{Path.DirectorySeparatorChar}", "-p:UseSharedCompilation=false"
                ]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                info.Environment["DOTNET_ROOT"] = Path.Join(root, "dotnet");
                info.Environment["NUGET_PACKAGES"] = Path.Join(root, "nuget");
                info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
                info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
                using var build = Process.Start(info)!;
                var stderr = build.StandardError.ReadToEndAsync();
                output = build.StandardOutput.ReadToEnd() + stderr.Result;
                build.WaitForExit();
                if (build.ExitCode == 0)
                {
                    return;
                }
            }

            var errors = output.Split('\n').Where(l => l.Contains(" error ")).Take(3);
            throw new HostException($"UO Shard Manager's code doesn't build against this ModernUO (too old, or changed):\n{string.Join("\n", errors)}");
        }
        finally
        {
            try
            {
                Directory.Delete(temp, true);
            }
            catch (IOException)
            {
                // A build helper may still hold a file; temp\ is only scratch.
            }
        }
    }

    /// <summary>The eras the wizard knows: short name and ModernUO's full name, oldest first.</summary>
    public static JsonArray Eras(string root)
    {
        var expansions = JsonNode.Parse(File.ReadAllText(Path.Join(root, "server", "Distribution", "Data", "expansions.json")))!.AsArray();
        var list = new JsonArray();
        for (var i = 0; i < _eras.Length; i++)
        {
            list.Add(new JsonObject { ["id"] = _eras[i], ["name"] = expansions[i]!["Name"]!.GetValue<string>() });
        }

        return list;
    }

    /// <summary>The first port from 2795 up that passes every check a new shard's port must pass.</summary>
    public static int SuggestPort(string root)
    {
        for (var port = 2795; port < 2900; port++)
        {
            try
            {
                CheckPort(root, Path.Join(root, "server", "Distribution"), port);
                return port;
            }
            catch (HostException)
            {
                // Taken or forbidden; try the next one.
            }
        }

        throw new HostException("no free port between 2795 and 2899");
    }

    /// <summary>Makes the shard folder. Its accounts come from the login server, made on first entry.</summary>
    public static void Make(string root, string name, int port, string era)
    {
        var eraIndex = Array.FindIndex(_eras, e => e.Equals(era, StringComparison.OrdinalIgnoreCase));
        if (eraIndex < 0)
        {
            throw new HostException($"unknown era {era}; use one of: {string.Join(", ", _eras)}");
        }

        var build = Path.Join(root, "server", "Distribution");
        var folder = Path.Join(root, "shards", name);
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('.'))
        {
            throw new HostException($"bad shard name: {name}");
        }

        if (Directory.Exists(folder))
        {
            throw new HostException($"shard {name} already exists");
        }

        CheckPort(root, build, port);

        foreach (var entry in Directory.GetFileSystemEntries(build))
        {
            var entryName = Path.GetFileName(entry);
            if (Array.IndexOf(NotBuild, entryName) >= 0)
            {
                continue;
            }

            if (Directory.Exists(entry))
            {
                SaveCheck.CopyFolder(entry, Path.Join(folder, entryName));
            }
            else
            {
                Directory.CreateDirectory(folder);
                File.Copy(entry, Path.Join(folder, entryName));
            }
        }

        var config = Path.Join(folder, "Configuration");
        Directory.CreateDirectory(config);
        var options = new JsonSerializerOptions { WriteIndented = true };

        // Everything ModernUO would ask on a first start is answered here, since hosted shards can't answer prompts.
        File.WriteAllText(Path.Join(config, "modernuo.json"), new JsonObject
        {
            ["assemblyDirectories"] = new JsonArray("./Assemblies"),
            ["dataDirectories"] = new JsonArray(Setup.Load(root).UoFolder),
            ["listeners"] = new JsonArray($"127.0.0.1:{port}"),
            ["settings"] = new JsonObject { ["serverListing.serverName"] = name }
        }.ToJsonString(options));

        // The era file is ModernUO's own table entry for that era, with all of its maps selected.
        var expansions = JsonNode.Parse(File.ReadAllText(Path.Join(build, "Data", "expansions.json")))!.AsArray();
        File.WriteAllText(Path.Join(config, "expansion.json"), expansions[eraIndex]!.ToJsonString(options));

        WritePlaceholderAccount(config);

        HostSettings.Load(new Shard(root, name));
    }

    // ModernUO asks for an owner account at a first start with none, which crashes a headless shard. This one
    // only stops that question: its password is thrown away, and the '-' in its name can't be made in the login
    // server, so nobody can ever log in with it.
    private static void WritePlaceholderAccount(string config) =>
        File.WriteAllText(Path.Join(config, "claudeuo-test-accounts.json"), new JsonArray(
            new JsonObject
            {
                ["username"] = "claudeuo-login",
                ["password"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
                ["accessLevel"] = "Player"
            }
        ).ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

    private static void CheckPort(string root, string build, int port)
    {
        if (port is < 1024 or > 64535)
        {
            throw new HostException("pick a port between 1024 and 64535 (the control channel uses port + 1000)");
        }

        // Same rules the server's live-server guard enforces, so a forbidden shard is never even created.
        var rules = JsonNode.Parse(File.ReadAllText(Path.Join(build, "Data", "claudeuo", "live-guard.json")))!;
        if (rules["forbiddenPorts"]!.AsArray().Any(p => p!.GetValue<int>() is var live && (live == port || live == port + 1000)))
        {
            throw new HostException($"port {port} (or its control port {port + 1000}) belongs to a live server");
        }

        var login = LoginServer.LoadSettings(root);
        if (port == login.Port || port == login.SignupPort)
        {
            throw new HostException($"port {port} is the login server's");
        }

        var shards = Path.Join(root, "shards");
        foreach (var other in Directory.Exists(shards) ? Directory.GetDirectories(shards) : [])
        {
            try
            {
                if (new Shard(root, Path.GetFileName(other)).GamePort() == port)
                {
                    throw new HostException($"port {port} is already used by shard {Path.GetFileName(other)}");
                }
            }
            catch (HostException e) when (!e.Message.StartsWith("port "))
            {
                // Not a complete shard folder; it can't be using the port.
            }
        }

        foreach (var p in new[] { port, port + 1000 })
        {
            try
            {
                var probe = new TcpListener(IPAddress.Loopback, p);
                probe.Start();
                probe.Stop();
            }
            catch (SocketException)
            {
                throw new HostException($"port {p} is in use by another program");
            }
        }
    }
}
