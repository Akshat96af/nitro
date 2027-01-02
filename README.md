<div align="center">

<img src="assets/hero.svg" width="100%" alt="Nitro, a dot-matrix PC optimizer for Windows 10 and 11: RAM cleaner, power modes and disk cleanup">

# Nitro: free PC optimizer for Windows 10 &amp; 11

**RAM cleaner &nbsp;·&nbsp; battery saver, silent &amp; performance power modes &nbsp;·&nbsp; safe disk cleanup &nbsp;·&nbsp; startup apps manager &nbsp;·&nbsp; live CPU, RAM &amp; temperature monitor**

A single 180 KB exe with no installer, ads, account or telemetry. It never goes online.

<a href="https://github.com/Akshat96af/nitro/releases/latest"><img src="https://img.shields.io/github/v/release/Akshat96af/nitro?style=for-the-badge&label=download&color=D71921&labelColor=000000" alt="Download the latest Nitro release"></a>
<img src="https://img.shields.io/badge/Windows-10%20%7C%2011-000000?style=for-the-badge&logo=windows&logoColor=white" alt="Windows 10 and 11">
<img src="https://img.shields.io/badge/C%23-.NET%20Framework%204-000000?style=for-the-badge&logo=dotnet&logoColor=white" alt="C# on .NET Framework 4">
<img src="https://img.shields.io/badge/license-MIT-000000?style=for-the-badge" alt="MIT license">
<a href="https://github.com/Akshat96af/nitro/stargazers"><img src="https://img.shields.io/github/stars/Akshat96af/nitro?style=for-the-badge&color=000000&labelColor=1C1C1C" alt="GitHub stars"></a>

