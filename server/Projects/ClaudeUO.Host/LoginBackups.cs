using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace ClaudeUO.Host;

/// <summary>
/// Backups of the login server's own files: accounts (with their password hashes), its settings, the invite mailbox
/// and the invites. Shard backups hold only a shard's world, so without these a lost accounts.json means adding every
/// player again. Made at the login server's backup times while it runs (in login\backups), kept like shard backups.
/// </summary>
public static class LoginBackups
{
    // Logs, lock and pid files aren't worth keeping; mail.json holds the Gmail app password, so backups are as
    // private as login\ itself.
    private static readonly string[] Files = ["accounts.json", "login.json", "mail.json", "invites.json"];

    public static string Folder(string root) => Path.Join(LoginServer.Folder(root), "backups");

    /// <summary>Copies the files into backups\name. A file caught half-written is copied again.</summary>
    public static void Make(string root, string name)
    {
        var temp = Path.Join(Folder(root), name + ".partial");
        Directory.CreateDirectory(temp);
        foreach (var file in Files.Select(f => Path.Join(LoginServer.Folder(root), f)).Where(File.Exists))
        {
            var copy = Path.Join(temp, Path.GetFileName(file));
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    // The panel and the login server rewrite these whole, so a copy that doesn't parse was mid-write.
                    File.Copy(file, copy, true);
                    JsonDocument.Parse(File.ReadAllText(copy)).Dispose();
                    break;
                }
                catch (Exception e) when (e is IOException or JsonException && attempt < 5)
                {
                    Thread.Sleep(200);
                }
            }
        }

        Directory.Move(temp, Path.Join(Folder(root), name));
    }

    public static List<string> List(string root) =>
        Directory.Exists(Folder(root))
            ? Directory.GetDirectories(Folder(root)).Select(Path.GetFileName).Where(n => !n!.EndsWith(".partial")).OrderDescending().ToList()!
            : [];

    /// <summary>Puts a backup's files back. The login server must be stopped; the current files are kept first.</summary>
    public static void Restore(string root, string name)
    {
        var from = Path.Join(Folder(root), name);
        if (name.Contains("..") || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !Directory.Exists(from))
        {
            throw new HostException($"no login backup {name}");
        }

        if (LoginServer.IsRunning(root))
        {
            throw new HostException("stop the login server first: it writes these files while it runs");
        }

        Make(root, $"pre-restore_{DateTime.Now:yyyy-MM-dd_HHmmss}");
        foreach (var file in Directory.GetFiles(from))
        {
            File.Copy(file, Path.Join(LoginServer.Folder(root), Path.GetFileName(file)), true);
        }
    }

    /// <summary>
    /// While the login server runs: backs up at each backup time, catching up a missed one when it starts. Reads the
    /// settings each round, so times changed in the panel apply without a restart.
    /// </summary>
    public static void StartSchedule(string root, Action<string> log) =>
        new Thread(() =>
        {
            while (true)
            {
                try
                {
                    var settings = LoginServer.LoadSettings(root).Backups;
                    var slot = Backups.LatestDueSlot(settings, DateTime.Now);
                    if (settings.Enabled && slot != null && !Directory.Exists(Path.Join(Folder(root), Backups.ScheduledName(slot.Value))))
                    {
                        Make(root, Backups.ScheduledName(slot.Value));
                        log($"login backup {Backups.ScheduledName(slot.Value)} made");
                        Backups.Prune(Folder(root), settings.Keep, text => log($"login {text}"));
                        if (settings.CopyTo.Length > 0)
                        {
                            Backups.CopyOffsite(root, Path.Join(Folder(root), Backups.ScheduledName(slot.Value)), settings.CopyTo, "login-server", settings.Keep, text => log($"login {text}"));
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or HostException)
                {
                    log($"login backup failed: {e.Message}");
                    Alerts.Send(root, $"a login server backup (accounts and settings) failed: {e.Message}");
                }

                Thread.Sleep(TimeSpan.FromSeconds(30));
            }
        }) { IsBackground = true, Name = "Login backups" }.Start();
}
