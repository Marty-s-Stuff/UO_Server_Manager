using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using Xunit;

namespace ClaudeUO.Host.Tests;

/// <summary>
/// A throwaway ClaudeUO root per test (in the temp folder, deleted after), laid out like a UOSM root as far as the
/// code under test reads it: the live-guard rules and, when asked for, a shard folder. Never the real root.
/// </summary>
public sealed class TempRoot : IDisposable
{
    public string Path { get; } = System.IO.Path.Join(System.IO.Path.GetTempPath(), "claudeuo-tests-" + Guid.NewGuid().ToString("N"));

    public TempRoot()
    {
        var guard = System.IO.Path.Join(Updates.BuildFolder(Path), "Data", "claudeuo");
        Directory.CreateDirectory(guard);
        File.WriteAllText(System.IO.Path.Join(guard, "live-guard.json"), """{ "forbiddenPorts": [2593, 2594, 2595, 2693], "forbiddenFolders": [] }""");
    }

    /// <summary>The least that counts as a shard here: its exe and a game port.</summary>
    public void AddShard(string name, int port)
    {
        var folder = System.IO.Path.Join(Path, "shards", name);
        Directory.CreateDirectory(System.IO.Path.Join(folder, "Configuration"));
        // A shard is recognised by its server program, which has no .exe on Linux.
        File.WriteAllText(System.IO.Path.Join(folder, OperatingSystem.IsWindows() ? "ModernUO.exe" : "ModernUO"), "");
        File.WriteAllText(System.IO.Path.Join(folder, "Configuration", "modernuo.json"), $$"""{ "listeners": ["127.0.0.1:{{port}}"] }""");
    }

    public void Dispose() => Directory.Delete(Path, true);
}

public class AccountTests
{
    [Theory]
    [InlineData("", "secret1")]
    [InlineData("has space", "secret1")]
    [InlineData("toolongaccountnamexxxxxxxxxxxxx", "secret1")]
    [InlineData("alex", "short")]
    [InlineData("alex", "has space")]
    [InlineData("alex", "toolongpasswordxxxxxxxxxxxxxxxx")]
    public void Bad_names_and_passwords_are_refused(string name, string password)
    {
        using var root = new TempRoot();
        Assert.Throws<HostException>(() => LoginServer.SetAccount(root.Path, name, password, "Player", false, true));
    }

    [Fact]
    public void An_account_is_stored_hashed_and_can_be_changed_and_removed()
    {
        using var root = new TempRoot();
        LoginServer.SetAccount(root.Path, "Alex", "secret1", "Owner", false, true);

        var stored = Assert.Single(LoginServer.LoadAccounts(root.Path));
        Assert.Equal("Owner", stored.AccessLevel);
        Assert.DoesNotContain("secret1", stored.Password);

        // Names match whatever the case; a null keeps that part as it was.
        LoginServer.SetAccount(root.Path, "alex", null, "Player", true, false);
        stored = Assert.Single(LoginServer.LoadAccounts(root.Path));
        Assert.Equal(("Player", true), (stored.AccessLevel, stored.Banned));

        LoginServer.RemoveAccount(root.Path, "ALEX");
        Assert.Empty(LoginServer.LoadAccounts(root.Path));
    }

    [Fact]
    public void Adding_twice_changing_a_missing_account_and_unknown_levels_are_refused()
    {
        using var root = new TempRoot();
        LoginServer.SetAccount(root.Path, "Alex", "secret1", "Owner", false, true);

        Assert.Throws<HostException>(() => LoginServer.SetAccount(root.Path, "ALEX", "secret2", "Player", false, true));
        Assert.Throws<HostException>(() => LoginServer.SetAccount(root.Path, "nobody", null, "Player", null, false));
        Assert.Throws<HostException>(() => LoginServer.SetAccount(root.Path, "Alex", null, "King", null, false));
    }

