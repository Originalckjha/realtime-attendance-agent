<#
.SYNOPSIS
    Builds a ready-made folder (and a .zip of it) for installing the Realtime Attendance Agent on PCs that have no
    .NET SDK: copy the folder to the PC and double-click Install.cmd.

.DESCRIPTION
    The folder holds the agent (self-contained, so the PCs need no .NET), Realtime's SBXPC library, the installer, and a
    package.json with your defaults: the output, its file or address, and where the machine is. It holds no key and no
    header: HRHub PCs pair with a one-time code, and webhook headers are given to the installer (-WebhookHeader).

    Realtime's library is Realtime's software, and the folder may hold the address your punches go to: keep the folder
    inside your organisation and never publish it. It is built outside the repository.

    Needs the .NET 10 SDK, and Realtime's SBXPCDLL64.dll, SBPCCOMM64.dll and GEN_FONT64.dll in the sdk folder next to
    this script (or -SdkFolder). Defaults not given come from the agent installed on this PC, never its key or headers.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Build-AgentPackage.ps1 -Output csv -MachineIp 192.168.10.201

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Build-AgentPackage.ps1 -Output webhook -WebhookUrl https://example.com/punches -EveryMinutes 5

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Build-AgentPackage.ps1 -Output hrhub -HRHubUrl https://hr.example.com
#>
[CmdletBinding()]
param(
    # Where the punches go: csv, webhook or hrhub. Without it, the installer asks on each PC.
    [ValidateSet('csv', 'webhook', 'hrhub')]
    [string] $Output,

    # csv: the CSV file on each PC (environment variables such as %USERPROFILE% are expanded there). Default: each
    # user's Documents\Attendance\punches.csv.
    [string] $CsvPath,

    # webhook: the address that receives the punches.
    [string] $WebhookUrl,

    # hrhub: HRHub's address.
    [string] $HRHubUrl,

    # Where the machine is, as a hint for new PCs (they look for it by themselves too).
    [string] $MachineIp,
    [int] $MachinePort = 0,
    [string] $MachineSerial,

    # csv and webhook: how often the agent reads the machine, in minutes (default 10).
    [int] $EveryMinutes = 0,

    # The folder to create (replaced if it exists). Default: "Realtime-Attendance-Agent-Package" next to the repository.
    [string] $OutputFolder,

    [string] $SdkFolder
)

$ErrorActionPreference = 'Stop'
$repoRoot = $PSScriptRoot
$ExeName = 'RealtimeAttendanceAgent.exe'
$LibraryFiles = @('SBXPCDLL64.dll', 'SBPCCOMM64.dll', 'GEN_FONT64.dll')

