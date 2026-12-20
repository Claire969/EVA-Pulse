# EVA Pulse

**Network Monitoring Tools** — *Every network has a heartbeat.*
Powered by Clearcomputing.

EVA Pulse is a lightweight, vendor-independent Windows network monitor for event IT
technicians: it continuously probes the gateway, an Internet target and a DNS server and
shows one-glance diagnostics.

> **Status: V0.1 in development — Phase 6.1 (modular workspace, Access Point module) delivered for review.**
> Phase 6 automated validation accepted on Windows (447/447); manual GUI checks and deferred field tests remain.
> Phase 6.1 was written without a compiler: the next Windows build is its first compilation.

## Repository layout

```
EvaPulse.sln
global.json                   .NET 10 SDK pin (latest feature band)
Directory.Build.props         common build settings (nullable, warnings as errors, version)
Directory.Packages.props      central package versions
src/EvaPulse.Core/                      platform-independent models and logic
src/EvaPulse.Platform.Windows/          real Windows services and probes
src/EvaPulse.Presentation/              view models and display logic (no WPF; unit-tested)
src/EvaPulse.App/                       WPF application (EvaPulse.exe): window, chart, tray icon
src/EvaPulse.SmokeTest/                 command-line test on the real network
src/EvaPulse.NetConfig/                 elevated IPv4 helper (UAC, one change at a time)
tests/EvaPulse.Core.Tests/              logic tests (simulated probes, fake clock)
tests/EvaPulse.Platform.Windows.Tests/  Windows tests (loopback ICMP, fake DNS server, parsers)
tests/EvaPulse.Presentation.Tests/      view-model, mapping, chart decimation tests
tools/Test-BuildEnvironment.ps1
Build-EVA-Pulse.bat           one-click restore / build / test
Launch-EVA-Pulse.bat          starts the existing Release build (development convenience)
docs/ARCHITECTURE.md · docs/BUILD_ENVIRONMENT.md
```

## Build and test

Requirements and machine validation: see [docs/BUILD_ENVIRONMENT.md](docs/BUILD_ENVIRONMENT.md).

