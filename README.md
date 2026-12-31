<div align="center">

<img src="assets/hero.svg" width="100%" alt="Nitro, a dot-matrix PC optimizer for Windows 10 and 11: RAM cleaner, power modes and disk cleanup">

# Nitro: free PC optimizer for Windows 10 &amp; 11

**RAM cleaner &nbsp;·&nbsp; battery saver, silent &amp; performance power modes &nbsp;·&nbsp; safe disk cleanup &nbsp;·&nbsp; live CPU, RAM &amp; temperature monitor**

One 155 KB exe. No installer, no ads, no account, no telemetry, no internet access at all.

<a href="https://github.com/Akshat96af/nitro/releases/latest"><img src="https://img.shields.io/github/v/release/Akshat96af/nitro?style=for-the-badge&label=download&color=D71921&labelColor=000000" alt="Download the latest Nitro release"></a>
<img src="https://img.shields.io/badge/Windows-10%20%7C%2011-000000?style=for-the-badge&logo=windows&logoColor=white" alt="Windows 10 and 11">
<img src="https://img.shields.io/badge/C%23-.NET%20Framework%204-000000?style=for-the-badge&logo=dotnet&logoColor=white" alt="C# on .NET Framework 4">
<img src="https://img.shields.io/badge/license-MIT-000000?style=for-the-badge" alt="MIT license">
<a href="https://github.com/Akshat96af/nitro/stargazers"><img src="https://img.shields.io/github/stars/Akshat96af/nitro?style=for-the-badge&color=000000&labelColor=1C1C1C" alt="GitHub stars"></a>

