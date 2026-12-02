# Realtime Attendance Agent

A small Windows program that reads the punches from a **Realtime biometric attendance machine** on your local network
and delivers the new ones to:

* a **CSV file** that Excel or payroll software can open;
* **any web address**, as JSON (your own app, n8n, Make, a script on a server);
* **HRHub**, an HR web app with an attendance-machine API.

It runs quietly on a PC that sits on the same network as the machine, every few minutes, and delivers each punch once.
It **only reads**: it never changes, clears or locks the machine.

> This project is not made by, affiliated with or endorsed by Realtime. It uses Realtime's own SBXPC library, which
> you download from Realtime (see [set-up step 1](#1-get-realtimes-library)). That library is **not** part of this
> repository.

```
 Attendance machine           A Windows PC on the same network                    Your output
 Realtime RS9n       ──LAN──► Realtime Attendance Agent (scheduled task)  ──────► CSV file
 192.168.10.201:5005  TCP     every 10 minutes: read all punches (read-only),     web address (JSON)
                              deliver the ones the output does not have yet       HRHub
```

## Contents

* [Machines](#machines)
* [Set-up](#set-up)
* [Outputs](#outputs): [CSV file](#csv-file), [web address (JSON)](#web-address-json), [HRHub](#hrhub)
* [Which punches are delivered](#which-punches-are-delivered)
* [When the machine's address changes](#when-the-machines-address-changes)
* [Commands](#commands) and [settings](#settings)
* [Security and privacy](#security-and-privacy)
* [Troubleshooting](#troubleshooting)
* [Building and testing](#building-and-testing)
* [Licence](#licence)

## Machines

* **Tested only with the Realtime RS9n** (firmware 2025.01.22) and `SBXPCDLL64.dll` version 3.16 from Realtime's Data
  Transfer Utility.
* Realtime's own software uses the same library for its other "SB2960" models (RS9W, RS850, RS910, T302, T304 and
  more), so they may work too, but nobody has tried them yet. If you try one, please open an issue and say how it went.
* The agent talks Realtime's SBXPC protocol over TCP. It does not talk the ZKTeco protocol (port 4370).

The agent needs a Windows 10 or 11 PC (64-bit) on the machine's network. The installed agent is self-contained, so the
PC needs no .NET. Building it needs the [.NET 10 SDK](https://dotnet.microsoft.com/download) (a later SDK works too).

## Set-up

### 1. Get Realtime's library

The agent reads the machine through three files of Realtime's free **Data Transfer Utility**:
`SBXPCDLL64.dll`, `SBPCCOMM64.dll` and `GEN_FONT64.dll`.

1. Download the Data Transfer Utility from Realtime's website, realtimebiometrics.com (Software > Realtime Data
   Transfer Utility). Take it only from Realtime, never from a "DLL download" website.
2. You do not need to install it. Unpack the MSI, which only extracts its files:

   ```powershell
   msiexec /a DataTransferUtility1.0.msi /qn TARGETDIR=C:\Temp\RealtimeDTU
   ```

3. Copy the three files from its `Dll` folder (`C:\Temp\RealtimeDTU\...\Dll`) into the [`sdk`](sdk) folder of this
   repository. Git ignores that folder, so Realtime's files are never committed.

The library is Realtime's software and stays under Realtime's terms. This project's licence does not cover it.

### 2. Find the machine's address

On the machine, **Menu > Comm** shows its IP address, port (Realtime's default is **5005**), machine number (usually 1)
and comm password (usually 0).

Best give the machine a fixed address: in your router, reserve its current address for the machine (often called "DHCP
reservation" or "address binding"). If the address changes anyway, the agent finds the machine by itself
([below](#when-the-machines-address-changes)).

### 3. Install the agent

On the PC that will run the agent, in a PowerShell window in the repository folder (no administrator rights needed):

```powershell
# Punches to a CSV file (default: Documents\Attendance\punches.csv)
powershell -ExecutionPolicy Bypass -File .\Install-AttendanceAgent.ps1 -Output csv -MachineIp 192.168.10.201

# Punches to a web address, with a secret header
powershell -ExecutionPolicy Bypass -File .\Install-AttendanceAgent.ps1 -Output webhook -WebhookUrl https://example.com/punches -WebhookHeader 'X-Api-Key: your-key'

# Punches to HRHub, with a pairing code from HRHub
powershell -ExecutionPolicy Bypass -File .\Install-AttendanceAgent.ps1 -Output hrhub -HRHubUrl https://hr.example.com -PairingCode 7K4Q-9MZP
```

Without parameters the installer asks for what it needs. It:

1. builds the agent and copies it, with Realtime's library, to `%LOCALAPPDATA%\RealtimeAttendanceAgent\app`;
2. writes `%LOCALAPPDATA%\RealtimeAttendanceAgent\settings.json`;
3. schedules it in your Windows account (task `\RealtimeAttendanceAgent\Realtime Attendance Agent`): every 10 minutes
   while you are signed in (`-EveryMinutes` to change; a locked screen is fine);
4. tests it: reads the machine and checks the output without delivering punches.

Then it starts the agent once, so the first punches arrive straight away. Run the installer again at any time to
update the agent or change a setting: it keeps what you do not change. `-Uninstall` removes the agent (a CSV file of
punches stays).

Other installer parameters: `-MachinePort`, `-MachineNumber`, `-MachinePassword`, `-CsvPath`, `-FirstSyncFrom
yyyy-MM-dd`, `-NoSchedule`, `-SdkFolder`. `Get-Help .\Install-AttendanceAgent.ps1 -Full` describes them all.

A PC that is asleep cannot read the machine: on the PC that runs the agent, set Sleep to Never when plugged in
(Settings > System > Power). The installer warns when the PC sleeps after a short time.

### More PCs without the .NET SDK

`Build-AgentPackage.ps1` makes a ready-made folder (and a .zip of it) next to the repository: the self-contained
agent, Realtime's library, the installer, `Install.cmd`, `Uninstall.cmd`, and a `package.json` with your defaults.
Copy it to a PC and double-click `Install.cmd`.

```powershell
powershell -ExecutionPolicy Bypass -File .\Build-AgentPackage.ps1 -Output csv -MachineIp 192.168.10.201
```

The folder holds no key and no header. It does hold Realtime's library (and your web address, if you use one): keep
it inside your organisation and never publish it.

With the CSV file or a web address, run the agent on **one PC per machine**: two PCs would each deliver every punch.
(HRHub coordinates several PCs itself.)

## Outputs

`Output` in the settings chooses one: `csv`, `webhook` or `hrhub`.

### CSV file

The agent adds each new punch as a line to the file (`CsvPath`). It only ever adds; it never rewrites or sorts the
file.

```csv
Machine,User,Date,Time,VerifyMode
RSS2025XXXXXXXX,101,2026-11-18,09:02:15,1
RSS2025XXXXXXXX,102,2026-11-18,18:31:40,407
```

| Column | Meaning |
|---|---|
| `Machine` | the machine's serial number (`MACHINE-<address>` if it reports none) |
| `User` | the user's number on the machine (the enrolment number) |
| `Date`, `Time` | the machine's clock, `yyyy-MM-dd` and `HH:mm:ss` |
| `VerifyMode` | the machine's verify mode code for the punch, passed on as the machine reports it |

* UTF-8, comma-separated, Windows line ends, a header line when the file is new.
* The default file is `Documents\Attendance\punches.csv` of the user who installed the agent. `CsvPath` may name any
  file, also on a network share; a relative path starts from the settings folder, and `%VARIABLES%` are expanded.
* **Excel locks a file it has open.** While it does, the agent cannot add to it: the run logs that and the next run
  adds the punches. To look at the punches while the agent runs, open a copy, or use Excel's *Data > From Text/CSV*
  (which does not lock the file). Do not save the file from Excel: Excel may change the date format.
* If your Excel expects semicolons, import the file with *Data > From Text/CSV* instead of double-clicking it.
* Move or rename the file whenever you like (at the end of a month, say): the agent starts a new one with the punches
  that come after.

### Web address (JSON)

The agent posts the new punches to `WebhookUrl`, at most 1,000 per request:

```http
POST https://example.com/punches
Content-Type: application/json; charset=utf-8
User-Agent: RealtimeAttendanceAgent/1.0
X-Api-Key: your-key

{
  "machineSerial": "RSS2025XXXXXXXX",
  "agentName": "Realtime Attendance Agent 1.0 on OFFICE-PC",
  "punches": [
    { "machineUserId": "101", "time": "2026-11-18T09:02:15", "verifyMode": 1 },
    { "machineUserId": "102", "time": "2026-11-18T18:31:40", "verifyMode": 407 }
  ]
}
```

* `time` is the machine's clock, without a time zone.
* **Answer with any 2xx** status once you have stored the punches. The body of your answer does not matter.
* **408, 429, 5xx and network failures** are tried again after 30 seconds and after 90 seconds; then the run fails and
  the next run sends the punches again. **Any other answer** (400, 401, 404, ...) fails the run at once; the log
  shows your answer's first 200 characters.
* **Make your receiver ignore duplicates.** The agent sends each punch once, but a punch can arrive twice if your
  receiver stored it and then failed to answer, or after `sync --from`. The key of a punch is
  `machineSerial` + `machineUserId` + `time`.
* **Test request:** `test` (and the installer) post `"test": true` with no punches. Answer it with 2xx too.
* **Headers:** `WebhookHeaders` (installer: `-WebhookHeader 'Name: value'`) go with every request, for an API key or
  `Authorization: Bearer ...`. The agent never writes their values to its log.
* **https://** is required, except on the local network: `http://` is allowed for localhost, private addresses
  (10.x, 172.16-31.x, 192.168.x) and local names (`http://n8n:5678`, `*.local`, `*.lan`, `*.internal`,
  `*.home.arpa`).
* The agent posts only when there are new punches (plus the test request).
* With **n8n**: a *Webhook* node, method POST, *Respond: Immediately* (or *When last node finishes* so a failure is
  retried), then for example *Split Out* on `punches`. Its *Header Auth* credential matches `-WebhookHeader`.

### HRHub

For an HRHub server with the attendance-machine API (HRHub's *Attendance machine* page):

* The installer pairs the PC with a one-time **pairing code** that HRHub's SuperAdmin creates (*Attendance machine >
  Add an office PC*); HRHub hands over the agent key, which goes into `settings.json`. `-NewKey` instead creates a new
  key on the first PC, for a server that has none yet (give the server the same key as
  `HRHub:AttendanceMachine:ApiKey`).
* The agent checks in with HRHub every 2 minutes (`poll`), and HRHub tells one PC at a time when to send the punches
  (on its own schedule, or when someone clicks *Refresh from machine*). Several PCs may run the agent for one HRHub.
* HRHub keeps each punch once and says which punches it has, so the agent's own record of delivered punches is not
  used with HRHub.

The calls it makes: `GET /api/attendance-machine/refresh-request` (check-in), `GET /api/attendance-machine/last-punch`,
`POST /api/attendance-machine/punches`, `POST /api/attendance-machine/refresh-request/{id}/complete` and
`POST /api/attendance-machine/pair`, all with the key in the `X-HRHub-Key` header (except pairing).

## Which punches are delivered

The machine keeps every punch, and the agent reads them all each time (about a second for 10,000 punches). For the CSV
file and the web address, the agent remembers in `agent-state.json` (next to the settings) which punches it delivered:

* **Each punch once.** A punch is new when it is later than the newest punch delivered, or within the 3 days before
  that one and not delivered yet. So a punch the machine stores late, or one made after its clock was set back (by up
  to 3 days), still arrives, and nothing arrives twice.
* **The first delivery** starts with the punches of `FirstSyncFrom` (installer: `-FirstSyncFrom yyyy-MM-dd`; default
  the 1st of the previous month). For every punch the machine holds, set an early date.
* **Another file, address or machine** starts afresh from `FirstSyncFrom`.
* **`sync --from yyyy-MM-dd`** delivers every punch from that date again, also those delivered before (for example
  into a new, empty file).
* **A machine clock set ahead:** punches dated more than a day after the PC's clock are not delivered, and the log says
  to check the machine's date and time. Once the clock is right, the next punches arrive as usual. Punches stored with
  the wrong date keep that date on the machine.
* If a delivery fails, nothing of it counts as delivered, and the next run tries again. Large deliveries go in
  batches, and each batch that arrived counts.

## When the machine's address changes

A router usually hands the machine its address (DHCP) and may hand it another one after a power cut. The agent copes:

* Before reading, it checks within 3 seconds that something answers at the saved address and port.
* If nothing does (or no address is saved yet), it **looks for the machine on the PC's own network**: every address of
  an ordinary network (on a larger network, the block of 254 around the PC and the one around the saved address), on
  the machine's port and on Realtime's default port 5005. One connection attempt per address, closed at once, 128 at
  a time: about 5 seconds.
* Each device that answers is asked for its **serial number** (read-only). The machine is the one with the serial
  number the agent saved the first time it read it (`MachineSerial`). Another machine is never taken, nor a device
  without a serial number. Before a serial number is saved, the agent takes a machine only when it is the only one
  that answers.
* It saves the new address in `settings.json` (only `MachineIp`, `MachinePort` and `MachineSerial` change) and logs
  "Found the attendance machine ... (it was at ...)".
* A search that finds nothing is not repeated for 30 minutes, so a laptop away from the office does not keep searching
  another network.

The search is a safety net: a reserved address for the machine is still the better fix.

## Commands

The installed program is `%LOCALAPPDATA%\RealtimeAttendanceAgent\app\RealtimeAttendanceAgent.exe`. It has no window:
from PowerShell, pipe it so the prompt waits for it, for example `& $exe test | Out-Host`.

| Command | What it does |
|---|---|
| `poll` | The scheduled run. CSV and web address: deliver the new punches (one log line when there were any; a failure is logged at most once an hour). HRHub: check in, and send the punches when HRHub asks. |
| `sync` | Read the machine and deliver the new punches now, logging every step. The default command. |
| `sync --from 2026-11-01` | Deliver every punch from that date on, also those delivered before. |
| `test` | Read the machine and check the output; says how many punches the next `sync` delivers. Delivers no punches. |
| `pair --url URL --code CODE` | HRHub: pair this PC with a code and write its settings. |
| `help`, `version` | Usage, version. |

Options: `--settings PATH` (another settings file; the log and state go next to it), `--name NAME` (HRHub: the PC's
name as HRHub shows it). Exit code 0 = done, 1 = failed, 2 = bad settings or arguments. The log is `agent.log` next to
the settings (about 1 MB, then `agent.old.log`).

## Settings

`%LOCALAPPDATA%\RealtimeAttendanceAgent\settings.json`, written by the installer. You may edit it by hand (comments and
trailing commas are allowed); the agent checks it on every run.

```json
{
  "Output": "webhook",
  "WebhookUrl": "https://example.com/punches",
  "WebhookHeaders": { "X-Api-Key": "your-key" },
  "MachineIp": "192.168.10.201",
  "MachinePort": 5005,
  "MachineNumber": 1,
  "MachinePassword": 0,
  "FirstSyncFrom": "2026-11-01"
}
```

| Setting | Meaning |
|---|---|
| `Output` | `csv`, `webhook` or `hrhub`. When missing: `hrhub` with an `HRHubUrl`, `webhook` with a `WebhookUrl`, else `csv`. |
| `CsvPath` | csv: the file. Default `punches.csv` next to the settings (the installer sets `Documents\Attendance\punches.csv`). |
| `WebhookUrl` | webhook: the address that receives the punches. |
| `WebhookHeaders` | webhook: headers sent with every request, as `{ "Name": "value" }`. Secret. |
| `HRHubUrl`, `ApiKey` | hrhub: HRHub's address and the agent key (from pairing). The key is secret. |
| `MachineIp` | The machine's address. Empty: the agent looks for it on the PC's network. |
| `MachinePort` | The machine's port (Menu > Comm). Default 5005. |
| `MachineNumber` | The machine number (Menu > Comm). Default 1. |
| `MachinePassword` | The comm password (Menu > Comm). Default 0. |
| `MachineSerial` | Saved by the agent: how it recognises the machine at a new address. |
| `FirstSyncFrom` | The first delivery starts with this date (`yyyy-MM-dd`). Default: the 1st of the previous month. |

## Security and privacy

* **Read-only.** The agent declares only the library functions that connect, read the serial number and read punches.
  Nothing that changes the machine (settings, users, deleting or clearing punches, enabling or disabling it) is even
  declared, so the agent cannot do it. Unlike Realtime's own software, it does not lock the keypad while reading or
  mark punches as read.
* **Secrets stay in your profile.** `settings.json` (with any key or header) is in the Windows profile of the person who
  installed the agent, which other users of the PC cannot read. The log never shows key or header values, and a web
  address appears in it without its query (which may hold a token).
* **Punches are personal data.** The CSV file, the log and your receiver hold people's user numbers and times: keep
  them where only the right people can read them.
* **Network search.** When it looks for the machine, the agent only opens and closes TCP connections on the PC's own
  network, on the machine's ports, and asks devices that answer for their serial number.
* The package from `Build-AgentPackage.ps1` holds Realtime's library: never publish it.

## Troubleshooting

| What you see in the log | What to do |
|---|---|
| `Cannot connect ... ERR_NON_CARRYOUT ... did not find it` | The machine did not answer at its address, and the agent did not find it on the PC's network: check that it is on and plugged in, its **port** (Menu > Comm; it may have been changed from 5005), machine number and comm password, that its menu is closed, and that the PC is on the same network. |
| `ERR_MULTIUSER` | Another program (Realtime's software, another agent) is connected to the machine. The next run tries again. |
| `Realtime's SBXPC library is missing next to the agent` | Copy the three files into `sdk` and run the installer again (set-up step 1). |
| `... is not the 64-bit library` | Take `SBXPCDLL64.dll` (not `SBXPCDLL.dll`) from the Data Transfer Utility's `Dll` folder. |
| `A search of this PC's network ... found no attendance machine` | The PC is not on the machine's network (a laptop away?) or the machine is off. The agent searches again after 30 minutes. |
| `Other devices answered as an attendance machine ... none is ...` | Another Realtime machine answers, not the one this agent reads. To switch to it, run the installer again with its `-MachineIp`. |
| `Could not add ... punch(es) to ...csv` | The file is open in Excel (or another program): close it. The next run adds the punches. |
| `... did not accept the punches: HTTP 4xx ...` | Your receiver refused the request: check the address and the headers (its answer follows in the log). |
| `... dated more than a day after this PC's clock` | Set the machine's date and time (Menu > Date/Time), or the PC's. |
| `This PC does not know where the attendance machine is` | Run the installer again with `-MachineIp`. |
| `HRHub refused the agent's key` | Pair the PC again with a new code (`-PairingCode`). |

## Building and testing

```powershell
dotnet build RealtimeAttendanceAgent.sln -c Release    # 0 warnings
dotnet test RealtimeAttendanceAgent.sln
```

The tests do not need Realtime's library or a machine: they cover the network search, the settings, which punches are
delivered, the CSV file and the web address. The code is in [`src/RealtimeAttendanceAgent`](src/RealtimeAttendanceAgent):
`Sbxpc.cs` (the read-only interop), `MachineReader.cs` and `MachineNetwork.cs` (reading and finding the machine),
`Outputs/` (CSV, web address, HRHub, and `PunchDelivery.cs`).

Issues and pull requests are welcome, especially reports from other Realtime models.

## Licence

[MIT](LICENSE), copyright (c) 2026 ckjha. Realtime's SBXPC library is Realtime's software: it is not part of this
project and not covered by its licence.