if (-not $OutputFolder) { $OutputFolder = Join-Path (Split-Path $repoRoot -Parent) 'Realtime-Attendance-Agent-Package' }
$OutputFolder = [IO.Path]::GetFullPath($OutputFolder)
$inRepo = $OutputFolder.TrimEnd('\') -ieq $repoRoot.TrimEnd('\') -or $OutputFolder.StartsWith($repoRoot.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)
if ($inRepo) { throw "The package must be built outside the repository (it holds Realtime's library)." }
if (-not $SdkFolder) { $SdkFolder = Join-Path $repoRoot 'sdk' }
foreach ($file in $LibraryFiles) {
    if (-not (Test-Path (Join-Path $SdkFolder $file))) { throw "Realtime's $file is not in $SdkFolder (see README.md, set-up step 1)." }
}
if ($EveryMinutes -lt 0 -or $EveryMinutes -gt 720) { throw '-EveryMinutes must be between 1 and 720.' }

# Defaults from the agent installed on this PC: its output and addresses only, never its key or headers.
$installed = Join-Path $env:LOCALAPPDATA 'RealtimeAttendanceAgent\settings.json'
if (Test-Path $installed) {
    $current = Get-Content $installed -Raw | ConvertFrom-Json
    if (-not $Output -and $current.Output) { $Output = ([string]$current.Output).ToLowerInvariant() }
    if (-not $WebhookUrl -and $current.WebhookUrl -and $Output -eq 'webhook') { $WebhookUrl = [string]$current.WebhookUrl }
    if (-not $HRHubUrl -and $current.HRHubUrl -and $Output -eq 'hrhub') { $HRHubUrl = [string]$current.HRHubUrl }
    if (-not $MachineIp -and $current.MachineIp) { $MachineIp = [string]$current.MachineIp }
    if ($MachinePort -le 0 -and $current.MachinePort) { $MachinePort = [int]$current.MachinePort }
    if (-not $MachineSerial -and $current.MachineSerial) { $MachineSerial = [string]$current.MachineSerial }
    $current = $null
}
if ($Output -eq 'webhook' -and -not $WebhookUrl) { throw 'Pass -WebhookUrl (the address that receives the punches).' }
if ($Output -eq 'hrhub' -and -not $HRHubUrl) { throw 'Pass -HRHubUrl (HRHub''s https:// address).' }

Write-Host "== Building the Realtime Attendance Agent package in $OutputFolder" -ForegroundColor Cyan
if (Test-Path $OutputFolder) { Remove-Item -Recurse -Force $OutputFolder }
$agentDir = Join-Path $OutputFolder 'agent'
New-Item -ItemType Directory -Force -Path $agentDir | Out-Null

Push-Location $repoRoot   # so that global.json selects the SDK
try { & dotnet publish (Join-Path $repoRoot 'src\RealtimeAttendanceAgent\RealtimeAttendanceAgent.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o $agentDir --nologo -v q }
finally { Pop-Location }
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed (see above).' }
Get-ChildItem $agentDir -Filter '*.pdb' | Remove-Item -Force
foreach ($file in $LibraryFiles) { Copy-Item (Join-Path $SdkFolder $file) $agentDir -Force }
Copy-Item (Join-Path $repoRoot 'Install-AttendanceAgent.ps1') $OutputFolder
Copy-Item (Join-Path $repoRoot 'LICENSE') (Join-Path $OutputFolder 'LICENSE.txt')

$package = [ordered]@{}
if ($Output) { $package.output = $Output }
if ($CsvPath) { $package.csvPath = $CsvPath }
if ($WebhookUrl) { $package.webhookUrl = $WebhookUrl.Trim() }
if ($HRHubUrl) { $package.hrhubUrl = $HRHubUrl.Trim().TrimEnd('/') }
if ($MachineIp) { $package.machineIp = $MachineIp }
if ($MachinePort -gt 0) { $package.machinePort = $MachinePort }
if ($MachineSerial) { $package.machineSerial = $MachineSerial }
if ($EveryMinutes -gt 0) { $package.everyMinutes = $EveryMinutes }
ConvertTo-Json -InputObject $package | Set-Content -Path (Join-Path $OutputFolder 'package.json') -Encoding UTF8

$crlf = "`r`n"
Set-Content -Path (Join-Path $OutputFolder 'Install.cmd') -Encoding ASCII -Value (
    '@echo off' + $crlf +
    'rem Installs (or updates) the Realtime Attendance Agent on this PC, for the Windows user signed in now.' + $crlf +
    'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-AttendanceAgent.ps1" %*' + $crlf +
    'echo.' + $crlf + 'pause')
Set-Content -Path (Join-Path $OutputFolder 'Uninstall.cmd') -Encoding ASCII -Value (
    '@echo off' + $crlf +
    'rem Removes the Realtime Attendance Agent from this PC (the signed-in Windows user''s copy).' + $crlf +
    'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-AttendanceAgent.ps1" -Uninstall' + $crlf +
    'echo.' + $crlf + 'pause')

$version = (Get-Item (Join-Path $agentDir $ExeName)).VersionInfo.FileVersion
switch ($Output) {
    'csv' { $where = 'a CSV file on the PC (' + $(if ($CsvPath) { $CsvPath } else { 'Documents\Attendance\punches.csv' }) + ')' }
    'webhook' { $where = ([Uri]$WebhookUrl).GetLeftPart('Path') }
    'hrhub' { $where = "HRHub at $($HRHubUrl.TrimEnd('/'))" }
    default { $where = 'the output you choose when installing (a CSV file, a web address or HRHub)' }
}
$steps = if ($Output -eq 'hrhub') {
    "  1. In HRHub, the SuperAdmin opens Attendance machine > Add an office PC. HRHub shows a pairing code that works$crlf" +
    "     once, for 30 minutes.$crlf" +
    "  2. Copy this folder to the PC (for example from a USB stick) and double-click Install.cmd. Type the code when asked.$crlf" +
    "  Install it on as many PCs as you like: HRHub asks one PC that is on at a time."
}
else {
    "  1. Copy this folder to the PC (for example from a USB stick). The PC must be on the same network as the machine.$crlf" +
    "  2. Double-click Install.cmd and answer its questions. It tests the machine and finishes.$crlf" +
    "  Install it on one PC per machine: two PCs would each deliver every punch."
}
$secrets = if ($Output -eq 'webhook') { ' and the web address the punches go to' } else { '' }
Set-Content -Path (Join-Path $OutputFolder 'README.txt') -Encoding UTF8 -Value @"
Realtime Attendance Agent $version
===================================

Reads the punches from the Realtime attendance machine on this network and delivers the new ones to
$where.

Install (about a minute, no administrator rights needed)
$steps

Update: run Install.cmd from a newer folder (the PC keeps its settings).
Remove: Uninstall.cmd (a CSV file of punches stays).
Log:    %LOCALAPPDATA%\RealtimeAttendanceAgent\agent.log

A PC that is asleep cannot read the machine. For a PC that always does, set Sleep to Never when plugged in
(Settings > System > Power).

This folder holds Realtime's SBXPC library (Realtime's software, from its free Data Transfer Utility)$secrets.
Keep it inside your organisation. The agent itself is open source under the MIT licence (LICENSE.txt).
"@

$zip = $OutputFolder.TrimEnd('\') + '.zip'
if (Test-Path $zip) { Remove-Item -Force $zip }
Compress-Archive -Path (Join-Path $OutputFolder '*') -DestinationPath $zip
Write-Host "   Folder: $OutputFolder"
Write-Host "   Zip:    $zip ($([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB)"
Write-Host "   Agent $version, punches to $where$(if ($MachineIp) { ", machine $($MachineIp):$(if ($MachinePort -gt 0) { $MachinePort } else { 5005 })" })."
