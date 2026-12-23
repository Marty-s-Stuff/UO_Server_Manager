# UO Shard Manager updater, run through update.cmd. Checks for a newer release, shows what changed and asks first.
# The new version is built in temp\ while everything keeps running; only the swap stops the login server, panel and
# shards (saved first), for well under a minute. Never touches uosm.json, shards\, login\, panel.json, panel-users.json or backup-keys.json. The version
# it replaces is kept in previous\: "update.cmd rollback" puts it back.
# Each shard keeps its own game build until its Install button on the panel's Updates page (tested on a copy first).
param([switch]$Rollback)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
$uosm = Join-Path $root 'host\uosm.exe'

# What an update replaces: UO Shard Manager's own code and the built manager; everything else is the owner's.
$code = @('server', 'tools', 'host', 'README.md', 'RELEASING.md', 'version.txt', 'setup.cmd', 'start.cmd', 'stop.cmd', 'panel.cmd', 'portfinder.cmd', 'update.cmd', '.gitignore')

function Stop-All {
    # Remembers which shards were running, so the same ones come back.
    $script:running = @(& $uosm status | Select-String '^(\S+)\s+port \d+\s+running' | ForEach-Object { $_.Matches[0].Groups[1].Value })
    foreach ($shard in $script:running) { & $uosm stop $shard }
    & $uosm login stop | Out-Null
    # The panel is host\uosm.exe too, and Windows can't replace a running program's files.
    Get-CimInstance Win32_Process -Filter "Name = 'uosm.exe'" | Where-Object { $_.ExecutablePath -eq $uosm } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
    Start-Sleep 2
}

function Start-All {
    # Started without capturing output: these leave a process running in the background, and PowerShell would wait for
    # it to close the captured output, which it never does.
    foreach ($arguments in @(, @('login', 'start')) + @($script:running | ForEach-Object { , @('start', $_) })) {
        (Start-Process $uosm $arguments -NoNewWindow -PassThru).WaitForExit()
    }
}

# Moves each code item from $from into $to (replacing what's there); missing items are skipped.
function Move-Code($from, $to) {
    New-Item -ItemType Directory -Force $to | Out-Null
    foreach ($item in $code) {
        $source = Join-Path $from $item
        if (Test-Path $source) {
            $target = Join-Path $to $item
            if (Test-Path $target) { Remove-Item -Recurse -Force $target }
            Move-Item $source $target
        }
    }
}

if ($Rollback) {
    $previous = Join-Path $root 'previous'
    if (-not (Test-Path (Join-Path $previous 'version.txt'))) { Write-Host 'There is no previous version to go back to.'; exit 1 }
    Write-Host "Going back to version $(Get-Content (Join-Path $previous 'version.txt'))."
    Stop-All
    $swap = Join-Path $root 'temp\rollback'
    Move-Code $root $swap
    Move-Code $previous $root
    Move-Code $swap $previous
    Start-All
    Write-Host 'Done. "update.cmd" again brings the newer version back. Open the control panel again with panel.cmd.' -ForegroundColor Green
    exit 0
}

$source = (Get-Content (Join-Path $PSScriptRoot 'update-source.txt') | Where-Object { $_ -match '^\s*http' } | Select-Object -First 1).Trim()
if ($source -match 'OWNER/REPO') { Write-Host 'No update address is set yet (tools\update-source.txt).'; exit 1 }
$current = (Get-Content (Join-Path $root 'version.txt')).Trim()
$release = Invoke-RestMethod $source -Headers @{ 'User-Agent' = 'uosm-updater' }
$latest = $release.tag_name.TrimStart('v')
if ([string]::CompareOrdinal($latest, $current) -le 0) { Write-Host "UO Shard Manager $current is the latest version."; exit 0 }

Write-Host "UO Shard Manager $latest is available (you have $current)." -ForegroundColor Green
Write-Host ''
Write-Host $release.body
Write-Host ''
Write-Host 'Players are disconnected for under a minute while it switches over. Right now:'
foreach ($line in & $uosm status) {
    Write-Host "  $line"
    if ($line -match '^(\S+)\s+port \d+\s+running') { & $uosm status $Matches[1] | Select-String 'players online' | ForEach-Object { Write-Host "    $($_.Line.Trim())" } }
}
if ((Read-Host 'Update now? (Y/N)') -notmatch '^[Yy]') { exit 0 }

# This folder's own .NET and package cache, as setup uses them
$dotnet = Join-Path $root 'dotnet'
$env:DOTNET_ROOT = $dotnet
$env:NUGET_PACKAGES = Join-Path $root 'nuget'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:MSBUILDDISABLENODEREUSE = '1'
$env:PATH = "$dotnet;$env:PATH"

$temp = Join-Path $root 'temp\update'
if (Test-Path $temp) { Remove-Item -Recurse -Force $temp }
New-Item -ItemType Directory -Force $temp | Out-Null
Write-Host 'Downloading...'
Invoke-WebRequest $release.zipball_url -OutFile (Join-Path $temp 'release.zip') -Headers @{ 'User-Agent' = 'uosm-updater' } -UseBasicParsing
Expand-Archive (Join-Path $temp 'release.zip') (Join-Path $temp 'files')
# GitHub's zip holds one folder named after the repository and commit.
$new = (Get-ChildItem (Join-Path $temp 'files') -Directory | Select-Object -First 1).FullName
if (-not (Test-Path (Join-Path $new 'server\ModernUO.slnx')) -or -not (Test-Path (Join-Path $new 'version.txt'))) {
    Write-Host "That download isn't a UO Shard Manager release. Nothing was changed." -ForegroundColor Yellow; exit 1
}

Write-Host 'Building the new version (a few minutes; everything keeps running)...'
dotnet build (Join-Path $new 'server') -c Release --nologo -v q -p:UseSharedCompilation=false
if ($LASTEXITCODE) { Write-Host 'The new version did not build. Nothing was changed.' -ForegroundColor Yellow; exit 1 }
dotnet publish (Join-Path $new 'server\Projects\ClaudeUO.Host\ClaudeUO.Host.csproj') -c Release --nologo -v q -p:UseSharedCompilation=false
if ($LASTEXITCODE) { Write-Host 'The new manager did not build. Nothing was changed.' -ForegroundColor Yellow; exit 1 }
dotnet build (Join-Path $new 'server\Projects\ClaudeUO.ArtExport') -c Release -o (Join-Path $new 'host\artexport') --nologo -v q -p:UseSharedCompilation=false
if ($LASTEXITCODE) { Write-Host 'The My UO picture maker did not build. Nothing was changed.' -ForegroundColor Yellow; exit 1 }

Write-Host 'Switching over...'
Stop-All
$previous = Join-Path $root 'previous'
if (Test-Path $previous) { Remove-Item -Recurse -Force $previous }
Move-Code $root $previous
Move-Code $new $root
# New settings in uosm.json have defaults; setup also makes anything new a release needs (no passwords asked again).
& $uosm setup | Out-Null
Start-All
Remove-Item -Recurse -Force $temp

Write-Host ''
Write-Host "Updated to $latest." -ForegroundColor Green
Write-Host "Each shard keeps its game build until you press Install on the panel's Updates page (it's tested on a copy first)."
Write-Host 'If something is wrong: "update.cmd rollback" goes back to the version you had.'
Write-Host 'The control panel was closed for the switch: open it again with panel.cmd.'