One click: double-click **`Build-EVA-Pulse.bat`** (restore, build, test; Release by default,
`Build-EVA-Pulse.bat Debug` for Debug). One test report per project is written to `TestResults\`.

Manually:

```powershell
dotnet test EvaPulse.sln -c Release
```

## Run the application

After `Build-EVA-Pulse.bat`, double-click **`Launch-EVA-Pulse.bat`**: it starts the existing Release build
(`src\EvaPulse.App\bin\Release\net10.0-windows\EvaPulse.exe`) without rebuilding or running the tests.
Or:

```powershell
dotnet run --project src\EvaPulse.App -c Release
```

Standard user, no admin rights. Closing the window keeps EVA Pulse running in the notification area
(heartbeat icon); right-click it > **Quit** to exit. Shortcuts: F5 Start, Shift+F5 Stop, Ctrl+, Settings.

### Module 02 — IP Configuration

Add one instance per network adapter from the MODULES toolbar (docked or detached into its own window). Each instance
shows the live link / DHCP state, an editable five-field draft (IPv4, mask, gateway, DNS 1, DNS 2) and its own ping.
Nothing is written to Windows without an explicit Apply (or Force Apply) in the Configuration Overlay and the
administrator prompt. Since r5.4.4 the DHCP switch, Simple / Advanced Apply, Return to DHCP and Restore previous open a
compact overlay beside the instance: the transition, only the values that change, short notices, an optional **Check**
(ARP, one ping, TCP 22/80/443/445/3389 on the adapter's own link — reachability only) and **Apply** (after a clear check)
or **Force Apply** (your explicit acknowledgement; it never bypasses validation, interface identity or the administrator
prompt). Escape or × cancels without writing. The change itself is made by `EvaPulse.NetConfig.exe` (copied next to `EvaPulse.exe`). IPv6 is never changed. Test it on a
spare interface first (see `docs/WINDOWS_VALIDATION.md` §14).

### Pulsator (heartbeat of one interface)

Add a Pulsator per interface from the MODULES toolbar. Nothing is sent before **Play**. Three probes, each editable in
the Advanced view (label, target as IPv4 address or host name — empty for automatic —, ICMP or a genuine DNS check
with its query name, timeout, cadence, opt-in alerts):
- **Gateway** — the gateway Windows uses for this interface (default 200 ms);
- **Upstream** — the first router that answers after the gateway, found by a short bounded discovery when monitoring
  starts (default 1 s; an *observed hop*, not a statement about your provider; *Rediscover upstream hop* in the More
  menu);
- **Internet** — 1.1.1.1 by default (500 ms).
Everything stays on the selected interface: when Windows would route elsewhere, nothing is sent and the reason is shown.
Alerts (off by default) show *Degraded* / *ALARM* / *Recovered* on the probe with **Acknowledge**; optional sound,
taskbar flash, lights shake and recovery notice (m3).

**Simple** is a tiny instrument: three breathing lights (gateway · upstream · Internet), the Internet latency and a
60-second lifeline. **Advanced** adds three compact rows (destination, current, jitter, loss — click a row for details
and settings) and the timeline: Latency / Jitter / Loss, 1 min to 1 h (memory keeps 15 min), ◀ ▶ − +, **Freeze /
Live** (freezing the view never pauses monitoring), with markers for pauses, sleep, network changes, failures and
recoveries.

Recording (m4.1): press **● Rec** on a Pulsator — it records at once with an automatic name. The red **● REC** time
shows it is recording; press it again (**■**) to stop and finalize. To choose a name or add the last 60 s still in
memory (pre-roll), use **Record options…** in the Pulsator menu. Record never starts monitoring (press Play for
that) and never restarts on its own after EVA Pulse is reopened. Recordings are stored only on this computer, in
`%LOCALAPPDATA%\Clearcomputing\EVA Pulse\Recordings` (nothing is created before your first recording); delete that
folder, with EVA Pulse closed, to remove them.

Recorded sessions (m5): **Recorded sessions…** (Pulsator menu or main menu) lists them, newest first, with search,
filters and sort. Select one to review it offline on the timeline (whole session, zoom, pan, per-probe figures for
the visible window, incidents). Rename, protect (a protected session cannot be deleted) or delete after
confirmation; a session still recording is read-only. **Export .evapulse…** saves a completed session to share it;
**Import .evapulse…** adds one as a new, *imported* session (a damaged or unknown file is refused and adds nothing).
**CSV…** writes four files (measurements, events, outages, gaps) for the whole session or the visible window, and
**PNG…** saves the visible timeline. Exports contain addresses, interface and network names: share them with care.
Sessions recorded by m4 are shown as they were stored; odd outage rows are labelled, never corrected.

Long events (m5.1): a session of any length opens on its whole duration (drawn as time buckets that keep the real
peaks and every failure); zoom (+ −), pan (◀ ▶) or **Last hour** to see single attempts — each view is read from the
database when you move. Figures are exact for the visible window or the whole session. **CSV…** writes one file (the
measurements); **Complete CSV archive…** writes one ZIP with measurements, events, outages and gaps; both work for any
length. A session file (.evapulse) holds up to 128 MB (about 16 h at the default rate); a longer session is refused with
the reason — use the CSV archive. Recordings are kept within 512 MB / 90 days / 500 sessions: **protect** an event's
session to keep it (see the known limit in the CHANGELOG for recordings longer than about 44 h). To try a long session
without waiting, start `EvaPulse.exe --recordings "D:\EVA test" --synthetic-session 72` once, then
`EvaPulse.exe --recordings "D:\EVA test"` (your normal recordings are not touched).

When the network cuts (m3.2): the lights turn red and the Pulsator says what it observed — **LINK DOWN**, **WI-FI
DISCONNECTED** or **ADAPTER UNAVAILABLE** with its duration. The timeline shows a red dotted rail on top and a red band
for the whole interruption (nothing is invented: the curves keep their gap, no fake loss or 0 ms). Red diamonds are
real failed pings. Pausing or stopping is never shown as an outage. Simple shows the three lights, the Internet latency
between two arcs and the last minute; Advanced opens larger so the graph has room.

Reading the timeline (m3.1): untick a probe at the left of its row to hide its curve (monitoring continues). The scale
stays readable — a rare spike is clipped and marked **▲** (hover for its real value); tick **Full range** to see
everything at once. Every failed attempt is a red mark (hover: time, probe, how many). Link, adapter, Wi-Fi (roam,
network, channel) and address / gateway / DNS changes are marked too, detected by the Pulsator's ~1 s read.
**Incidents (N)** lists what happened — times, duration, affected probes, the observed facts and a cautious "possibly"
(or "cause unknown"). The ⓘ next to the range explains when the period shows less (monitoring started later, or older
than the 15 min kept).

### Access point names (manufacturer database)

At first start EVA Pulse offers to download the official IEEE MAC-prefix listings (banner **Download** /
**Not now**; HTTPS GET of the public files only, nothing about your network is sent). They are stored in
`MacVendors` next to `EvaPulse.exe` (fallback `%LOCALAPPDATA%\Clearcomputing\EVA Pulse\MacVendors` when that
folder is read-only) and are not downloaded again. Access points are then named after their manufacturer
("Ruckus AP 01"); without the data: "Unknown AP 01". Manual maintenance remains possible:

```powershell
powershell -ExecutionPolicy Bypass -File tools\Update-MacVendors.ps1
```

(writes to `src\EvaPulse.App\MacVendors`, copied next to the executable at the next build; see the README there).

## Smoke test on the real network

```powershell
dotnet run --project src\EvaPulse.SmokeTest -c Release -- --list
dotnet run --project src\EvaPulse.SmokeTest -c Release -- --adapter "Wi-Fi" --seconds 60
dotnet run --project src\EvaPulse.SmokeTest -c Release -- --public-ip
dotnet run --project src\EvaPulse.SmokeTest -c Release -- --list --all          # include NDIS pseudo-interfaces
dotnet run --project src\EvaPulse.SmokeTest -c Release -- --adapter "Wi-Fi" --write-settings
```

Settings: `EvaPulse.settings.json` next to the executable (portable) or, if that folder is read-only,
`%APPDATA%\Clearcomputing\EVA Pulse\settings.json`. Human-readable JSON; see docs/ARCHITECTURE.md.

Read-only, no admin rights. Prints adapters, IP configuration, Wi-Fi details, live latencies with
the diagnosis, final statistics and the event log. Manual checklist: [docs/WINDOWS_VALIDATION.md](docs/WINDOWS_VALIDATION.md).

## Dependencies and licences

| Package | Used by | Licence |
|---|---|---|
| Microsoft.NET.Test.Sdk | tests | MIT |
| xunit | tests | Apache-2.0 |
| xunit.runner.visualstudio | tests | Apache-2.0 |

`EvaPulse.Core` has no external dependency. Approved for later phases:
CommunityToolkit.Mvvm (MIT), Microsoft.Extensions.DependencyInjection (MIT).
No commercial dependency, no telemetry, no cloud backend.

## License

EVA Pulse is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any
later version (`GPL-3.0-or-later`). It is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY;
without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See `LICENSE`.

Modules compiled into EVA Pulse or loaded into its process generally form a combined work with it, and are then
expected to be distributed under GPL-compatible terms; whether a given module is covered depends on how it is
actually integrated (this is not legal advice).
Third-party components, data and artwork: see `THIRD-PARTY-NOTICES.md`.

