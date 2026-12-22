using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MimeKit;

namespace ClaudeUO.Host;

/// <summary>
/// Tells the owner when something needs them (a crash, a failed backup or save check, the login server down, the
/// disk filling up): a Discord webhook, an email from the login server's mailbox, or both. Settings in
/// login\alerts.json, set on the panel's Host settings page.
/// </summary>
public static class Alerts
{
    public sealed record Settings(string DiscordWebhook = "", string Email = "", int LowDiskGB = 5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private static string SettingsFile(string root) => Path.Join(LoginServer.Folder(root), "alerts.json");

    public static Settings Load(string root) =>
        File.Exists(SettingsFile(root)) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsFile(root)), Json)! : new Settings();

    public static void Save(string root, Settings settings)
    {
        // Only Discord's own webhook address, so a mistyped or pasted link can't send alerts somewhere else.
        if (settings.DiscordWebhook.Length > 0 &&
            !settings.DiscordWebhook.StartsWith("https://discord.com/api/webhooks/", StringComparison.Ordinal) &&
            !settings.DiscordWebhook.StartsWith("https://discordapp.com/api/webhooks/", StringComparison.Ordinal))
        {
            throw new HostException("a Discord webhook starts with https://discord.com/api/webhooks/");
        }

        if (settings.Email.Length > 0 && !MailboxAddress.TryParse(settings.Email, out _))
        {
            throw new HostException($"not an email address: {settings.Email}");
        }

        if (settings.LowDiskGB is < 0 or > 10000)
        {
            throw new HostException("warn below 0-10000 GB free (0 = never)");
        }

        Directory.CreateDirectory(LoginServer.Folder(root));
        File.WriteAllText(SettingsFile(root), JsonSerializer.Serialize(settings, Json));
    }

    /// <summary>
    /// Sends in the background, so a slow mailbox or Discord never holds up a restart; a failure is only printed.
    /// A process about to exit waits on the returned task, or the alert would go with it.
    /// </summary>
    public static Task Send(string root, string text) => Task.Run(() =>
    {
        try
        {
            if (Load(root) is { DiscordWebhook.Length: > 0 } or { Email.Length: > 0 })
            {
                Deliver(root, text);
            }
        }
        catch (Exception e)
        {
            // Anything (a mail server's TLS refusal, a damaged alerts.json): a host about to exit waits on this task
            // and must not die of it before recording why it stopped.
            Console.WriteLine($"alert not sent: {e.Message}");
        }
    });

    /// <summary>Sends now, to every place that is set; the Test button's, so it says why when it fails.</summary>
    public static void Deliver(string root, string text)
    {
        var settings = Load(root);
        if (settings.DiscordWebhook.Length == 0 && settings.Email.Length == 0)
        {
            throw new HostException("set a Discord webhook or an email address first");
        }

        var message = $"UO Shard Manager on {Environment.MachineName}: {text}";
        var failed = new List<string>();
        if (settings.DiscordWebhook.Length > 0)
        {
            try
            {
                // Discord refuses messages over 2,000 characters; the long ones (a failed check's log lines) matter most.
                using var reply = Http.PostAsJsonAsync(settings.DiscordWebhook, new { content = message.Length > 1900 ? message[..1900] + "…" : message }).GetAwaiter().GetResult();
                if (!reply.IsSuccessStatusCode)
                {
                    failed.Add($"Discord refused the alert ({(int)reply.StatusCode}): check the webhook link");
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                failed.Add($"Discord: {e.Message}");
            }
        }

        // Each place is tried even when the other failed, so one bad channel never silences both.
        if (settings.Email.Length > 0)
        {
            try
            {
                Invites.Mail(Invites.LoadMail(root), settings.Email, "UO Shard Manager: " + (text.Length > 70 ? text[..70] + "…" : text), message);
            }
            catch (Exception e)
            {
                failed.Add($"email: {e.Message}");
            }
        }

        if (failed.Count > 0)
        {
            throw new HostException(string.Join("; ", failed));
        }
    }

    /// <summary>
    /// Run by the login server's watcher, which is always up while players can play: every 10 minutes, one alert
    /// when free space on the drive with UO Shard Manager falls below the limit, and another only after it recovers.
    /// The same for a computer that stopped collecting its backup copies.
    /// </summary>
    public static void WatchDisk(string root)
    {
        var low = false;
        HashSet<string> late = [];
        while (true)
        {
            try
            {
                var limit = Load(root).LowDiskGB;
                var freeGB = new DriveInfo(Path.GetFullPath(root)).AvailableFreeSpace / (1024L * 1024 * 1024);
                var isLow = limit > 0 && freeGB < limit;
                if (isLow && !low)
                {
                    Send(root, $"the disk is nearly full: {freeGB} GB free (the warning is set below {limit} GB). Backups and saves fail when it fills.");
                }

                low = isLow;
                var nowLate = PcCopies.Computers(root).Where(PcCopies.IsLate).Select(c => c.Name).ToHashSet();
                foreach (var name in nowLate.Except(late))
                {
                    Send(root, $"the computer {name} hasn't copied the backups for {PcCopies.LateDays} days. Turn it on, or see copies.log in its backup folder.");
                }

                late = nowLate;
            }
            catch (Exception e) when (e is IOException or ArgumentException or JsonException or UnauthorizedAccessException)
            {
                Console.WriteLine($"disk check failed: {e.Message}");
            }

            Thread.Sleep(TimeSpan.FromMinutes(10));
        }
    }
}
