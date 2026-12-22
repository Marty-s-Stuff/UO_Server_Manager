using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace ClaudeUO.Host.Tests;

public class PcCopiesTests
{
    private static PanelUsers.User Owner(TempRoot root, string name = "boss")
    {
        PanelUsers.SetOwner(root.Path, name, "owner password");
        return PanelUsers.Find(root.Path, name)!;
    }

    private static string KeyIn(string script) => script.Split("'X-UOSM-Key' = '")[1].Split('\'')[0];

    [Fact]
    public void A_key_works_until_it_is_removed_replaced_or_its_owner_is_gone()
    {
        using var root = new TempRoot();
        var boss = Owner(root);
        var first = KeyIn(PcCopies.Add(root.Path, boss, "Home PC", "https://panel.example.com/backups.html", 30));
        Assert.Equal("Home PC", PcCopies.Find(root.Path, first)!.Name);
        Assert.Null(PcCopies.Find(root.Path, ""));
        Assert.Null(PcCopies.Find(root.Path, first[1..] + "0"));
        Assert.DoesNotContain(first, File.ReadAllText(Path.Join(root.Path, "backup-keys.json")));

        var second = KeyIn(PcCopies.Add(root.Path, boss, "home pc", "https://panel.example.com", 30));
        Assert.Null(PcCopies.Find(root.Path, first));
        PcCopies.Remove(root.Path, "home pc");
        Assert.Null(PcCopies.Find(root.Path, second));

        var other = KeyIn(PcCopies.Add(root.Path, Owner(root, "partner"), "Laptop", "https://panel.example.com", 30));
        PanelUsers.Remove(root.Path, boss, "partner");
        Assert.Null(PcCopies.Find(root.Path, other));
    }

    [Theory]
    [InlineData("Home PC", "http://panel.example.com", 30)] // the key and accounts would travel in the clear
    [InlineData("Home PC", "file:///c:/x", 30)]
    [InlineData("'; Remove-Item x", "https://panel.example.com", 30)]
    [InlineData("Home PC", "https://panel.example.com", 0)]
    public void Refuses_unsafe_scripts(string name, string url, int keep)
    {
        using var root = new TempRoot();
        Assert.Throws<HostException>(() => PcCopies.Add(root.Path, Owner(root), name, url, keep));
    }

    [Fact]
    public void Late_after_three_days_without_a_copy()
    {
        Assert.False(PcCopies.IsLate(new PcCopies.Computer { AddedUtc = DateTime.UtcNow }));
        Assert.True(PcCopies.IsLate(new PcCopies.Computer { AddedUtc = DateTime.UtcNow.AddDays(-9), LastUtc = DateTime.UtcNow.AddDays(-4) }));
        Assert.False(PcCopies.IsLate(new PcCopies.Computer { AddedUtc = DateTime.UtcNow.AddDays(-9), LastUtc = DateTime.UtcNow.AddDays(-1) }));
    }

    [Fact]
    public async Task Lists_finished_backups_and_zips_them_without_the_mailbox_password()
    {
        using var root = new TempRoot();
        root.AddShard("alpha", 2801);
        var backups = Path.Join(root.Path, "shards", "alpha", "ClaudeUO-Backups");
        foreach (var name in new[] { "2026-12-20_0400", "2026-12-21_0400", "2026-12-22_0400.partial", "manual_2026-12-21_101112", "world-copy" })
        {
            Directory.CreateDirectory(Path.Join(backups, name, "Items"));
            File.WriteAllText(Path.Join(backups, name, "Items", "Items.bin"), name);
        }

        File.WriteAllText(SaveCheck.BrokenFile(Path.Join(backups, "2026-12-20_0400")), "didn't load");
        var login = Path.Join(LoginBackups.Folder(root.Path), "2026-12-21_0400");
        Directory.CreateDirectory(login);
        File.WriteAllText(Path.Join(login, "accounts.json"), "[]");
        File.WriteAllText(Path.Join(login, "mail.json"), "app password");

        Assert.Equal([("alpha", "2026-12-21_0400"), ("alpha", "manual_2026-12-21_101112"), (PcCopies.Login, "2026-12-21_0400")], PcCopies.List(root.Path).OrderBy(b => b.Shard == PcCopies.Login).ThenBy(b => b.Name, StringComparer.Ordinal));

        Assert.Equal(["2026-12-21_0400/Items/Items.bin"], await Entries(PcCopies.FolderOf(root.Path, "alpha", "2026-12-21_0400")));
        Assert.Equal(["2026-12-21_0400/accounts.json"], await Entries(PcCopies.FolderOf(root.Path, PcCopies.Login, "2026-12-21_0400")));

        foreach (var bad in new[] { "..", "../../Configuration", "world-copy", "2026-12-22_0400.partial", "2026-01-01_0400", "" })
        {
            Assert.Throws<HostException>(() => PcCopies.FolderOf(root.Path, "alpha", bad));
        }

        Assert.Throws<HostException>(() => PcCopies.FolderOf(root.Path, "../login", "2026-12-21_0400"));
    }

    private static async Task<string[]> Entries(string backup)
    {
        var zip = new MemoryStream();
        await PcCopies.WriteZip(backup, zip);
        using var read = new ZipArchive(new MemoryStream(zip.ToArray()));
        return read.Entries.Select(e => e.FullName).ToArray();
    }
}