    [Fact]
    public void A_first_login_makes_an_account_only_when_switched_on_and_within_the_address_limit()
    {
        using var root = new TempRoot();
        Assert.Null(LoginServer.AutoCreate(root.Path, "newbie", "secret1", "auto-test-1"));

        LoginServer.SaveSettings(root.Path, new LoginServer.Settings { AutoCreateAccounts = true, AutoCreatePerAddress = 1 });
        Assert.Null(LoginServer.AutoCreate(root.Path, "bad name", "secret1", "auto-test-1")); // breaks the name rule
        Assert.Equal("Player", LoginServer.AutoCreate(root.Path, "newbie", "secret1", "auto-test-1")?.AccessLevel);
        Assert.Null(LoginServer.AutoCreate(root.Path, "second", "secret1", "auto-test-1")); // that address's share is used
        Assert.NotNull(LoginServer.AutoCreate(root.Path, "third", "secret1", "auto-test-2"));
        Assert.Equal(2, LoginServer.LoadAccounts(root.Path).Count);
    }
}

public class LoginSettingsTests
{
    [Fact]
    public void Good_settings_are_saved()
    {
        using var root = new TempRoot();
        LoginServer.SaveSettings(root.Path, new LoginServer.Settings("0.0.0.0", 8443, 8444, "mypc"));

        var saved = LoginServer.LoadSettings(root.Path);
        Assert.Equal(("0.0.0.0", 8443, 8444, "mypc"), (saved.Address, saved.Port, saved.SignupPort, saved.FriendsAddress));
    }

    [Theory]
    [InlineData("not an ip", 8443, 8444)]
    [InlineData("127.0.0.1", 80, 8444)] // below 1024
    [InlineData("127.0.0.1", 8443, 8443)] // game and sign-up ports clash
    [InlineData("127.0.0.1", 2593, 8444)] // a live server's port
    [InlineData("127.0.0.1", 8443, 2693)] // a live server's port, as the sign-up port
    [InlineData("127.0.0.1", 2794, 8444)] // a shard's game port
    public void Bad_settings_are_refused(string address, int port, int signupPort)
    {
        using var root = new TempRoot();
        root.AddShard("hosttest", 2794);
        Assert.Throws<HostException>(() => LoginServer.SaveSettings(root.Path, new LoginServer.Settings(address, port, signupPort)));
    }
}

