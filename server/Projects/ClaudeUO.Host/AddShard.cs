using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeUO.Host;

/// <summary>
/// Adds a shard the owner built themselves from ModernUO, run in place in its folder (their Distribution folder, with
/// ModernUO.exe in it). UOSM's ClaudeUO.dll is compiled against that build's own DLLs, so it fits it exactly; a build
/// without UOSM's Mobile.NoClientMessage hook gets it without console-command replies. The shard is set to listen on
/// 127.0.0.1:port behind the login server. Its build is never updated or replaced by uosm.
/// </summary>
public static class AddShard
{
    // Kept beside an added shard's link: its listeners before Add, put back by Release.
    private const string OriginalListeners = "original-listeners.json";

    // The SDK Get .NET installs: the same release the host and shards are built with, so its runtime is the one
    // already in dotnet\ and running shards don't move to a newer one.
    private const string SdkVersion = "11.0.101";

    public static int AddExisting(string root, string name, string folder, int port)
    {
        Add(root, name, folder, port, Console.WriteLine);
        Console.WriteLine($"Shard {name} imported: it runs in {folder} on port {port}, behind the login server.");
        Console.WriteLine($"Start it with: uosm start {name}");
        return 0;
    }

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

        Check(folder);
        var config = Path.Join(folder, "Configuration");
        if (Inside(folder, Path.Join(root, "shards")) || Inside(folder, Path.Join(root, "server")))
        {
            throw new HostException("pick a ModernUO folder outside UO Shard Manager's own folders");
        }

        if (!HasSdk(root))
        {
            throw new HostException("this needs the .NET SDK first (the Import world wizard's Get .NET step)");
        }

        Wizard.CheckPort(root, Path.Join(root, "server", "Distribution"), port);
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
            Wizard.WritePlaceholderAccount(config);
        }

        Directory.CreateDirectory(link);
        File.WriteAllText(Path.Join(link, OriginalListeners), listeners);
        File.WriteAllText(Path.Join(link, Shard.LinkFile), folder);
        HostSettings.Load(new Shard(root, name));
    }

    /// <summary>The import wizard's first step: is this a built ModernUO that has been started once? Returns its era's name.</summary>
    public static string Check(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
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
            throw new HostException("start this ModernUO once on its own first, so it has its settings and era, then stop it and import it");
        }

        return JsonNode.Parse(File.ReadAllText(Path.Join(config, "expansion.json")))?["Name"]?.GetValue<string>() ?? "?";
    }

    /// <summary>Undoes what Add changed in the owner's folder (its listeners, ClaudeUO.dll in its list), so it runs on its own again.</summary>
    public static void Release(Shard shard, string link)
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

    /// <summary>True when dotnet\ can build (has an SDK), not only run.</summary>
    public static bool HasSdk(string root)
    {
        var sdk = Path.Join(root, "dotnet", "sdk");
        return Directory.Exists(sdk) && Directory.GetDirectories(sdk).Length > 0;
    }

    /// <summary>
    /// Installs the .NET SDK into dotnet\ with Microsoft's own install script, only when someone adds their own build:
    /// a server that only runs shards never needs it.
    /// </summary>
    public static void GetDotnet(string root)
    {
        if (HasSdk(root))
        {
            return;
        }

        var windows = OperatingSystem.IsWindows();
        var temp = Path.Join(root, "temp");
        Directory.CreateDirectory(temp);
        var script = Path.Join(temp, windows ? "dotnet-install.ps1" : "dotnet-install.sh");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) })
        {
            try
            {
                File.WriteAllBytes(script, http.GetByteArrayAsync($"https://dot.net/v1/{Path.GetFileName(script)}").Result);
            }
            catch (AggregateException e)
            {
                throw new HostException($"couldn't reach Microsoft's download site: {e.InnerException?.Message}");
            }
        }

        var dotnet = Path.Join(root, "dotnet");
        var info = windows
            ? new ProcessStartInfo("powershell", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-Version", SdkVersion, "-InstallDir", dotnet, "-NoPath"])
            : new ProcessStartInfo("bash", [script, "--version", SdkVersion, "--install-dir", dotnet, "--no-path"]);
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.UseShellExecute = false;
        try
        {
            using var install = Process.Start(info)!;
            var stderr = install.StandardError.ReadToEndAsync();
            var output = install.StandardOutput.ReadToEnd() + stderr.Result;
            install.WaitForExit();
            if (install.ExitCode != 0 || !HasSdk(root))
            {
                throw new HostException($"the .NET SDK didn't install:\n{string.Join("\n", output.Split('\n').TakeLast(5))}");
            }
        }
        finally
        {
            File.Delete(script);
        }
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
}
