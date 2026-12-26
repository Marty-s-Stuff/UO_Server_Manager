using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeUO.Host;

/// <summary>
/// uosm setup: applies uosm.json, the one file an owner edits, to the settings the rest of UOSM already reads
/// (login\login.json, login\mail.json), and makes the owner account and panel password. Shards are made afterwards
/// in the panel (New shard); they read uoFolder and clientTag from here. Safe to run again after editing uosm.json.
/// Passwords are typed here, never kept in uosm.json.
/// </summary>
public static class Setup
{
    internal sealed record Config(
        string UoFolder = "", string PublicAddress = "", int LoginPort = 2593, int WebsitePort = 8080, string WebsiteUrl = "",
        bool ApproveSignups = false, string ApproverEmail = "", string EmailAddress = "", string EmailPassword = "",
        string EmailServer = "smtp.gmail.com", int EmailPort = 587, string ClientTag = "", string OwnerAccount = "admin",
        int PanelPort = 0); // 0: a uosm.json from before this setting, so the panel keeps the port it has

    private static readonly JsonSerializerOptions Read = new(JsonSerializerDefaults.Web)
        { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private static readonly JsonSerializerOptions Write = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>uosm.json's values. Without the file (a hand-made layout), game files come from &lt;root&gt;\clientdata.</summary>
    internal static Config Load(string root)
    {
        var file = Path.Join(root, "uosm.json");
        if (!File.Exists(file))
        {
            return new Config(UoFolder: Path.Join(root, "clientdata"));
        }

        try
        {
            // Folders pasted straight from Explorer have single backslashes, which JSON would read as escape codes
            // (\E...): double every lone one first, so both C:\UO and C:\\UO work.
            var text = Regex.Replace(File.ReadAllText(file), @"(?<!\\)\\(?![\\""])", @"\\");
            return JsonSerializer.Deserialize<Config>(text, Read)!;
        }
        catch (JsonException e)
        {
            // A missing comma or quote is the likeliest slip for someone editing by hand: say where.
            throw new HostException($"uosm.json has a typing mistake near line {e.LineNumber + 1}: {e.Message.Split('.')[0]}");
        }
    }

    public static int Run(string root)
    {
        if (!File.Exists(Path.Join(root, "uosm.json")))
        {
            throw new HostException($"{Path.Join(root, "uosm.json")} is missing");
        }

        var c = Load(root);

        // ModernUO needs EA's game files: map, art and tile data.
        if (!File.Exists(Path.Join(c.UoFolder, "tiledata.mul")))
        {
            throw new HostException($"uoFolder \"{c.UoFolder}\" isn't an Ultima Online folder (no tiledata.mul in it)");
        }

        if (c.PanelPort != 0)
        {
            if (c.PanelPort is < 1024 or > 65535 || c.PanelPort == c.LoginPort || c.PanelPort == c.WebsitePort)
            {
                throw new HostException("panelPort must be between 1024 and 65535, and not the same as loginPort or websitePort");
            }

            Panel.SetPort(root, c.PanelPort);
        }

        // Login server and website: everyone on the network may connect once a public address is set.
        var open = c.PublicAddress.Length > 0;
        var current = LoginServer.LoadSettings(root);
        LoginServer.SaveSettings(root, current with
        {
            Address = open ? "0.0.0.0" : "127.0.0.1", Port = c.LoginPort, SignupPort = c.WebsitePort,
            PublicAddress = c.PublicAddress, SignupUrl = c.WebsiteUrl,
            // approveSignups can turn approval on, never off: running setup again must not reopen what the panel closed.
            RequestAccounts = c.ApproveSignups || current.RequestAccounts,
            ApproverEmail = c.ApproverEmail
        });

        if (c.EmailAddress.Length > 0)
        {
            Invites.SaveMail(root, c.EmailAddress, c.EmailPassword, Invites.LoadMail(root).InviteDays);
            var mail = Path.Join(LoginServer.Folder(root), "mail.json");
            File.WriteAllText(mail, JsonSerializer.Serialize(Invites.LoadMail(root) with { Host = c.EmailServer, Port = c.EmailPort }, Write));
        }

        // My UO's pictures come from the owner's own game files (EA's art is never shipped), made once.
        var art = Path.Join(LoginServer.Folder(root), "myuo", "art");
        if (!File.Exists(Path.Join(art, "equip.json")))
        {
            Console.WriteLine("Making My UO's pictures from your game files...");
            var dotnet = Path.Join(root, "dotnet", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            using var export = Process.Start(dotnet, [Path.Join(root, "host", "artexport", "ClaudeUO.ArtExport.dll"), c.UoFolder, art]);
            export.WaitForExit();
            if (export.ExitCode != 0)
            {
                Console.WriteLine("My UO's pictures couldn't be made, so My UO will show names without paperdolls.");
            }
        }

        // The owner's account, once: the password is typed, never stored in uosm.json.
        if (!LoginServer.LoadAccounts(root).Any(a => a.AccessLevel == "Owner"))
        {
            Console.WriteLine($"Choose a password for your owner account \"{c.OwnerAccount}\" (6-30 characters, no spaces).");
            UntilRight(() => LoginServer.SetAccount(root, c.OwnerAccount, Ask("Password: "), "Owner", false, true));
        }

        if (!Panel.HasPassword(root))
        {
            Console.WriteLine("Now your sign-in for the control panel: a username and a password (at least 10 characters).");
            UntilRight(() => Panel.SetPassword(root));
        }

        var address = open ? c.PublicAddress : "127.0.0.1";
        Console.WriteLine($"""

            Setup done.
              Players connect their game to   {address}, port {c.LoginPort}
              Website (sign-up, My UO)        {(c.WebsiteUrl.Length > 0 ? c.WebsiteUrl : $"http://{address}:{c.WebsitePort}/")}
            Next: start.cmd, then make your first shard in the panel (New shard).
            """);
        return 0;
    }

    // A mistyped password or username is asked for again. Anything else (a bad ownerAccount, say) is in uosm.json, where
    // asking again can't help, and piped input has nobody to ask.
    private static void UntilRight(Action ask)
    {
        while (true)
        {
            try
            {
                ask();
                return;
            }
            catch (HostException e) when (!Console.IsInputRedirected && (e.Message.Contains("password") || e.Message.Contains("username")))
            {
                Console.WriteLine($"Not saved: {e.Message}. Try again.");
            }
        }
    }

    private static string Ask(string prompt)
    {
        Console.Write(prompt);
        return Console.ReadLine() ?? "";
    }
}
