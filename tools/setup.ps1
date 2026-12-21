# UO Shard Manager setup: gets .NET (into dotnet\, nothing installed system-wide), builds the server and the
# manager, then applies uosm.json. Run through setup.cmd.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

$dotnet = Join-Path $root 'dotnet'
if (-not (Test-Path (Join-Path $dotnet 'dotnet.exe'))) {
    Write-Host 'Getting .NET (about 250 MB, one time only)...'
    $script = Join-Path $env:TEMP 'dotnet-install.ps1'
    Invoke-WebRequest 'https://dot.net/v1/dotnet-install.ps1' -OutFile $script -UseBasicParsing
    & $script -Channel 11.0 -InstallDir $dotnet -NoPath
}

# This folder's own .NET and package cache, never the system's
$env:DOTNET_ROOT = $dotnet
$env:NUGET_PACKAGES = Join-Path $root 'nuget'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:PATH = "$dotnet;$env:PATH"

Write-Host 'Building the server (a few minutes the first time)...'
dotnet build server -c Release --nologo -v q
if ($LASTEXITCODE) { throw 'The server build failed (see the messages above).' }
dotnet publish server/Projects/ClaudeUO.Host/ClaudeUO.Host.csproj -c Release --nologo -v q
if ($LASTEXITCODE) { throw 'The manager build failed (see the messages above).' }
dotnet build server/Projects/ClaudeUO.ArtExport -c Release -o host/artexport --nologo -v q
if ($LASTEXITCODE) { throw 'The My UO picture maker build failed (see the messages above).' }
# The builds leave helper programs waiting for more work; close them so nothing keeps running or holds files here.
dotnet build-server shutdown | Out-Null

& (Join-Path $root 'host\uosm.exe') setup
if ($LASTEXITCODE) {
    Write-Host ''
    Write-Host 'Setup stopped: fix what it says above in uosm.json, then run setup.cmd again.' -ForegroundColor Yellow
    exit 1
}
Write-Host 'Next: double-click start.cmd, then make your first shard in the panel (New shard).'
