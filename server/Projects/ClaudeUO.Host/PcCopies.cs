using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ClaudeUO.Host;

/// <summary>
/// Backups on the owner's own computer: on a rented server every backup dies with the server, and the server can't
/// reach a PC at home, so the PC fetches them. The panel gives out a Windows script with its own key, which can only
/// list and download backups. Only hashes of the keys are kept (backup-keys.json next to panel.json).
/// </summary>
public static partial class PcCopies
{
    /// <summary>The name the login server's own backups go by, next to the shards' names.</summary>
    public const string Login = "_login-server";

    public const int LateDays = 3;

    public sealed class Computer
    {
        public string Name { get; set; } = "";
        public string KeyHash { get; set; } = "";
        public string AddedBy { get; set; } = "";
        public DateTime AddedUtc { get; set; }
        public DateTime? LastUtc { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly object Writing = new();

    private static string FilePath(string root) => Path.Join(root, "backup-keys.json");

    public static List<Computer> Computers(string root)
    {
        lock (Writing)
        {
            return File.Exists(FilePath(root)) ? JsonSerializer.Deserialize<List<Computer>>(File.ReadAllText(FilePath(root)), Json) ?? [] : [];
        }
    }

    private static void Change(string root, Action<List<Computer>> change)
    {
        lock (Writing)
        {
            var computers = Computers(root);
            change(computers);
            // Replaced whole: the login server's watcher reads it from another process.
            File.WriteAllText(FilePath(root) + ".new", JsonSerializer.Serialize(computers, Json));
            File.Move(FilePath(root) + ".new", FilePath(root), true);
        }
    }

    /// <summary>Adds a computer and returns its script. The same name again replaces the old key.</summary>
    public static string Add(string root, PanelUsers.User owner, string name, string panelUrl, int keep)
    {
        name = name.Trim();
        if (!NameRule().IsMatch(name))
        {
            throw new HostException("name the computer with 1-40 letters, digits, spaces, dots, dashes or underscores");
        }

        if (keep is < 1 or > 3650)
        {
            throw new HostException("keep 1 to 3650 copies");
        }

        // The key and the players' accounts travel over this address, so plain http only within this computer.
        if (!Uri.TryCreate(panelUrl, UriKind.Absolute, out var url) || url.Scheme != "https" && !(url.Scheme == "http" && url.IsLoopback))
        {
            throw new HostException("open the panel at its https address first: backups hold player accounts, so they are only sent encrypted");
        }

        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        Change(root, computers =>
        {
            computers.RemoveAll(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            computers.Add(new Computer { Name = name, KeyHash = KeyHash(key), AddedBy = owner.Username, AddedUtc = DateTime.UtcNow });
        });
        return Script.ReplaceLineEndings("\r\n").Replace("@URL@", url.GetLeftPart(UriPartial.Authority)).Replace("@HOST@", url.Host.Trim('[', ']').Replace(':', '-'))
            .Replace("@KEY@", key).Replace("@KEEP@", keep.ToString());
    }

    public static void Remove(string root, string name) => Change(root, computers => computers.RemoveAll(c => c.Name == name));

    /// <summary>The computer this key belongs to, or null. A key stops working when the owner who made it is no longer one.</summary>
    public static Computer? Find(string root, string key)
    {
        var hash = Encoding.ASCII.GetBytes(KeyHash(key));
        var computer = Computers(root).FirstOrDefault(c => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(c.KeyHash), hash));
        return computer != null && PanelUsers.Find(root, computer.AddedBy) is { Owner: true } ? computer : null;
    }

    /// <summary>Marked when the script says it has everything, not when it asks, so failing downloads show up as late.</summary>
    public static void Collected(string root, Computer computer) =>
        Change(root, computers =>
        {
            foreach (var c in computers.Where(c => c.KeyHash == computer.KeyHash))
            {
                c.LastUtc = DateTime.UtcNow;
            }
        });

    public static bool IsLate(Computer c) => DateTime.UtcNow - (c.LastUtc ?? c.AddedUtc) > TimeSpan.FromDays(LateDays);

    /// <summary>Every finished backup of every shard and the login server, except worlds that didn't load.</summary>
    public static List<(string Shard, string Name)> List(string root)
    {
        var list = new List<(string, string)>();
        var shards = Path.Join(root, "shards");
        foreach (var name in Directory.Exists(shards) ? Directory.GetDirectories(shards).Select(f => Path.GetFileName(f)!).Order() : Enumerable.Empty<string>())
        {
            try
            {
                var folder = Backups.Folder(new Shard(root, name));
                list.AddRange((Directory.Exists(folder) ? Directory.GetDirectories(folder) : [])
                    .Where(b => BackupName().IsMatch(Path.GetFileName(b)) && !File.Exists(SaveCheck.BrokenFile(b))).Select(b => (name, Path.GetFileName(b)!)));
            }
            catch (HostException)
            {
                // Not a complete shard folder (for example one being created right now).
            }
        }

        list.AddRange(LoginBackups.List(root).Where(b => BackupName().IsMatch(b)).Select(b => (Login, b)));
        return list;
    }

    public static string FolderOf(string root, string shard, string backup)
    {
        var path = Path.Join(shard == Login ? LoginBackups.Folder(root) : Backups.Folder(new Shard(root, shard)), backup);
        return BackupName().IsMatch(backup) && Directory.Exists(path) ? path : throw new HostException($"no backup {backup} of {shard}");
    }

    /// <summary>Zips a backup straight into the download, so a server short on disk needs no room for it.</summary>
    public static async Task WriteZip(string backup, Stream to)
    {
        await using var zip = await ZipArchive.CreateAsync(to, ZipArchiveMode.Create, true, null);
        foreach (var file in Directory.GetFiles(backup, "*", SearchOption.AllDirectories))
        {
            // The mailbox password never leaves the server; it is typed again after a restore.
            if (Path.GetFileName(file) == "mail.json")
            {
                continue;
            }

            var entry = zip.CreateEntry($"{Path.GetFileName(backup)}/{Path.GetRelativePath(backup, file).Replace('\\', '/')}", CompressionLevel.Fastest);
            await using var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await using var into = await entry.OpenAsync();
            await from.CopyToAsync(into);
        }
    }

    private static string KeyHash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    [GeneratedRegex("^[A-Za-z0-9 ._-]{1,40}$")]
    private static partial Regex NameRule();

    // Finished backups only: not .partial copies, nor the world copy kept for a test shard.
    [GeneratedRegex(@"^([a-z-]+_)?\d{4}-\d{2}-\d{2}_\d{4}(\d{2})?$")]
    private static partial Regex BackupName();

    // One file to double-click: cmd starts Windows' own PowerShell on the part below "#PS". It keeps a number of
    // copies, not days: when the server is gone, what is already on the PC must never age away.
    private const string Script = """
        @echo off
        rem Copies your shard backups from @HOST@ to this computer. Made by UO Shard Manager.
        rem Keep this file private: its key can download your backups. Remove the computer on the panel's Backups page to cancel it.
        rem Double-click to set up. "get-backups.cmd stop" ends the daily copies.
        set "UOSM_SELF=%~f0"
        set "UOSM_MODE=%~1"
        powershell -NoProfile -Command "iex ((Get-Content -Raw -LiteralPath $env:UOSM_SELF) -split '(?m)^#PS\r?$',2)[1]"
        exit /b %errorlevel%
        #PS
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $url = '@URL@'
        $headers = @{ 'X-UOSM-Key' = '@KEY@' }
        $keep = @KEEP@
        $task = 'UO shard backups from @HOST@'
        $self = $env:UOSM_SELF
        $setup = $env:UOSM_MODE -ne 'run'

        if ($env:UOSM_MODE -eq 'stop') {
          Unregister-ScheduledTask -TaskName $task -Confirm:$false
          Write-Host 'Stopped. The copies you have stay where they are.'
          exit 0
        }

        if ($setup) {
          Write-Host 'This copies your shard backups from @HOST@ to this computer, now and every 6 hours while it is on.'
          $default = Join-Path $env:USERPROFILE 'UO Shard Backups\@HOST@'
          $folder = (Read-Host "Folder for the copies (Enter = $default)").Trim().Trim('"')
          if (-not $folder) { $folder = $default }
          if ($folder -notmatch '^([A-Za-z]:\\|\\\\)') { Write-Host 'That is not a full folder path, like D:\UO-Backups.'; Read-Host 'Press Enter to close'; exit 1 }
        } else {
          $folder = Split-Path -Parent $self
        }

        function Say($text) {
          Write-Host $text
          Add-Content -LiteralPath (Join-Path $folder 'copies.log') -Value "$(Get-Date -Format 'yyyy-MM-dd HH:mm') $text"
        }

        # No redirects: a sign-in page in front of the panel must not be sent the key.
        function Get-Panel($path, $file) {
          $ask = @{ Uri = "$url/pc-copies/$path"; Headers = $headers; UseBasicParsing = $true; MaximumRedirection = 0 }
          if ($file) { $ask.OutFile = $file }
          Invoke-WebRequest @ask
        }

        $reached = $false
        $failed = 0
        try {
          New-Item -ItemType Directory -Force -Path $folder | Out-Null
          $list = $null
          try { $list = (Get-Panel 'list').Content | ConvertFrom-Json } catch {
            if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 401) { throw 'the panel no longer accepts this computer. Get a new script on its Backups page.' }
            if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -ge 500) { throw }
            if (-not $_.Exception.Response -and $_.Exception -is [Net.WebException]) { throw }
          }
          if (-not $list.uosm) { throw 'something in front of the panel answered instead of it. If the panel is behind an extra sign-in (such as Cloudflare Access), let the address /pc-copies/ through.' }
          $reached = $true
          $new = 0
          $scheduled = '^\d{4}-\d\d-\d\d_\d{4}$'
          foreach ($shard in @($list.backups | Group-Object shard)) {
            # Names become files here, so nothing but plain names is accepted from the server.
            if ($shard.Name -match '[\\/:*?"<>|]|\.\.|^\s*\.?\s*$') { continue }
            $to = Join-Path $folder $shard.Name
            New-Item -ItemType Directory -Force -Path $to | Out-Null
            $names = @($shard.Group | ForEach-Object { $_.name } | Where-Object { $_ -match '^([a-z-]+_)?[0-9_-]+$' })
            $have = @(Get-ChildItem -LiteralPath $to -Filter *.zip | ForEach-Object { $_.BaseName })
            $newest = @($names + $have | Where-Object { $_ -match $scheduled } | Sort-Object -Unique -Descending | Select-Object -First $keep)
            foreach ($name in $names) {
              if ($have -contains $name -or ($name -match $scheduled -and $newest -notcontains $name)) { continue }
              $zip = Join-Path $to "$name.zip"
              try {
                Get-Panel "get?shard=$([Uri]::EscapeDataString($shard.Name))&name=$name" "$zip.partial" | Out-Null
                # A cut-off download has no list of files at its end, so it doesn't open.
                [IO.Compression.ZipFile]::OpenRead("$zip.partial").Dispose()
                Move-Item -LiteralPath "$zip.partial" -Destination $zip
                $new++
                if ($setup) { Write-Host "  $($shard.Name) $name" }
              } catch {
                $failed++
                Say "FAILED $($shard.Name) $name`: $($_.Exception.Message)"
              }
            }
            Get-ChildItem -LiteralPath $to -Filter *.zip | Where-Object { $_.BaseName -match $scheduled } | Sort-Object Name -Descending | Select-Object -Skip $keep | Remove-Item
          }
          if (-not $failed) { Get-Panel 'done' | Out-Null }
          Say "$new new backup(s) copied to $folder$(if ($failed) { ", $failed failed; the next run tries again" })"
        } catch {
          $failed++
          Say "FAILED: $($_.Exception.Message)"
        }

        if ($setup) {
          if ($reached) {
            $kept = Join-Path $folder 'get-backups.cmd'
            if ($self -ne $kept) { Copy-Item -LiteralPath $self -Destination $kept -Force }
            $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -WindowStyle Hidden -Command `"& '$($kept.Replace("'", "''"))' run`""
            $trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).Date -RepetitionInterval (New-TimeSpan -Hours 6)
            $options = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
            Register-ScheduledTask -TaskName $task -Action $action -Trigger $trigger -Settings $options -Force | Out-Null
            Write-Host "Done. New backups are copied every 6 hours while you are signed in to Windows. What happened is in $folder\copies.log."
            if ($self -ne $kept) { Write-Host 'You can delete the file you just ran: a copy is in that folder.' }
          } else {
            Write-Host 'Nothing was set up. Fix that and run this again.'
          }
          Read-Host 'Press Enter to close' | Out-Null
        }
        exit [int]($failed -gt 0)
        """;
}
