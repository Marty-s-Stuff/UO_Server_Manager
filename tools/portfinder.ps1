# Puts open ports in uosm.json: a port that's free stays as it is, one that another program holds moves to the next free
# one. Works before the first setup too; once set up, it asks before each change. Run through portfinder.cmd.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$file = Join-Path $root 'uosm.json'
$uosm = Join-Path $root 'host\uosm.exe'
$text = [IO.File]::ReadAllText($file)

# Bound but never listening, so Windows Firewall doesn't ask about it. Both addresses: a program can hold just one.
function Test-Open($port) {
    foreach ($address in [Net.IPAddress]::Any, [Net.IPAddress]::Loopback) {
        $socket = New-Object Net.Sockets.Socket 'InterNetwork', 'Stream', 'Tcp'
        try { $socket.ExclusiveAddressUse = $true; $socket.Bind((New-Object Net.IPEndPoint $address, $port)) }
        catch { return $false }
        finally { $socket.Close() }
    }
    $true
}

# UO Shard Manager's own ports aren't a clash while it's running, or every run would move them.
$ids = @(Get-Process uosm -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $uosm } | ForEach-Object { $_.Id })
$ours = @(Get-NetTCPConnection -State Listen | Where-Object { $ids -contains $_.OwningProcess } | ForEach-Object { [int]$_.LocalPort })

# Never these, even when nothing is using them right now: setup refuses them.
$taken = @((Get-Content -Raw (Join-Path $root 'server\Distribution\Data\claudeuo\live-guard.json') | ConvertFrom-Json).forbiddenPorts)
if (Test-Path $uosm) {
    # A shard's game port, and its control port 1000 above it.
    & $uosm status | Select-String '^\S+\s+port (\d+)' | ForEach-Object { $game = [int]$_.Matches[0].Groups[1].Value; $taken += $game, ($game + 1000) }
}

foreach ($setting in @('loginPort', 2593, 'The game'), @('websitePort', 8080, 'The website'), @('panelPort', 8793, 'The control panel')) {
    $name, $default, $what = $setting
    # Not in a // comment
    $line = [regex]"(?<!//.*)(`"$name`"\s*:\s*)(\d{1,5})"
    $match = $line.Match($text)
    $old = if ($match.Success) { [int]$match.Groups[2].Value } else { $default }
    $port = if ($old -lt 1024 -or $old -gt 65535) { $default } else { $old }
    while ($taken -contains $port -or -not ($ours -contains $port -or (Test-Open $port))) {
        if (++$port -gt 65535) { throw "No open port found for $name." }
    }
    if ($match.Success -and $port -eq $old) {
        Write-Host ('{0,-18} {1,-12} {2} is open' -f $what, $name, $port)
        $taken += $port
        continue
    }

    $found = if ($port -eq $old) { "$port is open, and uosm.json has no line for it yet" } else { "$old can't be used, $port is open" }
    Write-Host ('{0,-18} {1,-12} {2}' -f $what, $name, $found) -ForegroundColor Yellow
    # Before the first setup nobody uses the old port, so there's nothing to ask about.
    if ((Test-Path $uosm) -and (Read-Host "  Put $port in uosm.json? (Y/N)") -notmatch '^[Yy]') {
        $taken += $old
        continue
    }

    $taken += $port
    $changed = $true
    if ($match.Success) { $text = $line.Replace($text, "`${1}$port", 1) }
    # A uosm.json from before this setting: add it at the top.
    else { $text = ([regex]'(?m)^\s*\{').Replace($text, "`$0`r`n  `"$name`": $port,", 1) }
}

Write-Host ''
if (-not $changed) { Write-Host 'Nothing changed in uosm.json.'; exit 0 }
[IO.File]::WriteAllText($file, $text)
Write-Host 'Saved in uosm.json. To use them: setup.cmd, then stop.cmd and start.cmd.' -ForegroundColor Green
Write-Host 'In ClassicUO''s settings.json, "port" must be the same as loginPort.'
