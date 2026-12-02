<#
.SYNOPSIS
    Installs the Realtime Attendance Agent on this PC. The agent reads the punches from a Realtime biometric attendance
    machine on the local network and delivers the new ones to a CSV file, to a web address (JSON) or to HRHub.

.DESCRIPTION
    Run it on a Windows PC on the same network as the attendance machine. No administrator rights are needed:
    everything goes into your own Windows profile. Run it again at any time to update the agent or to change a
    setting: it keeps the settings you do not change.

    It works from two places:
      * a ready-made folder made by Build-AgentPackage.ps1: double-click Install.cmd. The agent is in its agent\
        folder, and package.json holds the defaults chosen for your machine.
      * the repository: it builds the agent first (needs the .NET 10 SDK and Realtime's library in the sdk folder).

      1. Copies the agent to %LOCALAPPDATA%\RealtimeAttendanceAgent\app (a running agent is waited for, never stopped).
      2. Writes its settings (settings.json next to the app folder): where the punches go and where the machine is.
         With HRHub, it pairs this PC with a one-time code from HRHub.
      3. Schedules it in your Windows account (task \RealtimeAttendanceAgent\Realtime Attendance Agent), while you are
         signed in: every 10 minutes (-EveryMinutes) it reads the machine and delivers the new punches. With HRHub it
         checks in every 2 minutes and sends the punches when HRHub asks.
      4. Tests: reads the machine and checks the output without delivering punches (a web address gets one test
         request that holds no punches).

    README.md explains the outputs and the settings.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Install-AttendanceAgent.ps1 -Output csv -MachineIp 192.168.10.201

    The punches go to Documents\Attendance\punches.csv (-CsvPath for another file).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Install-AttendanceAgent.ps1 -Output webhook -WebhookUrl https://example.com/punches -WebhookHeader 'X-Api-Key: your-key'

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Install-AttendanceAgent.ps1 -Output hrhub -HRHubUrl https://hr.example.com -PairingCode 7K4Q-9MZP

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Install-AttendanceAgent.ps1 -Uninstall

    Removes the task, the program, its settings and its log. A CSV file of punches stays where it is.
#>
[CmdletBinding()]
param(
    # Where the punches go: csv (a CSV file), webhook (a web address, as JSON) or hrhub. Asked for when not given.
    [ValidateSet('csv', 'webhook', 'hrhub')]
    [string] $Output,

    # csv: the CSV file. Default: Documents\Attendance\punches.csv of the Windows user who installs.
    [string] $CsvPath,

    # webhook: the address that receives the punches (https://, or http:// on the local network).
    [string] $WebhookUrl,

    # webhook: headers sent with every request, each as 'Name: value' (for example 'X-Api-Key: abc123'). They replace
    # the saved headers; without -WebhookHeader the saved ones stay.
    [string[]] $WebhookHeader,

    # hrhub: HRHub's address (https://...).
    [string] $HRHubUrl,

    # hrhub: the one-time pairing code from HRHub (Attendance machine > Add an office PC). Asked for when needed.
    [string] $PairingCode,

    # hrhub: a brand-new random key instead of pairing; only for the first PC, while HRHub's server has no key yet.
    [switch] $NewKey,

    # The attendance machine's IP address and port (machine Menu > Comm). Asked for when not known; without an
    # address the agent looks for the machine on this PC's network.
    [string] $MachineIp,
    [int] $MachinePort = 0,
    [int] $MachineNumber = 1,
    [int] $MachinePassword = 0,

    # csv and webhook: how often the agent reads the machine, in minutes (1 to 720; default 10).
    [int] $EveryMinutes = 0,

    # The first delivery starts with the punches of this date (yyyy-MM-dd). Default: the 1st of the previous month.
    [string] $FirstSyncFrom,

    # Folder with Realtime's SBXPCDLL64.dll, SBPCCOMM64.dll and GEN_FONT64.dll (repository use). Default: the sdk folder.
    [string] $SdkFolder,

    # Install without scheduling: the agent then runs only when started by hand.
    [switch] $NoSchedule,

    # Remove the agent from this PC: its task, the program, its settings (with any key or header) and its log.
    [switch] $Uninstall
)

$ErrorActionPreference = 'Stop'
$TaskName = 'Realtime Attendance Agent'
$TaskPath = '\RealtimeAttendanceAgent\'
$ExeName = 'RealtimeAttendanceAgent.exe'
$LibraryFiles = @('SBXPCDLL64.dll', 'SBPCCOMM64.dll', 'GEN_FONT64.dll')

function Write-Step([string] $Text) { Write-Host ''; Write-Host "== $Text" -ForegroundColor Cyan }
function Write-Note([string] $Text) { Write-Host "   $Text" }
function Write-Warn([string] $Text) { Write-Host "   $Text" -ForegroundColor Yellow }

$agentHome = Join-Path $env:LOCALAPPDATA 'RealtimeAttendanceAgent'
$appDir = Join-Path $agentHome 'app'
$settingsPath = Join-Path $agentHome 'settings.json'
$exe = Join-Path $appDir $ExeName
$packagedAgent = Join-Path $PSScriptRoot 'agent'
$isPackage = Test-Path (Join-Path $packagedAgent $ExeName)

# ------------------------------------------------------------------------------------------- helpers
# The agent's tasks of this install (their program is in this install's folder).
function Get-AgentTasks {
    @(Get-ScheduledTask -TaskPath $TaskPath -ErrorAction SilentlyContinue | Where-Object {
        @($_.Actions | Where-Object { $_.Execute -and $_.Execute.StartsWith($appDir, [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0
    })
}

# How often the installed task runs, in minutes (0 when there is no task).
function Get-TaskMinutes {
    foreach ($task in Get-AgentTasks) {
        foreach ($trigger in $task.Triggers) {
            if ($trigger.Repetition -and $trigger.Repetition.Interval) {
                try { return [int][Xml.XmlConvert]::ToTimeSpan($trigger.Repetition.Interval).TotalMinutes } catch { }
            }
        }
    }
    return 0
}

# Waits until no copy of the agent from this install runs (it runs for seconds); never stops one.
function Wait-AgentIdle {
    $deadline = (Get-Date).AddSeconds(90)
    while ($true) {
        $running = @(Get-Process -Name 'RealtimeAttendanceAgent' -ErrorAction SilentlyContinue | Where-Object {
            try { $_.Path -and $_.Path.StartsWith($appDir, [StringComparison]::OrdinalIgnoreCase) } catch { $false }
        })
        if ($running.Count -eq 0) { return }
        if ((Get-Date) -gt $deadline) {
            throw "The agent is still running (process $($running[0].Id)) after 90 seconds. Wait a minute and run the installer again."
        }
        Start-Sleep -Seconds 2
    }
}

function Read-Settings {
    if (Test-Path $settingsPath) { return (Get-Content $settingsPath -Raw | ConvertFrom-Json) }
    return $null
}

function Set-Property($Object, [string] $Name, $Value) {
    if ($Object.PSObject.Properties[$Name]) { $Object.$Name = $Value }
    else { $Object | Add-Member -NotePropertyName $Name -NotePropertyValue $Value }
}

# A path as typed: environment variables expanded, relative to the current folder.
function Resolve-UserPath([string] $Path) {
    $expanded = [Environment]::ExpandEnvironmentVariables($Path.Trim())
    return $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($expanded)
}

# ============================================================================================ uninstall
if ($Uninstall) {
    Write-Step 'Removing the Realtime Attendance Agent from this PC'
    foreach ($task in Get-AgentTasks) {
        Unregister-ScheduledTask -TaskName $task.TaskName -TaskPath $task.TaskPath -Confirm:$false
        Write-Note "Task $($task.TaskPath)$($task.TaskName) removed."
    }
    Wait-AgentIdle
    if (Test-Path $appDir) { Remove-Item -Recurse -Force $appDir }
    foreach ($name in 'settings.json', 'agent-state.json', 'agent.log', 'agent.old.log', 'poll-error.txt') {
        $file = Join-Path $agentHome $name
        if (Test-Path $file) { Remove-Item -Force $file }
    }
    if ((Test-Path $agentHome) -and -not (Get-ChildItem $agentHome -Force | Select-Object -First 1)) { Remove-Item -Force $agentHome }
    Write-Note 'The program, its settings (with any key or header) and its log are removed. A CSV file of punches stays where it is.'
    return
}

if ($FirstSyncFrom -and -not ($FirstSyncFrom -match '^\d{4}-\d{2}-\d{2}$')) { throw '-FirstSyncFrom needs a date as yyyy-MM-dd.' }
if ($MachinePort -lt 0 -or $MachinePort -gt 65535) { throw '-MachinePort must be between 1 and 65535.' }
if ($EveryMinutes -lt 0 -or $EveryMinutes -gt 720) { throw '-EveryMinutes must be between 1 and 720.' }
if ($NewKey -and $Output -and $Output -ne 'hrhub') { throw '-NewKey is for -Output hrhub.' }

$package = $null
if ($isPackage -and (Test-Path (Join-Path $PSScriptRoot 'package.json'))) {
    $package = Get-Content (Join-Path $PSScriptRoot 'package.json') -Raw | ConvertFrom-Json
}

# ============================================================================================ 1. program
Write-Step 'Installing the agent program'
$stage = Join-Path ([IO.Path]::GetTempPath()) ('attendance-agent-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force -Path $stage | Out-Null
try {
    if ($isPackage) {
        Copy-Item (Join-Path $packagedAgent '*') $stage -Recurse -Force
    }
    else {
        if (-not $SdkFolder) { $SdkFolder = Join-Path $PSScriptRoot 'sdk' }
        foreach ($file in $LibraryFiles) {
            if (-not (Test-Path (Join-Path $SdkFolder $file))) {
                throw "Realtime's $file is not in $SdkFolder. Copy SBXPCDLL64.dll, SBPCCOMM64.dll and GEN_FONT64.dll from the Dll folder of Realtime's Data Transfer Utility there (see README.md), or pass -SdkFolder."
            }
        }
        if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
            throw 'Building the agent needs the .NET 10 SDK (https://dotnet.microsoft.com/download). Or install from a ready-made folder (Build-AgentPackage.ps1).'
        }
        $project = Join-Path $PSScriptRoot 'src\RealtimeAttendanceAgent\RealtimeAttendanceAgent.csproj'
        Write-Note 'Building it (Release, self-contained win-x64)...'
        Push-Location $PSScriptRoot   # so that global.json selects the SDK
        try { & dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o $stage --nologo -v q }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed (see above).' }
        foreach ($file in $LibraryFiles) { Copy-Item (Join-Path $SdkFolder $file) $stage -Force }
    }
    foreach ($file in @($ExeName) + $LibraryFiles) {
        if (-not (Test-Path (Join-Path $stage $file))) { throw "$file is missing from the agent's files." }
    }

    # A scheduled run must not start while the files change: pause the task, let a running agent finish.
    $paused = @()
    foreach ($task in Get-AgentTasks) {
        if ($task.State -ne 'Disabled') { Disable-ScheduledTask -TaskName $task.TaskName -TaskPath $task.TaskPath | Out-Null; $paused += $task }
    }
    try {
        Wait-AgentIdle
        New-Item -ItemType Directory -Force -Path $appDir | Out-Null
        Copy-Item (Join-Path $stage '*') $appDir -Recurse -Force
        # A folder that came by download or e-mail marks its files as from the internet.
        Get-ChildItem $appDir -Recurse -File | Unblock-File -ErrorAction SilentlyContinue
    }
    finally {
        foreach ($task in $paused) { Enable-ScheduledTask -TaskName $task.TaskName -TaskPath $task.TaskPath | Out-Null }
    }
}
finally {
    Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
}
$version = (Get-Item $exe).VersionInfo.FileVersion
Write-Note "Agent $version installed in $appDir."

# ============================================================================================ 2. settings
Write-Step 'Writing the settings'
New-Item -ItemType Directory -Force -Path $agentHome | Out-Null
$settings = Read-Settings
if (-not $settings) { $settings = New-Object PSObject }
$previousOutput = [string]$settings.Output

if (-not $Output) {
    if ($settings.Output) { $Output = [string]$settings.Output }
    elseif ($package -and $package.output) { $Output = [string]$package.output }
    else {
        Write-Note 'Where should the punches go?'
        Write-Note '  1  a CSV file on this PC (for Excel or payroll software)'
        Write-Note '  2  a web address that receives them as JSON (your own app, n8n, Make, ...)'
        Write-Note '  3  HRHub'
        switch ((Read-Host 'Type 1, 2 or 3').Trim()) {
            '1' { $Output = 'csv' }
            '2' { $Output = 'webhook' }
            '3' { $Output = 'hrhub' }
            default { throw 'Type 1, 2 or 3 (or pass -Output csv, webhook or hrhub).' }
        }
    }
}
$Output = $Output.Trim().ToLowerInvariant()
if ($Output -notin 'csv', 'webhook', 'hrhub') { throw "The output must be csv, webhook or hrhub, not '$Output'." }
Set-Property $settings 'Output' $Output
$keyIsNew = $false

if ($Output -eq 'csv') {
    if (-not $CsvPath -and $settings.CsvPath) { $CsvPath = [string]$settings.CsvPath }
    if (-not $CsvPath -and $package -and $package.csvPath) { $CsvPath = [string]$package.csvPath }
    if (-not $CsvPath) { $CsvPath = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Attendance\punches.csv' }
    $CsvPath = Resolve-UserPath $CsvPath
    if (Test-Path $CsvPath -PathType Container) { throw "$CsvPath is a folder: name the file, for example $(Join-Path $CsvPath 'punches.csv')." }
    Set-Property $settings 'CsvPath' $CsvPath
    $outputText = "punches to $CsvPath"
}
elseif ($Output -eq 'webhook') {
    if (-not $WebhookUrl -and $settings.WebhookUrl) { $WebhookUrl = [string]$settings.WebhookUrl }
    if (-not $WebhookUrl -and $package -and $package.webhookUrl) { $WebhookUrl = [string]$package.webhookUrl }
    if (-not $WebhookUrl) { $WebhookUrl = Read-Host 'The web address that receives the punches (https://...)' }
    $WebhookUrl = $WebhookUrl.Trim()
    if (-not ($WebhookUrl -match '^https?://\S+$')) { throw 'The web address must start with https:// (or http:// on the local network).' }
    Set-Property $settings 'WebhookUrl' $WebhookUrl
    if ($WebhookHeader) {
        $headers = New-Object PSObject
        foreach ($line in $WebhookHeader) {
            $colon = $line.IndexOf(':')
            if ($colon -lt 1) { throw "-WebhookHeader takes 'Name: value', for example 'X-Api-Key: abc123'." }
            Set-Property $headers $line.Substring(0, $colon).Trim() $line.Substring($colon + 1).Trim()
        }
        Set-Property $settings 'WebhookHeaders' $headers
    }
    $headerCount = 0
    if ($settings.WebhookHeaders) { $headerCount = @($settings.WebhookHeaders.PSObject.Properties).Count }
    $outputText = "punches to $(([Uri]$WebhookUrl).GetLeftPart('Path')), $headerCount header(s), values not shown"
}
else {
    if (-not $HRHubUrl -and $settings.HRHubUrl) { $HRHubUrl = [string]$settings.HRHubUrl }
    if (-not $HRHubUrl -and $package -and $package.hrhubUrl) { $HRHubUrl = [string]$package.hrhubUrl }
    if (-not $HRHubUrl) { $HRHubUrl = Read-Host "HRHub's address (https://...)" }
    $HRHubUrl = $HRHubUrl.Trim().TrimEnd('/')
    if (-not ($HRHubUrl -match '^https://' -or $HRHubUrl -match '^http://(localhost|127\.0\.0\.1)(:\d+)?')) { throw "HRHub's address must start with https://" }

    $hasKey = $settings.ApiKey -and ([string]$settings.ApiKey).Length -ge 32
    if ($NewKey) {
        $bytes = New-Object byte[] 36
        [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
        Set-Property $settings 'HRHubUrl' $HRHubUrl
        Set-Property $settings 'ApiKey' ([Convert]::ToBase64String($bytes).Replace('+', '-').Replace('/', '_').TrimEnd('='))   # 48 characters
        $keyIsNew = $true
        Write-Note 'Created a new key.'
    }
    elseif ($hasKey -and -not $PairingCode) {
        Set-Property $settings 'HRHubUrl' $HRHubUrl
        Write-Note 'Keeping the key already on this PC.'
    }
    else {
        if (-not $PairingCode) {
            Write-Note 'This PC needs a pairing code. In HRHub, the SuperAdmin opens Attendance machine and clicks "Add an office PC";'
            Write-Note 'the code works once, for 30 minutes.'
            $PairingCode = Read-Host 'Pairing code'
        }
        if (-not $PairingCode) { throw 'No pairing code was given.' }
        & $exe pair --url $HRHubUrl --code $PairingCode --settings $settingsPath | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Pairing did not work (see above). Check the code (it works once, for 30 minutes), or create a new one in HRHub.' }
        $settings = Read-Settings
    }
    $outputText = "punches to HRHub at $HRHubUrl"
}

# The machine: what this PC already uses, then -MachineIp, then the package; else ask (empty = the agent searches).
if ($MachineIp) { Set-Property $settings 'MachineIp' $MachineIp.Trim() }
elseif (-not $settings.MachineIp -and $package -and $package.machineIp) { Set-Property $settings 'MachineIp' ([string]$package.machineIp) }
elseif (-not $settings.MachineIp) {
    $answer = Read-Host "The attendance machine's IP address (machine Menu > Comm), or Enter to let the agent look for it"
    if ($answer -and $answer.Trim()) {
        Set-Property $settings 'MachineIp' $answer.Trim()
        if ($MachinePort -le 0 -and -not $settings.MachinePort) {
            $port = Read-Host 'Its port (Enter for 5005)'
            if ($port -and $port.Trim()) {
                if (-not ($port.Trim() -match '^\d{1,5}$')) { throw 'The port is a number, for example 5005.' }
                $MachinePort = [int]$port.Trim()
            }
        }
    }
}
if ($MachinePort -gt 0) { Set-Property $settings 'MachinePort' $MachinePort }
elseif (-not $settings.MachinePort -and $package -and $package.machinePort) { Set-Property $settings 'MachinePort' ([int]$package.machinePort) }
elseif (-not $settings.MachinePort) { Set-Property $settings 'MachinePort' 5005 }
if (-not $settings.MachineNumber -or $PSBoundParameters.ContainsKey('MachineNumber')) { Set-Property $settings 'MachineNumber' $MachineNumber }
if ($null -eq $settings.MachinePassword -or $PSBoundParameters.ContainsKey('MachinePassword')) { Set-Property $settings 'MachinePassword' $MachinePassword }
if (-not $settings.MachineSerial -and $package -and $package.machineSerial) { Set-Property $settings 'MachineSerial' ([string]$package.machineSerial) }
if (-not $settings.PSObject.Properties['MachineIp']) { Set-Property $settings 'MachineIp' '' }
if ($FirstSyncFrom) { Set-Property $settings 'FirstSyncFrom' $FirstSyncFrom }

ConvertTo-Json -InputObject $settings -Depth 4 | Set-Content -Path $settingsPath -Encoding UTF8
$machineText = if ($settings.MachineIp) { "machine $($settings.MachineIp):$($settings.MachinePort)" } else { "machine: the agent looks for it on this PC's network" }
Write-Note "$settingsPath ($outputText; $machineText)."
Write-Note 'It is in your profile folder: other users of this PC cannot read it.'
if ($keyIsNew) {
    Write-Warn "NEW KEY: give HRHub's server the same key as HRHub:AttendanceMachine:ApiKey (environment variable HRHub__AttendanceMachine__ApiKey)."
    Write-Warn "It is the ApiKey in $settingsPath. Until the server has it, HRHub refuses the agent. Other PCs then pair with a code."
}

# ============================================================================================ 3. schedule
$minutes = 10
if ($Output -eq 'hrhub') { $minutes = 2 }
elseif ($EveryMinutes -gt 0) { $minutes = $EveryMinutes }
else {
    $kept = 0
    if ($previousOutput -eq $Output) { $kept = Get-TaskMinutes }
    if ($kept -gt 0) { $minutes = $kept }
    elseif ($package -and $package.everyMinutes) { $minutes = [int]$package.everyMinutes }
}

if (-not $NoSchedule) {
    Write-Step "Scheduling the agent (every $minutes minutes while you are signed in)"
    $user = "$env:USERDOMAIN\$env:USERNAME"
    $action = New-ScheduledTaskAction -Execute $exe -Argument 'poll' -WorkingDirectory $appDir
    $every = (New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes $minutes)).Repetition
    $atSignIn = New-ScheduledTaskTrigger -AtLogOn -User $user
    $atSignIn.Delay = 'PT1M'   # let the network come up first
    $atSignIn.Repetition = $every
    $fromNow = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1)
    $fromNow.Repetition = $every
    $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
    $options = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Hidden `
        -ExecutionTimeLimit (New-TimeSpan -Minutes 10) -MultipleInstances IgnoreNew
    Register-ScheduledTask -TaskName $TaskName -TaskPath $TaskPath -Action $action -Trigger @($atSignIn, $fromNow) -Principal $principal -Settings $options `
        -Description "Reads the attendance machine and delivers the new punches ($Output). Installed by Install-AttendanceAgent.ps1 of the Realtime Attendance Agent." -Force | Out-Null
    Write-Note "Task $TaskPath$TaskName registered for ${user}."

    # A PC that sleeps cannot read the machine; say so.
    try {
        $line = (powercfg /query SCHEME_CURRENT SUB_SLEEP STANDBYIDLE 2>$null | Select-String 'Current AC Power Setting Index') | Select-Object -First 1
        if ($line -and ($line.Line -match '0x([0-9a-fA-F]+)')) {
            $seconds = [Convert]::ToInt32($Matches[1], 16)
            if ($seconds -gt 0 -and $seconds -lt 3600) {
                Write-Warn "This PC goes to sleep after $([math]::Round($seconds / 60)) minute(s) without use, even when plugged in. While it sleeps it cannot read the machine."
                Write-Warn 'For a PC that always does, set Sleep to Never when plugged in (Settings > System > Power).'
            }
        }
    }
    catch { }
}

# ============================================================================================ 4. test
Write-Step 'Testing: reading the machine and checking the output (no punches are delivered)'
& $exe test --settings $settingsPath | Out-Host
if ($LASTEXITCODE -ne 0) { throw "The test failed (see above, or $agentHome\agent.log)." }
if (-not $NoSchedule) { Start-ScheduledTask -TaskName $TaskName -TaskPath $TaskPath }

Write-Step 'Done'
$when = if ($NoSchedule) { 'Whenever you run the agent,' } else { "Every $minutes minutes, while you are signed in," }
switch ($Output) {
    'csv' { Write-Note "$when this PC adds the new punches to $CsvPath." }
    'webhook' { Write-Note "$when this PC sends the new punches to $(([Uri]$WebhookUrl).GetLeftPart('Path'))." }
    'hrhub' { Write-Note 'This PC now sends the punches to HRHub whenever HRHub asks. HRHub lists it under Office PCs.' }
}
if ($Output -ne 'hrhub') { Write-Note 'Run the agent on one PC per machine: two PCs would each deliver every punch.' }
Write-Note "Log: $agentHome\agent.log"
Write-Note "Deliver now: & '$exe' sync | Out-Host"