[**Download**](https://github.com/Akshat96af/nitro/releases/latest) &nbsp;·&nbsp; [Features](#features) &nbsp;·&nbsp; [Screenshots](#screenshots) &nbsp;·&nbsp; [Safety](#safety) &nbsp;·&nbsp; [Build from source](#build-from-source)

</div>

<br>

<table>
<tr>
<td width="50%" align="center"><img src="assets/opening.gif" width="100%" alt="Nitro opening animation: the dot panels ignite and the readouts decode"><br><sub>THE OPENING: PANELS IGNITE, READOUTS DECODE</sub></td>
<td width="50%" align="center"><img src="assets/screens/main.png" width="100%" alt="Nitro home screen with power modes, Optimize, Clean Storage and live CPU, RAM and temperature meters"><br><sub>HOME: MODE, STATUS LINE, JOBS, LIVE METERS</sub></td>
</tr>
</table>

Nitro is a lightweight, open-source **Windows optimizer** for laptops. It switches **power modes** in one click, **frees RAM** and pauses background apps before a game or heavy work, and **cleans junk files** from your C: drive without ever going near your own files. Everything lives in one black window drawn as a dot-matrix display, with every value lit dot by dot.

## Features

### Power modes: Battery saver, Silent, Performance

<img src="assets/modes.svg" width="100%" alt="Battery, Silent and Performance power mode pictograms in dot-matrix style">

| Mode | What it does |
|---|---|
| **Battery** | Longest battery: turbo off, CPU capped on battery, Energy Saver on, background paused. |
| **Silent** | Quiet: turbo off, cool CPU, background paused, so the fan winds down fast. |
| **Performance** | Game-ready: full turbo, all cores awake, background paused, memory freed. |

Each mode is a real Windows power plan (`Nitro - Battery`, `Nitro - Silent`, `Nitro - Performance`), so it keeps working after Nitro closes. Modes **never touch your screen-off, sleep, lid or brightness settings**: those are copied from the plan you were on. On HP laptops that support it, a mode also sets the fan profile (quiet or performance).

### Optimize: free RAM and pause background apps

One click before a game, a render or a long compile:

- **Memory cleaner**: trims RAM held by idle apps, clears the standby list (cached files), modified page list, system file cache and registry cache, merges duplicate memory pages, and writes pending drive data to disk.
- **Pauses background services until restart**: Windows Search indexing, SysMain (app preloading), Windows telemetry and OEM helpers such as HP Analytics. They are stopped, never disabled; a restart brings them back.
- **Closes tray apps you choose**, plus any app you list in Settings (e.g. Chrome, Discord).

### Clean Storage: safe disk cleanup

Scans first, deletes nothing until you say so, and shows every place **biggest first** so you can untick anything:

- Your temp files and Windows temp files (older than a day)
- Windows Update downloads, update logs and trace logs, DISM and setup logs
- Error reports, crash dumps and minidumps, thumbnail cache
- Old Windows update versions (Windows' own component cleanup)

**Downloads and the Recycle Bin are optional places**: hidden until you press *Show optional*, never ticked for you, and deleted only after a separate *Delete forever* confirmation.

### Live CPU, RAM and temperature monitor

<img src="assets/meters.svg" width="100%" alt="Live CPU usage, RAM usage and CPU temperature meters as dot-matrix readouts">

Three dot readouts under the jobs, updated every second, red when CPU or RAM passes 90% or the temperature passes 85 °C. The line under the mode name cycles live facts every 4 s (free RAM, CPU clock speed, free space on C:, battery, uptime, process count) and turns into a short step-by-step log while a job runs.

### Built to stay out of the way

- **155 KB**, a single exe, starts in under half a second.
- About **1% of one CPU core** at rest: frames are timed to the display and stop when nothing moves.
- Keyboard friendly: Tab, Enter, Esc. Respects Windows *Animation effects*: turn them off and everything simply appears.

## Screenshots

<table>
<tr>
<td align="center" width="33%"><img src="assets/screens/progress.png" alt="Nitro running Optimize with a dot-matrix progress bar and a live step log"><br><sub>OPTIMIZE RUNNING</sub></td>
<td align="center" width="33%"><img src="assets/screens/review.png" alt="Clean Storage review list sorted biggest first"><br><sub>CLEAN STORAGE</sub></td>
<td align="center" width="33%"><img src="assets/screens/optional.png" alt="Optional places Downloads and Recycle Bin, unticked by default"><br><sub>OPTIONAL PLACES</sub></td>
</tr>
<tr>
<td align="center"><img src="assets/screens/confirm.png" alt="Delete forever confirmation shown only for optional places"><br><sub>DELETE FOREVER CONFIRMATION</sub></td>
<td align="center"><img src="assets/screens/settings.png" alt="Settings: choose which background apps and memory areas Nitro touches"><br><sub>SETTINGS</sub></td>
<td align="center"><img src="assets/icon.png" width="160" alt="Nitro app icon: a dot-matrix speed gauge"><br><sub>THE ICON: AN LED GAUGE</sub></td>
</tr>
</table>

## Download

1. Get **`Nitro.exe`** from the [latest release](https://github.com/Akshat96af/nitro/releases/latest).
2. Run it. Windows asks for administrator rights: Nitro needs them to switch power plans, pause services and clear system memory.
3. If SmartScreen says *Windows protected your PC*, click **More info → Run anyway**. The exe is not code-signed; if you'd rather not trust a binary, [build it yourself](#build-from-source) in one command.

**Requirements:** Windows 10 or 11, 64-bit, with .NET Framework 4.x (built into both). Developed and tested on Windows 11 (HP Pavilion 14, Intel i5-1035G1). Desktops work too: battery facts and the HP fan profile are skipped where they don't apply.

Settings and the log live in `%APPDATA%\Nitro`.

## Safety

Nitro is built around what it must **never** do. These rules are checked by its own self-test:

- Never deletes anything in **Downloads** unless you show optional places, tick it and confirm.
- Never deletes a file that appeared or changed after the scan, or one in use.
- Never follows junctions or symlinks out of a folder it cleans, and refuses drive roots and the Windows folder.
- Never closes Windows or antivirus processes.
- Never changes your screen-off, sleep, lid, battery or brightness settings.
- Never connects to the internet.

```powershell
.\Nitro.exe /selftest   # safety checks, results in %APPDATA%\Nitro\selftest.txt
.\Nitro.exe /scan       # sizes only, deletes nothing, results in %APPDATA%\Nitro\log.txt
```

## Build from source

No Visual Studio, no SDK, no NuGet. The C# compiler that ships with Windows is enough:

```powershell
git clone https://github.com/Akshat96af/nitro.git
cd nitro
.\build.cmd
```

`build.cmd` compiles `Nitro.cs` (one file, C# 5, WinForms, drawn entirely by hand) into `Nitro.exe` with the admin manifest and the icon.

## FAQ

**Is Nitro a CCleaner alternative?** For cleaning junk files and freeing RAM, yes: it is free, open source and runs no background service. It does not clean browser data or the registry.

**Does it make games faster?** Performance mode keeps every core awake at full turbo and frees memory before you play, which helps on laptops that throttle or run low on RAM. It does not overclock anything.

**Will it break Windows?** Services are paused only until the next restart, power plans are ordinary Windows plans you can switch back from in Settings, and cleanup only touches caches, logs and temp files Windows recreates.

## Credits

The memory areas Nitro cleans follow the defaults of [WinMemoryCleaner](https://github.com/IgorMundstein/WinMemoryCleaner) by Igor Mundstein.

## License

[MIT](LICENSE) © 2027 Akshat Joshi

<div align="center"><br>

If Nitro made your laptop quieter, cooler or faster, a **star** helps other people find it.

</div>
