using System;
using System.Collections.Generic;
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

    /// <summary>What the Authentic era pack (claudeuo.eraPack.period) does, by expansion Id; an era that isn't here has no pack.</summary>
    public static readonly Dictionary<int, string> PeriodPacks = new()
    {
        [2] = "plays like February 2001: its rules for fighting, spells, skills, pets and shops, with no bulk orders, colored leather, pet slots or New Haven",
        [3] = "plays like November 2001: smith orders but no tailor orders, colored leather, pet slots, plants or virtues; power hour is on",
        [4] = "plays like December 2002: 49 skills, 80 starting stat points, the first four virtues, and no aquariums or New Haven",
        [5] = "plays like spring 2003: starts in Umbra or the old towns, guards that attack murderers, 750 gold insurance, old player vendors, and no paragons or rental contracts",
        [6] = "plays like June 2005: samurai and ninja start in their own halls, murderers are free only in Felucca's towns, and there are no buff icons or 2005 lands",
        [7] = "plays like the end of 2007: New Haven with its own shopkeepers, and murderers are free only in Felucca's towns",
        [8] = "plays like August 2010: no Sea Market, richer treasure chests, more stable room and the older Poison. Imbuing, the big bosses and many Ter Mur creatures don't exist here yet",
        [9] = "plays like February 2015 in its rules: 720 skill points for everyone, the 2013 mana costs and the weaker cure potions. New ships, cannons, arenas and the rebuilt dungeons don't exist here yet",
        [10] = "plays like October 2017 in its rules: High Seas' rules, easier special moves and more stable room. The Valley of Eodon is empty, and masteries and pet training don't exist here yet",
        [11] = "plays like December 2018 in its rules, close to Time of Legends. Free account limits, the Town Cryer newspaper and the Khaldun story aren't here"
    };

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
            // An added shard's shards\<name> holds only its link: the owner's own folder stays put, given back as it was.
            if (shard.Added)
            {
                AddShard.Release(shard, Path.Join(root, "shards", name));
            }

            Directory.Move(Path.Join(root, "shards", name), to);
        }
        catch (IOException e)
        {
            throw new HostException($"could not move {name} (is a file in it open?): {e.Message}");
        }

        return shard.Added ? shard.Folder : to;
    }

    public static int Create(string root, string name, int port, string era)
    {
        Make(root, name, port, era);
        Console.WriteLine($"Shard {name} created: port {port}, era {era}. Players reach it through the login server.");
        Console.WriteLine($"Start it with: uosm start {name}");
        return 0;
    }

    /// <summary>The eras the wizard knows: short name and ModernUO's full name, oldest first.</summary>
    public static JsonArray Eras(string root)
    {
        var expansions = JsonNode.Parse(File.ReadAllText(Path.Join(root, "server", "Distribution", "Data", "expansions.json")))!.AsArray();
        var list = new JsonArray();
        for (var i = 0; i < _eras.Length; i++)
        {
            list.Add(new JsonObject { ["id"] = _eras[i], ["name"] = expansions[i]!["Name"]!.GetValue<string>(), ["pack"] = PeriodPacks.GetValueOrDefault(i) });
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

    /// <summary>
    /// The settings that go with the Authentic packs: no buff icons before Mondain's Legacy, no veteran rewards
    /// before Third Dawn (they came in July 2001), and for the T2A era no Trammel (T2A had one Britannia). Applied when the pack is switched on; switching it off
    /// leaves them, as they may have been set by hand.
    /// </summary>
    public static void ApplyAuthenticPreset(string config)
    {
        var options = new JsonSerializerOptions { WriteIndented = true };
        var configFile = Path.Join(config, "modernuo.json");
        var json = JsonNode.Parse(File.ReadAllText(configFile))!.AsObject();
        var settings = json["settings"] as JsonObject ?? new JsonObject();
        var eraFile = Path.Join(config, "expansion.json");
        var era = JsonNode.Parse(File.ReadAllText(eraFile))!.AsObject();
        if (era["Id"]?.GetValue<int>() < 7)
        {
            settings["buffIcons.enable"] = "False"; // they came in May 2006
        }

        if (era["Id"]?.GetValue<int>() < 3)
        {
            settings["vetRewards.enable"] = "False";
        }

        json["settings"] = settings;
        File.WriteAllText(configFile, json.ToJsonString(options));

        if (era["Id"]?.GetValue<int>() == 1 && era["MapSelectionFlags"] is JsonObject maps)
        {
            maps["Trammel"] = false;
            File.WriteAllText(eraFile, era.ToJsonString(options));
        }
    }

    /// <summary>Makes the shard folder. Its accounts come from the login server, made on first entry.</summary>
    /// <param name="authentic">The Authentic T2A era pack (claudeuo.eraPack.authentic), and on top of it the QOL pack.</param>
    /// <param name="period">The Authentic era pack (claudeuo.eraPack.period), for the eras in PeriodPacks.</param>
    public static void Make(string root, string name, int port, string era, bool authentic = false, bool qol = false, bool period = false)
    {
        var eraIndex = Array.FindIndex(_eras, e => e.Equals(era, StringComparison.OrdinalIgnoreCase));
        period &= PeriodPacks.ContainsKey(eraIndex);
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
            ["settings"] = new JsonObject
            {
                ["serverListing.serverName"] = name,
                // Players and their pings only reach the login server; a second shard would also clash over the ping port
                ["pingServer.enabled"] = "False",
                // Keeps an idle shard asleep on a busy PC. ModernUO otherwise spins a whole core once it wakes late, and
                // several shards on one PC set each other off
                ["server.lateWakeThreshold"] = "1000000",
                // Looks up this machine's public address online, for a server list only the login server sends
                ["serverListing.autoDetect"] = "False",
                ["claudeuo.eraPack.authentic"] = authentic ? "true" : "false",
                ["claudeuo.eraPack.qol"] = authentic && qol ? "true" : "false",
                ["claudeuo.eraPack.period"] = period && !authentic ? "true" : "false"
            }
        }.ToJsonString(options));

        // The era file is ModernUO's own table entry for that era, with all of its maps selected. It gives The Second
        // Age a Trammel, which T2A didn't have.
        var expansions = JsonNode.Parse(File.ReadAllText(Path.Join(build, "Data", "expansions.json")))!.AsArray();
        var expansion = expansions[eraIndex]!;
        if (expansion["Id"]?.GetValue<int>() == 1)
        {
            expansion["MapSelectionFlags"]!["Trammel"] = false;
        }

        File.WriteAllText(Path.Join(config, "expansion.json"), expansion.ToJsonString(options));
        if (authentic || period)
        {
            ApplyAuthenticPreset(config);
        }

        WritePlaceholderAccount(config);

        HostSettings.Load(new Shard(root, name));
    }

    // ModernUO asks for an owner account at a first start with none, which crashes a headless shard. This one
    // only stops that question: its password is thrown away, and the '-' in its name can't be made in the login
    // server, so nobody can ever log in with it.
    internal static void WritePlaceholderAccount(string config) =>
        File.WriteAllText(Path.Join(config, "claudeuo-test-accounts.json"), new JsonArray(
            new JsonObject
            {
                ["username"] = "claudeuo-login",
                ["password"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
                ["accessLevel"] = "Player"
            }
        ).ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

    internal static void CheckPort(string root, string build, int port)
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