[**Download**](https://github.com/Akshat96af/nitro/releases/latest) &nbsp;·&nbsp; [Features](#features) &nbsp;·&nbsp; [Screenshots](#screenshots) &nbsp;·&nbsp; [Build from source](#build-from-source)

</div>

<br>

<table>
<tr>
<td width="50%" align="center"><img src="assets/opening.gif" width="100%" alt="Nitro opening animation: the dot panels ignite and the readouts decode"><br><sub>THE OPENING: PANELS IGNITE, READOUTS DECODE</sub></td>
<td width="50%" align="center"><img src="assets/screens/main.png" width="100%" alt="Nitro home screen with power modes, Optimize, Clean Storage, Startup Apps and live CPU, RAM and temperature meters"><br><sub>HOME: MODE, STATUS LINE, JOBS, LIVE METERS</sub></td>
</tr>
</table>

Nitro is a lightweight, open-source Windows optimizer for laptops. It switches power modes in one click, frees RAM and pauses background apps before a game or heavy work, cleans junk files from your C: drive while leaving your own files alone, and lets you turn off the apps that slow down startup. The whole app is one black window styled like a dot-matrix display.

## Features

### Power modes: Battery saver, Silent, Performance

<img src="assets/modes.svg" width="100%" alt="Battery, Silent and Performance power mode pictograms in dot-matrix style">

| Mode | What it does |
|---|---|
| **Battery** | Longest battery: turbo off, CPU capped on battery, Energy Saver on, background paused. |
| **Silent** | Quiet: turbo off, cool CPU, background paused, so the fan winds down fast. |
| **Performance** | Game-ready: full turbo, all cores awake, background paused, memory freed. |

Each mode is a real Windows power plan (`Nitro - Battery`, `Nitro - Silent`, `Nitro - Performance`), so it keeps working after Nitro closes. Modes **never touch your screen-off, sleep, lid or brightness settings**: those are copied from the plan you were on. On HP laptops that support it, a mode also sets the fan profile (quiet or performance, or HP's Cool profile for Silent and Battery if you turn it on in Settings).

The display lights up in the colour of the mode you're in: yellow for Battery, green for Silent, red for Performance. If you're on a plan of your own, it stays white. Warnings like a hot CPU or the Delete button stay red in every mode.

### Optimize: free RAM and pause background apps

Press it before a game or a long compile:

- Cleans memory: trims RAM held by idle apps, clears the standby list (cached files), the modified page list, the system file cache and the registry cache, merges duplicate memory pages, and writes pending drive data to disk.
- Pauses background services until restart: Windows Search indexing, SysMain (app preloading), Windows telemetry and OEM helpers such as HP Analytics. They are stopped, never disabled, so a restart brings them back.
- Closes the tray apps you tick, plus any app you list in Settings (e.g. Chrome, Discord).

### Clean Storage: safe disk cleanup

Nitro scans first and lists every place biggest first. Untick what you want to keep; nothing is deleted until you press Delete. It looks at:

- Your temp files and Windows temp files (older than a day)
- Windows Update downloads, update logs and trace logs, DISM and setup logs
- Error reports, crash dumps and minidumps, thumbnail cache
- Browser caches for Chrome, Edge, Brave and Firefox. Only the cache goes: you stay signed in, and cookies, passwords and history are never touched. If a browser is open, it's skipped until you close it.
- Old Windows update versions (Windows' own component cleanup)

Downloads and the Recycle Bin are optional. They stay hidden until you press *Show optional*, are never ticked for you, and need a separate *Delete forever* confirmation.

### Startup apps manager

Lists the apps that open when Windows starts, with who makes them and whether they start for you or for everyone on the PC. Untick one and it stops opening at startup. Nitro uses the same switch as Task Manager's Startup tab, so nothing gets uninstalled and Task Manager shows the same state. Windows' own entries aren't listed, and changes apply the next time Windows starts.

### Live CPU, RAM and temperature monitor

<img src="assets/meters.svg" width="100%" alt="Live CPU usage, RAM usage and CPU temperature meters as dot-matrix readouts">

Three dot readouts sit under the jobs and update every second. They turn red when CPU or RAM passes 90% or the temperature passes 85 °C. Temperature can show in °F instead. The line under the mode name cycles live facts every 4 s (free RAM, CPU clock speed, free space on C:, battery, uptime, process count) and turns into a short step-by-step log while a job runs.

### Lightweight

- One 180 KB exe that opens in under half a second.
- Uses about 1% of one CPU core at rest, because it only redraws when something moves.
- Works from the keyboard (Tab, Enter, Esc). Animations can be turned off in Settings, and they're skipped when Windows *Animation effects* is off.

### Settings

Settings stays short:

- Animations on or off, and temperature in °C or °F.
- On HP laptops with fan profiles: use HP's Cool profile in Silent and Battery instead of Quiet.
- Open or clear the activity log, where every job writes what it did.
- Reset all settings to how Nitro ships. It takes two clicks, so a stray one changes nothing.

What Optimize and Clean Storage do is already set up and folded under *Additional settings*, for when you want to untick something, like a service you actually use.

## Screenshots

<table>
<tr>
<td align="center" width="33%"><img src="assets/screens/progress.png" alt="Nitro running Optimize with a dot-matrix progress bar and a live step log"><br><sub>OPTIMIZE RUNNING</sub></td>
<td align="center" width="33%"><img src="assets/screens/review.png" alt="Clean Storage review list sorted biggest first"><br><sub>CLEAN STORAGE</sub></td>
<td align="center" width="33%"><img src="assets/screens/optional.png" alt="Optional places Downloads and Recycle Bin, unticked by default"><br><sub>OPTIONAL PLACES</sub></td>
</tr>
<tr>
<td align="center"><img src="assets/screens/startup.png" alt="Startup apps manager: turn apps that open with Windows on or off"><br><sub>STARTUP APPS</sub></td>
<td align="center"><img src="assets/screens/settings.png" alt="Settings: animations, temperature unit, activity log, Additional settings and reset"><br><sub>SETTINGS</sub></td>
<td align="center"><img src="assets/screens/confirm.png" alt="Delete forever confirmation shown only for optional places"><br><sub>DELETE FOREVER CONFIRMATION</sub></td>
</tr>
<tr>
<td align="center"><img src="assets/screens/battery.png" alt="Nitro home screen in Battery mode, lit yellow"><br><sub>BATTERY MODE: YELLOW</sub></td>
<td align="center"><img src="assets/screens/silent.png" alt="Nitro home screen in Silent mode, lit green"><br><sub>SILENT MODE: GREEN</sub></td>
<td align="center"><img src="assets/icon.png" width="160" alt="Nitro app icon: a dot-matrix speed gauge"><br><sub>THE ICON: AN LED GAUGE</sub></td>
</tr>
</table>

## Download

1. Get **`Nitro.exe`** from the [latest release](https://github.com/Akshat96af/nitro/releases/latest).
2. Run it. Windows asks for administrator rights: Nitro needs them to switch power plans, pause services and clear system memory.
3. If SmartScreen says *Windows protected your PC*, click **More info → Run anyway**. The exe is not code-signed; if you'd rather not trust a binary, [build it yourself](#build-from-source) in one command.

**Requirements:** Windows 10 or 11, 64-bit, with .NET Framework 4.x (built into both). Desktops work too: battery facts and the fan profile are skipped where they don't apply.

Settings and the log live in `%APPDATA%\Nitro`.

## Build from source

You don't need Visual Studio, an SDK or NuGet. The C# compiler that ships with Windows is enough:

```powershell
git clone https://github.com/Akshat96af/nitro.git
cd nitro
.\build.cmd
```

`build.cmd` compiles `Nitro.cs` (one C# 5 file, WinForms with a custom-drawn UI) into `Nitro.exe` with the admin manifest and the icon.

## FAQ

**Is Nitro a CCleaner alternative?** For cleaning junk files, managing startup apps and freeing RAM, yes: it is free, open source and runs no background service. It clears browser caches but never cookies, passwords or history, and it doesn't touch the registry.

**Does it make games faster?** Performance mode keeps every core awake at full turbo and frees memory before you play, which helps on laptops that throttle or run low on RAM. It does not overclock anything.

**Will it break Windows?** Services are paused only until the next restart, power plans are ordinary Windows plans you can switch back from in Settings, and cleanup only touches caches, logs and temp files Windows recreates.

## License

[MIT](LICENSE) © 2027 Akshat96af

<div align="center"><br>

If Nitro made your laptop quieter or faster, a star helps other people find it.

</div>