public class InviteTests
{
    private static string Write(TempRoot root, DateTime expiresUtc, string? usedBy = null)
    {
        Directory.CreateDirectory(LoginServer.Folder(root.Path));
        File.WriteAllText(Path.Join(LoginServer.Folder(root.Path), "invites.json"), JsonSerializer.Serialize(new[]
        {
            new Invites.Invite("ABCD2345", "friend@example.com", "GameMaster", DateTime.UtcNow, expiresUtc, usedBy)
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return "ABCD2345";
    }

    [Fact]
    public void A_code_makes_one_account_at_the_invites_level_and_only_once()
    {
        using var root = new TempRoot();
        var code = Write(root, DateTime.UtcNow.AddDays(1));

        // Typed in lower case with spaces around it, as people do.
        Assert.Null(Invites.SignUp(root.Path, " abcd2345 ", "Friend", "secret1", "friend@example.com"));
        Assert.Equal("GameMaster", Assert.Single(LoginServer.LoadAccounts(root.Path)).AccessLevel);
        Assert.Equal("Friend", Assert.Single(Invites.Load(root.Path)).UsedBy);

        Assert.NotNull(Invites.SignUp(root.Path, code, "Friend2", "secret1", "friend@example.com"));
        Assert.Single(LoginServer.LoadAccounts(root.Path));
    }

    [Fact]
    public void Expired_and_unknown_codes_are_refused()
    {
        using var root = new TempRoot();
        var code = Write(root, DateTime.UtcNow.AddMinutes(-1));

        Assert.NotNull(Invites.SignUp(root.Path, code, "Friend", "secret1", "friend@example.com"));
        Assert.NotNull(Invites.SignUp(root.Path, "ZZZZ9999", "Friend", "secret1", "friend@example.com"));
        Assert.Empty(LoginServer.LoadAccounts(root.Path));
    }

    [Fact]
    public void A_bad_name_keeps_the_code_for_another_try()
    {
        using var root = new TempRoot();
        var code = Write(root, DateTime.UtcNow.AddDays(1));

        Assert.NotNull(Invites.SignUp(root.Path, code, "bad name", "secret1", "friend@example.com"));
        Assert.Null(Assert.Single(Invites.Load(root.Path)).UsedBy);
        Assert.Null(Invites.SignUp(root.Path, code, "GoodName", "secret1", "friend@example.com"));
    }

    [Fact]
    public void Sign_up_keeps_the_email_and_refuses_a_bad_one()
    {
        using var root = new TempRoot();
        var code = Write(root, DateTime.UtcNow.AddDays(1));

        Assert.Equal("friend@example.com", Invites.InviteEmail(root.Path, code));
        Assert.NotNull(Invites.SignUp(root.Path, code, "Friend", "secret1", "not an email"));
        Assert.Null(Invites.SignUp(root.Path, code, "Friend", "secret1", " other@example.com "));
        Assert.Equal("other@example.com", Assert.Single(LoginServer.LoadAccounts(root.Path)).Email);
        Assert.Equal("", Invites.InviteEmail(root.Path, code)); // used codes no longer fill in the form
    }

    [Fact]
    public void Sign_up_without_a_code_makes_a_player()
    {
        using var root = new TempRoot();

        Assert.Null(Invites.SignUp(root.Path, " ", "Friend", "secret1", "friend@example.com"));
        var account = Assert.Single(LoginServer.LoadAccounts(root.Path));
        Assert.Equal("Player", account.AccessLevel);
        Assert.False(account.Banned);
    }

    [Fact]
    public void Invite_only_needs_a_code()
    {
        using var root = new TempRoot();
        LoginServer.SaveSettings(root.Path, new LoginServer.Settings { InviteOnly = true });

        Assert.NotNull(Invites.SignUp(root.Path, " ", "Friend", "secret1", "friend@example.com"));
        Assert.Empty(LoginServer.LoadAccounts(root.Path));
    }

    [Theory]
    [InlineData(true, false, false, false, "Use your invite", true)]
    [InlineData(false, true, false, false, "Ask for an account", false)]
    [InlineData(false, true, false, true, "Use your invite", true)]
    [InlineData(false, false, true, false, "Make your account", false)]
    [InlineData(false, false, false, false, "Make your account", false)]
    [InlineData(false, false, false, true, "Use your invite", true)]
    public void The_sign_up_page_follows_how_accounts_are_made(bool invite, bool ask, bool login, bool inviteLink, string title, bool codeBox)
    {
        using var root = new TempRoot();
        LoginServer.SaveSettings(root.Path, new LoginServer.Settings { InviteOnly = invite, RequestAccounts = ask, AutoCreateAccounts = login });

        var page = Signup.Form(root.Path, "{{title}}|{{code}}", inviteLink);
        Assert.StartsWith(title + "|", page);
        Assert.Equal(codeBox, page.Contains("name=\"code\""));
    }

    [Fact]
    public void A_request_that_cant_be_mailed_leaves_no_account()
    {
        using var root = new TempRoot();

        Assert.NotNull(Invites.RequestAccount(root.Path, "Friend", "secret1", "friend@example.com"));
        Assert.Empty(LoginServer.LoadAccounts(root.Path));
        Assert.Empty(Invites.LoadRequests(root.Path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Answering_a_request_unbans_or_removes_the_account_once(bool approve)
    {
        using var root = new TempRoot();
        LoginServer.SetAccount(root.Path, "Friend", "secret1", "Player", true, true, "friend@example.com");
        File.WriteAllText(Path.Join(LoginServer.Folder(root.Path), "requests.json"), JsonSerializer.Serialize(new[]
        {
            new Invites.Request("T0KEN", "Friend", "friend@example.com", DateTime.UtcNow)
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        // No mailbox is set up here, so the answer is made but the email to them fails.
        Assert.Contains("email to them failed", Invites.Answer(root.Path, "T0KEN", approve));
        var accounts = LoginServer.LoadAccounts(root.Path);
        if (approve)
        {
            Assert.False(Assert.Single(accounts).Banned);
        }
        else
        {
            Assert.Empty(accounts);
        }

        Assert.Empty(Invites.LoadRequests(root.Path));
        Assert.Contains("already answered", Invites.Answer(root.Path, "T0KEN", approve));
    }

    [Fact]
    public void A_reset_finds_accounts_by_name_or_email_and_old_ones_by_their_invite()
    {
        using var root = new TempRoot();
        Write(root, DateTime.UtcNow.AddDays(1), "OldFriend");
        LoginServer.SetAccount(root.Path, "OldFriend", "secret1", "Player", false, true);
        LoginServer.SetAccount(root.Path, "NoEmail", "secret1", "Player", false, true);

        // Nobody to mail: nothing happens. Someone found: it tries to send, and no mailbox is set up here.
        Assert.Null(Invites.RequestReset(root.Path, "NoEmail"));
        Assert.Null(Invites.RequestReset(root.Path, "nobody@example.com"));
        Assert.Throws<HostException>(() => Invites.RequestReset(root.Path, "oldfriend"));
        Assert.Throws<HostException>(() => Invites.RequestReset(root.Path, "FRIEND@example.com"));
        Assert.NotNull(Invites.ResetPassword(root.Path, "0123456789ABCDEF", "secret2"));
    }
}

public class BackupTimingTests
{
    private static HostSettings.BackupSettings Times(params string[] times) => new() { Times = [..times] };

    [Fact]
    public void The_latest_slot_at_or_before_now_is_due()
    {
        var now = new DateTime(2026, 12, 19, 13, 30, 0);
        Assert.Equal(new DateTime(2026, 12, 19, 12, 0, 0), Backups.LatestDueSlot(Times("04:00", "12:00", "20:00"), now));
        Assert.Equal(new DateTime(2026, 12, 19, 13, 30, 0), Backups.LatestDueSlot(Times("13:30"), now));
    }

    [Fact]
    public void Before_todays_first_time_yesterdays_last_slot_is_due()
    {
        Assert.Equal(new DateTime(2026, 12, 18, 20, 0, 0), Backups.LatestDueSlot(Times("04:00", "20:00"), new DateTime(2026, 12, 19, 3, 0, 0)));
    }

    [Fact]
    public void No_times_or_unreadable_times_mean_nothing_is_due()
    {
        Assert.Null(Backups.LatestDueSlot(Times(), DateTime.Now));
        Assert.Null(Backups.LatestDueSlot(Times("4am", "25:00"), DateTime.Now));
    }
}

public class LoginBackupTests
{
    [Fact]
    public void BackupAndRestoreBringAccountsBack()
    {
        using var root = new TempRoot();
        LoginServer.SetAccount(root.Path, "alice", "secret1", "Player", false, true);
        LoginBackups.Make(root.Path, "manual_1");

        LoginServer.RemoveAccount(root.Path, "alice");
        LoginBackups.Restore(root.Path, "manual_1");

        Assert.Contains(LoginServer.LoadAccounts(root.Path), a => a.Username == "alice");
        // The files the restore replaced are kept, so a wrong restore can be undone.
        Assert.Contains(LoginBackups.List(root.Path), n => n.StartsWith("pre-restore_"));
    }

    [Fact]
    public void RestoreRefusesNamesOutsideTheBackupsFolder()
    {
        using var root = new TempRoot();
        Assert.Throws<HostException>(() => LoginBackups.Restore(root.Path, ".."));
        Assert.Throws<HostException>(() => LoginBackups.Restore(root.Path, "missing"));
    }

    [Fact]
    public void SavingConnectSettingsKeepsBackupSettings()
    {
        using var root = new TempRoot();
        var settings = new LoginServer.Settings { Backups = new HostSettings.BackupSettings { Keep = 3 } };
        LoginServer.SaveSettings(root.Path, settings);
        LoginServer.SaveSettings(root.Path, LoginServer.LoadSettings(root.Path) with { Port = 8450 });
        Assert.Equal(3, LoginServer.LoadSettings(root.Path).Backups.Keep);
    }
}

public class SignupLinkTests
{
    [Theory]
    [InlineData("https://signup.example.com")]
    [InlineData("https://signup.example.com/")]
    [InlineData("")]
    public void Good_signup_links_are_saved(string url)
    {
        using var root = new TempRoot();
        LoginServer.SaveSettings(root.Path, new LoginServer.Settings { SignupUrl = url });
        Assert.Equal(url, LoginServer.LoadSettings(root.Path).SignupUrl);
    }

    [Theory]
    [InlineData("signup.example.com")]
    [InlineData("ftp://signup.example.com")]
    [InlineData("https://signup.example.com/?code=x")]
    public void Bad_signup_links_are_refused(string url)
    {
        using var root = new TempRoot();
        Assert.Throws<HostException>(() => LoginServer.SaveSettings(root.Path, new LoginServer.Settings { SignupUrl = url }));
    }

    [Fact]
    public void Cloudflare_header_is_believed_only_from_cloudflare()
    {
        // From a Cloudflare edge address (IPv4, IPv4 seen as IPv6, IPv6): the visitor is the header's address.
        Assert.Equal("203.0.113.7", Signup.Visitor(IPAddress.Parse("172.67.175.205"), "203.0.113.7"));
        Assert.Equal("203.0.113.7", Signup.Visitor(IPAddress.Parse("::ffff:104.21.91.168"), "203.0.113.7"));
        Assert.Equal("2001:db8::1", Signup.Visitor(IPAddress.Parse("2606:4700::1"), "2001:db8::1"));
        // Straight to the port: the header is ignored, so it can't be used to dodge the try limit.
        Assert.Equal("198.51.100.9", Signup.Visitor(IPAddress.Parse("198.51.100.9"), "203.0.113.7"));
        // From Cloudflare with no usable header: the Cloudflare address itself.
        Assert.Equal("172.67.175.205", Signup.Visitor(IPAddress.Parse("172.67.175.205"), "not-an-address"));
    }
}

public class DeleteShardTests
{
    [Fact]
    public void Delete_moves_the_folder_to_deleted()
    {
        using var root = new TempRoot();
        root.AddShard("gone", 2890);
        var to = Wizard.Delete(root.Path, "gone");
        Assert.False(Directory.Exists(Path.Join(root.Path, "shards", "gone")));
        Assert.True(Directory.Exists(to));
        Assert.StartsWith(Path.Join(root.Path, "deleted", "gone_"), to);
    }

    [Fact]
    public void Delete_refuses_a_missing_or_bad_name()
    {
        using var root = new TempRoot();
        Assert.Throws<HostException>(() => Wizard.Delete(root.Path, "nothere"));
        Assert.Throws<HostException>(() => Wizard.Delete(root.Path, ".."));
    }
}

public class AuthenticPresetTests
{
    [Theory]
    [InlineData(1, false)] // T2A: one Britannia, no Trammel
    [InlineData(2, true)] // another era keeps its Trammel
    public void PresetTurnsOffBuffsRewardsAndT2ATrammel(int eraId, bool trammelAfter)
    {
        using var root = new TempRoot();
        var config = Path.Join(root.Path, "Configuration");
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Join(config, "modernuo.json"), """{ "settings": { "serverListing.serverName": "x", "buffIcons.enable": "True" } }""");
        File.WriteAllText(Path.Join(config, "expansion.json"), $$"""{ "Id": {{eraId}}, "MapSelectionFlags": { "Felucca": true, "Trammel": true } }""");

        Wizard.ApplyAuthenticPreset(config);

        var settings = JsonDocument.Parse(File.ReadAllText(Path.Join(config, "modernuo.json"))).RootElement.GetProperty("settings");
        Assert.Equal("False", settings.GetProperty("buffIcons.enable").GetString());
        Assert.Equal("False", settings.GetProperty("vetRewards.enable").GetString());
        Assert.Equal("x", settings.GetProperty("serverListing.serverName").GetString());
        var maps = JsonDocument.Parse(File.ReadAllText(Path.Join(config, "expansion.json"))).RootElement.GetProperty("MapSelectionFlags");
        Assert.Equal(trammelAfter, maps.GetProperty("Trammel").GetBoolean());
        Assert.True(maps.GetProperty("Felucca").GetBoolean());
    }

    [Theory]
    [InlineData(2, false, true, "true")]
    [InlineData(2, true, true, "false")] // not together with the T2A pack
    [InlineData(1, false, true, null)] // the T2A era has its own pack
    [InlineData(4, false, true, "true")]
    public void EraPackIsSavedForErasThatHaveOne(int eraId, bool authentic, bool period, string? saved)
    {
        using var root = new TempRoot();
        root.AddShard("s", 2795);
        var shard = new Shard(root.Path, "s");
        File.WriteAllText(Path.Join(shard.Folder, "Configuration", "expansion.json"), $$"""{ "Id": {{eraId}} }""");
        var body = System.Text.Json.Nodes.JsonNode.Parse(new HostSettings().ToJson())!.AsObject();
        body["saveMinutes"] = 5;
        body["eraAuthentic"] = authentic;
        body["eraQol"] = false;
        body["eraPeriod"] = period;

        Panel.WriteSettings(root.Path, shard, body);

        Assert.Equal(saved, shard.ServerSetting("claudeuo.eraPack.period"));
        // Veteran rewards came with Third Dawn, so only the eras before it switch them off
        Assert.Equal(saved == "true" && eraId == 2 ? "False" : null, authentic ? null : shard.ServerSetting("vetRewards.enable"));
    }
}

public class AlertsTests
{
    [Fact]
    public void Settings_keep_only_discord_webhooks_and_real_addresses()
    {
        using var root = new TempRoot();
        Assert.Equal(5, Alerts.Load(root.Path).LowDiskGB);

        Alerts.Save(root.Path, new Alerts.Settings("https://discord.com/api/webhooks/1/abc", "owner@example.com", 8));
        Assert.Equal(new Alerts.Settings("https://discord.com/api/webhooks/1/abc", "owner@example.com", 8), Alerts.Load(root.Path));

        Assert.Throws<HostException>(() => Alerts.Save(root.Path, new Alerts.Settings("https://example.com/hook")));
        Assert.Throws<HostException>(() => Alerts.Save(root.Path, new Alerts.Settings("", "not an address")));
        Assert.Throws<HostException>(() => Alerts.Save(root.Path, new Alerts.Settings("", "", -1)));
        Assert.Equal("owner@example.com", Alerts.Load(root.Path).Email);
    }

    [Fact]
    public async System.Threading.Tasks.Task Nothing_set_means_nothing_is_sent()
    {
        using var root = new TempRoot();
        await Alerts.Send(root.Path, "test").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Throws<HostException>(() => Alerts.Deliver(root.Path, "test"));
    }
}

public class OffsiteBackupTests
{
    [Fact]
    public void Copy_folder_must_be_outside_the_root_and_live_servers()
    {
        using var root = new TempRoot();
        Backups.CheckCopyTo(root.Path, "");
        Assert.Throws<HostException>(() => Backups.CheckCopyTo(root.Path, "relative\\folder"));
        Assert.Throws<HostException>(() => Backups.CheckCopyTo(root.Path, Path.Join(root.Path, "shards")));
        File.WriteAllText(Path.Join(Updates.BuildFolder(root.Path), "Data", "claudeuo", "live-guard.json"), """{ "forbiddenFolders": ["Z:\\UOServer"] }""");
        Assert.Throws<HostException>(() => Backups.CheckCopyTo(root.Path, "Z:\\UOServer\\Backups"));
        Backups.CheckCopyTo(root.Path, Path.Join(Path.GetTempPath(), "elsewhere"));
    }

    [Fact]
    public void Copies_land_whole_and_are_kept_to_the_count()
    {
        using var root = new TempRoot();
        var copyTo = Path.Join(Path.GetTempPath(), "claudeuo-offsite-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var name in new[] { "2026-12-19_0400", "2026-12-20_0400", "2026-12-21_0400" })
            {
                var backup = Path.Join(root.Path, "b", name);
                Directory.CreateDirectory(Path.Join(backup, "Items"));
                File.WriteAllText(Path.Join(backup, "Items", "Items.bin"), name);
                Backups.CopyOffsite(root.Path, backup, copyTo, "test", 2, _ => { });
            }

            Assert.Equal(["2026-12-20_0400", "2026-12-21_0400"], Directory.GetDirectories(Path.Join(copyTo, "test")).Select(Path.GetFileName).Order());
            Assert.Equal("2026-12-21_0400", File.ReadAllText(Path.Join(copyTo, "test", "2026-12-21_0400", "Items", "Items.bin")));
        }
        finally
        {
            Directory.Delete(copyTo, true);
        }
    }
}

public class StaffLogTests
{
    [Fact]
    public void Merges_panel_actions_with_game_command_logs()
    {
        using var root = new TempRoot();
        root.AddShard("alpha", 2801);
        var logs = Path.Join(root.Path, "shards", "alpha", "Logs", "Commands");
        Directory.CreateDirectory(Path.Join(logs, "Owner"));
        var now = DateTime.UtcNow;
        // As ModernUO writes them: Core.Now (UTC) in this machine's culture, then the connection, then who.
        File.WriteAllLines(Path.Join(logs, "today.log"), [
            "##############################",
            $"Log started on {now}",
            $"{now.AddMinutes(-2)}: ::1: GameMaster 0x00000123 \"Seer Bob\" ('bob') used command 'tele '",
            $"{now.AddMinutes(-1)}: : Owner 0xFFFFFFFF \"Console\" (no account) used command 'save '"
        ]);
        File.WriteAllText(Path.Join(logs, "Owner", "Console.log"), $"{now}: : Owner 0xFFFFFFFF \"Console\" (no account) used command 'dupe '");
        StaffLog.Record(root.Path, "panel", "alpha", "kicked carol");

        var entries = StaffLog.Read(root.Path, "alpha", 1);
        Assert.Equal(["kicked carol", "used command 'save '", "used command 'tele '"], entries.Select(e => e.What));
        Assert.Equal(["panel", "Console", "Seer Bob (bob)"], entries.Select(e => e.Who));
        Assert.Empty(StaffLog.Read(root.Path, "other", 1));
    }
}

public class PanelUsersTests
{
    [Fact]
    public void Old_single_password_becomes_the_owner_and_wrong_tries_lock_the_name()
    {
        using var root = new TempRoot();
        var salt = new byte[16];
        PanelUsers.Migrate(root.Path, Convert.ToBase64String(Panel.Hash("old password", salt, 1000)), Convert.ToBase64String(salt), 1000);
        Assert.True(PanelUsers.SignIn(root.Path, "OWNER", "old password", out _)!.Owner);

        for (var i = 0; i < 5; i++)
        {
            Assert.Null(PanelUsers.SignIn(root.Path, "owner", "guess", out var why));
            Assert.Equal("wrong", why);
        }

        Assert.Null(PanelUsers.SignIn(root.Path, "owner", "old password", out var locked));
        Assert.Equal("locked", locked);
    }

    [Fact]
    public void Invited_staff_join_once_and_only_managers_change_them()
    {
        using var root = new TempRoot();
        PanelUsers.SetOwner(root.Path, "admin", "owner password");
        var owner = PanelUsers.Find(root.Path, "admin")!;
        Assert.Throws<HostException>(() => PanelUsers.SetOwner(root.Path, "x", "short"));

        var token = PanelUsers.StartInvite(root.Path, owner, "helper@example.com", ["players", "nonsense"]);
        Assert.Equal("helper@example.com", PanelUsers.FindInvite(root.Path, token)!.Email);
        Assert.DoesNotContain(token, File.ReadAllText(Path.Join(root.Path, "panel-users.json")));
        var helper = PanelUsers.Join(root.Path, token, "helper", "helper password");
        Assert.Equal(["players"], helper.Permissions);
        Assert.Throws<HostException>(() => PanelUsers.Join(root.Path, token, "again", "helper password"));

        Assert.True(PanelUsers.Can(helper, "players"));
        Assert.False(PanelUsers.Can(helper, "settings"));
        Assert.Throws<HostException>(() => PanelUsers.Remove(root.Path, helper, "admin"));
        Assert.Throws<HostException>(() => PanelUsers.SetPassword(root.Path, helper, "helper", "wrong", "new helper password"));
        PanelUsers.SetPassword(root.Path, helper, "helper", "helper password", "new helper password");

        PanelUsers.SetPermissions(root.Path, owner, "helper", ["staff"]);
        var manager = PanelUsers.Find(root.Path, "helper")!;
        Assert.Throws<HostException>(() => PanelUsers.SetPassword(root.Path, manager, "admin", null, "taken over!!"));
        PanelUsers.Remove(root.Path, owner, "helper");
        Assert.Null(PanelUsers.Find(root.Path, "helper"));
    }

    [Theory]
    [InlineData("GET", "/api/login", null)]
    [InlineData("POST", "/api/shards/a/kick", "players")]
    [InlineData("POST", "/api/shards/a/command", "console")]
    [InlineData("POST", "/api/shards/a/backups/b/restore-player", "backups")]
    [InlineData("POST", "/api/shards/a/start", "shards")]
    [InlineData("POST", "/api/shards/a/delete", "settings")]
    [InlineData("POST", "/api/login/change", "players")]
    [InlineData("POST", "/api/login/alerts", "settings")]
    [InlineData("POST", "/api/staff/password", null)]
    [InlineData("POST", "/api/staff/invite", "staff")]
    [InlineData("POST", "/api/something-new", "settings")]
    public void Each_change_needs_its_permission(string method, string path, string? needed) =>
        Assert.Equal(needed, PanelUsers.Needed(method, path));
}

public class HealthTests
{
    [Fact]
    public void Reads_disk_memory_and_then_cpu()
    {
        using var root = new TempRoot();
        Health.Machine(root.Path);
        System.Threading.Thread.Sleep(300);
        var h = Health.Machine(root.Path);
        Assert.True(h["diskTotalGB"]!.GetValue<long>() > 0);
        Assert.InRange(h["memoryFreeMB"]!.GetValue<long>(), 1, h["memoryTotalMB"]!.GetValue<long>());
        Assert.InRange(h["cpuPercent"]!.GetValue<double>(), 0, 100);

        using var me = System.Diagnostics.Process.GetCurrentProcess();
        Health.ProcessCpu(me);
        System.Threading.Thread.Sleep(300);
        Assert.NotNull(Health.ProcessCpu(me));
    }
}

public class ReviewFixTests
{
    [Fact]
    public void Control_commands_cannot_carry_a_second_line() =>
        Assert.Equal("error line breaks aren't allowed here", ControlClient.Send(1, "token", "kick x\n[anything"));

    [Fact]
    public void Staff_hand_out_only_what_they_have()
    {
        using var root = new TempRoot();
        PanelUsers.SetOwner(root.Path, "admin", "owner password");
        var owner = PanelUsers.Find(root.Path, "admin")!;
        PanelUsers.Join(root.Path, PanelUsers.StartInvite(root.Path, owner, "a@example.com", ["staff", "players"]), "manager", "manager password");
        PanelUsers.Join(root.Path, PanelUsers.StartInvite(root.Path, owner, "b@example.com", ["settings"]), "helper", "helper password");
        var manager = PanelUsers.Find(root.Path, "manager")!;
        var helper = PanelUsers.Find(root.Path, "helper")!;

        Assert.Throws<HostException>(() => PanelUsers.SetPermissions(root.Path, helper, "helper", ["staff", "settings"]));
        Assert.Throws<HostException>(() => PanelUsers.StartInvite(root.Path, manager, "c@example.com", ["console"]));
        Assert.Throws<HostException>(() => PanelUsers.SetPassword(root.Path, manager, "helper", null, "taken over!!"));
        PanelUsers.StartInvite(root.Path, manager, "c@example.com", ["players"]);
        Assert.Equal(["admin"], PanelUsers.SetOwner(root.Path, "second", "second password"));
    }
}
