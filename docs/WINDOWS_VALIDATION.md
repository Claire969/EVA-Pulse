# EVA Pulse — Manual Windows validation checklist (V0.1 Phases 4–6.1 final)

Automated tests cover the logic and the probes on loopback. This checklist covers what only a real
Windows machine on a real network can prove. Record the result (✔ / ✘ / n/a) and a note for each line.

**Tester:** ______  **Date:** ______  **Windows:** edition / version / build ______  **Machine:** ______

## 0. Build

| # | Check | Expected | Result |
|---|---|---|---|
| 0.1 | `Build-EVA-Pulse.bat` | Green SUCCESS banner, all tests passed (Core + Platform + Presentation) | |
| 0.2 | Run as a **standard user** (not elevated) | Everything below works without admin rights | |

## 1. Adapters and IP configuration — `EvaPulse.SmokeTest --list`

| # | Check | Expected | Result |
|---|---|---|---|
| 1.1 | Ethernet and Wi-Fi adapters listed | Name, description, kind, Up/Down, MAC, link speed | |
| 1.2 | Loopback / tunnels / NDIS filter pseudo-interfaces | Not listed (`--list --all` shows everything) | |
| 1.3 | Default route | The adapter Windows uses for Internet is marked "default route" | |
| 1.4 | `--adapter "<name>"` IPv4 | Address and subnet mask match `ipconfig /all` | |
| 1.5 | IPv6 | Global and link-local addresses shown, link-local labelled | |
| 1.6 | Gateway, DNS, DHCP | Match `ipconfig /all` (DHCP server shown when Windows reports it) | |
| 1.7 | APIPA (unplug DHCP) | 169.254.x.x labelled "self-assigned" | |

## 2. Real probes — `EvaPulse.SmokeTest --seconds 60`

| # | Check | Expected | Result |
|---|---|---|---|
| 2.1 | Gateway, Internet, DNS | Latencies every second, "Network operational" | |
| 2.2 | Compare with `ping -t <gateway>` | Similar latency (EVA Pulse has 1 ms resolution: "<1 ms") | |
| 2.3 | Ethernet + Wi-Fi both connected, select **Wi-Fi** | Probes leave through Wi-Fi (check with Resource Monitor / Wireshark on Wi-Fi) | |
| 2.4 | Same, select **Ethernet** | Probes leave through Ethernet | |
| 2.5 | Firewall blocking outbound ICMP (test rule) | Gateway/Internet "not responding" or "ICMP may be filtered"; never success | |
| 2.6 | DNS override to an address with no DNS server (Settings, later UI) or a blocked UDP 53 | "DNS failure detected: the server does not respond" | |
| 2.7 | DNS server answering SERVFAIL (lab) | "DNS failure detected: …does not resolve…", server counted as responding | |
| 2.8 | Large DNS answer (lab server forcing TC) | Resolved over TCP (DnsUsedTcp) | |
| 2.9 | Final statistics | Sent ≈ seconds × 5 (200 ms); local errors 0 on a healthy network | |

## 3. Disconnection, reconnection, configuration change

| # | Check | Expected | Result |
|---|---|---|---|
| 3.1 | Unplug cable / turn Wi-Fi off during monitoring | "Network disconnected" once; probes paused; **no** packet loss counted | |
| 3.2 | Reconnect | "Network reconnected"; new contexts; statistics restart | |
| 3.3 | Roam / change DHCP lease / change DNS in adapter settings | "Network configuration changed"; only affected probes restart | |
| 3.4 | Disable the selected adapter in Windows | Disconnected state, no crash | |

## 4. Sleep and resume

| # | Check | Expected | Result |
|---|---|---|---|
| 4.1 | Sleep (Start > Power > Sleep) during monitoring, resume after ≥ 1 min | "Windows is going to sleep", then "Windows resumed from sleep — probes restarted" | |
| 4.2 | After resume | No packet loss counted for the sleep period | |
| 4.3 | Modern Standby laptop (screen off only) | Record what happens (notification may not be sent) | |
| 4.4 | Does the monotonic clock advance during sleep? | Note whether a "Monitoring was paused" gap also appears | |
| 4.5 | Hibernate (if enabled) | Same as 4.1 | |

## 5. Wi-Fi information (Wi-Fi adapter selected)

| # | Check | Expected | Result |
|---|---|---|---|
| 5.1 | SSID, BSSID | Match `netsh wlan show interfaces` | |
| 5.2 | Signal %, RSSI | Signal matches netsh; RSSI "measured" or explicitly "(estimated)" | |
| 5.3 | Channel, band, frequency | Match netsh; 6 GHz shown as 6 GHz (not 2.4) | |
| 5.4 | Standard | Wi-Fi 5 / 6 / 6E / 7 matches the radio type in netsh | |
| 5.5 | TX / RX rates | Match netsh "Receive rate / Transmit rate" | |
| 5.6 | Location **off** (Settings > Privacy & security > Location) | Explanation shown, no crash, no invented SSID | |
| 5.7 | WLAN AutoConfig service stopped | "WLAN service not running", no crash | |

## 6. Public IP (opt-in) — `EvaPulse.SmokeTest --public-ip`

| # | Check | Expected | Result |
|---|---|---|---|
| 6.1 | Default settings | No public IP request at all (disabled by default) | |
| 6.2 | `--public-ip` | Address matches a browser "what is my IP"; binding note displayed | |
| 6.3 | Offline | "Public IP lookup failed", no crash, monitoring unaffected | |

## 7. Resources

| # | Check | Expected | Result |
|---|---|---|---|
| 7.1 | 15 min monitoring | Memory stable (Task Manager), CPU < 1–2 % | |
| 7.2 | Ctrl+C during monitoring | Clean stop, event log printed, process exits | |
| 7.3 | Read-only | No change in adapter settings, firewall, routes, location settings | |

## Deferred from Phase 4 (still open)

| # | Check | Status |
|---|---|---|
| D.1 | Ethernet probes (2.4) | Deferred: no cable during the Phase 4 test |
| D.2 | Ethernet + Wi-Fi connected at the same time, binding per adapter (2.3, 2.4) | Deferred |
| D.3 | Final counters after a disconnect/reconnect test (3.1, 3.2) | Pending |

## 8. Settings (Phase 5) — `EvaPulse.SmokeTest`

| # | Check | Expected | Result |
|---|---|---|---|
| 8.1 | First run, EvaPulse folder writable | "Settings / Status NotFound", file path next to the exe, no file created | |
| 8.2 | `--adapter "Wi-Fi" --seconds 5 --write-settings` | "Settings saved to …EvaPulse.settings.json"; file is readable JSON, `schemaVersion` 1 | |
| 8.3 | Run again without `--adapter` | "Monitoring Wi-Fi (saved choice)" | |
| 8.4 | Edit the file: `"icmpMs": 250` | Warning line, 200 ms used, monitoring runs | |
| 8.5 | Edit the file: break the JSON | "damaged" message, defaults used, file unchanged; after `--write-settings` a `.corrupt-…` copy exists | |
| 8.6 | Edit `"schemaVersion": 99` | "newer EVA Pulse" message; `--write-settings` refused; file unchanged | |
| 8.7 | Disable / remove the saved adapter | "The saved adapter … is not present … your saved choice is kept" | |
| 8.8 | Copy EvaPulse to a read-only folder (or set the folder read-only) | Settings in AppData (fresh folder) or "read-only … this session only" (existing portable file) | |
| 8.9 | Save twice | `.bak` contains the previous version; no `.tmp-` file left | |
| 8.10 | `Build-EVA-Pulse.bat` | Two reports: `TestResults\EvaPulse.Core.Tests.trx` and `TestResults\EvaPulse.Platform.Windows.Tests.trx` | |

## 9. Graphical interface (Phase 6) — `dotnet run --project src\EvaPulse.App -c Release`

Launch as a standard user. Take a screenshot of the main window while monitoring for the report.

| # | Check | Expected | Result |
|---|---|---|---|
| 9.0 | Start the app | Splash (EVA PULSE, Network Monitoring Tools) appears at once and disappears as soon as the window is shown — no extra wait | |
| 9.0b | Explorer, taskbar, Alt+Tab, window title bar | `EvaPulse.exe` and the window show the glossy EVA Pulse icon, sharp at 100 / 125 / 150 / 200 % | |
| 9.1 | Start the app | Dark window "EVA Pulse — Network Monitoring Tools", heartbeat logo, "Monitoring stopped", grey tray heartbeat, no admin prompt | |
| 9.2 | Start the app a second time | "EVA Pulse is already running" message; still one tray icon | |
| 9.3 | Adapter selector | Wi-Fi / Ethernet listed; "Show all interfaces" adds virtual / tunnel ones | |
| 9.4 | Start (button or F5) | Cards show "Collecting data" (cyan) then "Responding" with ms values; banner never green before results | |
| 9.5 | Wi-Fi section | SSID, BSSID, signal, channel, band… ; estimated values carry a badge; with Location off: grey "—" and an explanation | |
| 9.6 | IP section | IPv4, mask, gateway, DNS, DHCP; Public IP "Off" by default | |
| 9.7 | Chart | Three coloured lines scroll; ms scale and labels; history 30 s / 1 / 5 / 15 min changes the window; toggles hide series | |
| 9.8 | Timeout on the chart (block the Internet target or unplug the WAN) | Red marks at the top, line broken, no drop to 0 ms; card shows "Timeout" | |
| 9.9 | Disconnect Wi-Fi | Header "Wi-Fi: disconnected" in red, figures grey with "Previous connection — as of HH:mm:ss", tray red; reconnect → new context (dashed line on chart) | |
| 9.10 | Stop (button or Shift+F5) | "Monitoring stopped", chart frozen, figures grey "Monitoring stopped — as of …", tray grey | |
| 9.11 | Settings: ICMP 500 ms, Apply | Monitoring restarts, chart spacing changes, value saved in the JSON file | |
| 9.12 | Settings: timeout "abc", Apply | Error list, dialog stays open, nothing saved | |
| 9.13 | Set `"schemaVersion": 99` in the file, restart, change a setting | Warning bar at start; Apply asks "Overwrite it…?"; No keeps the file, Yes overwrites it | |
| 9.14 | Saved adapter missing (disable it, restart) | Warning bar "The saved adapter … is not present…"; another adapter monitored; saved choice unchanged in the file | |
| 9.15 | Enable public IP in Settings | Public IP shown after Start; "Refresh public IP" button works | |
| 9.16 | Event log | Newest first; start / stop / disconnection entries; repeats grouped "×N" | |
| 9.17 | Keyboard only | Tab reaches every control with a visible focus; Alt+S / Alt+T / Alt+G / Ctrl+, work | |
| 9.18 | 150 % / 200 % scaling, and moving to a monitor with another scaling | Text and chart sharp, nothing cut | |
| 9.19 | Leave running 30 min with 100 ms ICMP | UI fluid; memory (Task Manager) stable after the first 15 min | |

## 10. Notification-area icon (Phase 6)

| # | Check | Expected | Result |
|---|---|---|---|
| 10.1 | Icons | Round pack icons: grey stopped / collecting, cyan operational, amber degraded, red problem; sharp at 100 / 125 / 150 / 200 %; readable on light and dark taskbar | |
| 10.2 | Hover while monitoring | Tooltip: diagnosis, adapter + Wi-Fi summary, IP, GW and NET latency / loss (≤ 127 characters) | |
| 10.3 | Hover while stopped | Diagnosis "stopped", no latency lines | |
| 10.4 | Close the window (X) | Window hidden, monitoring continues, balloon once per session | |
| 10.5 | Double-click the icon | Window comes back to the front | |
| 10.6 | Right-click > Copy IP address | Local IPv4 in the clipboard; item disabled when there is no IP | |
| 10.7 | Right-click > Stop / Start monitoring | Matches the window state | |
| 10.8 | Right-click > Quit | Icon disappears at once; `EvaPulse.exe` no longer in Task Manager after a few seconds | |
| 10.9 | Minimize | Taskbar button kept (minimize does not hide to tray) | |

## 11. Workspace and Module 01 — Access Point (Phase 6.1)

Before: `tools\Update-MacVendors.ps1` (green OK lines), then `Build-EVA-Pulse.bat`, then
`dotnet run --project src\EvaPulse.App -c Release`. Wi-Fi adapter monitored. Screenshots welcome.

| # | Check | Expected | Result |
|---|---|---|---|
| 11.1 | First start | Workspace with three zones; Access Point module in the Left zone, signal bar; Right and Bottom show "drop a module here"; event log has "Manufacturer database: N prefixes" | |
| 11.2 | Identity | Automatic name "<Brand> AP 01" matching the AP manufacturer; BSSID identical to `netsh wlan show interfaces`; SSID, quality %, RSSI, band / channel correct | |
| 11.3 | Without `MacVendors` files (rename the folder next to EvaPulse.exe) | "Unknown AP 01", note "database not installed"; restore the folder and restart: name becomes "<Brand> AP 0N" once | |
| 11.4 | Rename (✎ or ⋯ > Rename), Enter | Alias shown, "(auto: …)" below, BSSID unchanged; Esc cancels; restart: alias kept | |
| 11.5 | ⋯ > Restore automatic name | Automatic name back; restart: still automatic | |
| 11.6 | Drag the ⠿ handle to Right, then Bottom | Zone highlighted while dragging; module moves; monitoring (if running) not restarted (no new context in the event log) | |
| 11.7 | ⋯ > Move to Left / Right / Bottom (keyboard: Tab to ⋯, Enter, arrows) | Same as drag and drop; current zone item disabled | |
| 11.8 | Drag both splitters, and with keyboard focus use arrow keys | Zones resize, adjacent zone adapts, no zone below its minimum; restart: sizes kept | |
| 11.9 | Reset layout | Module back Left, bar, sound off, default sizes | |
| 11.10 | ⋯ > Signal gauge / Signal bar | Both show the same % value and colour; needle / bar move smoothly | |
| 11.11 | Walk away from the AP (or shield the laptop) | Colour green ≥ 70 %, amber 40–69 %, red < 40 %; values follow | |
| 11.12 | Refresh cadence: watch "Updated" and the % for 60 s | "Updated" ticks every second; note how often Windows actually changes the % (driver dependent) | |
| 11.13 | Narrow / short zone (shrink window to minimum, module in Bottom) | Details hidden, AP name and % still readable, no clipped text, scroll if needed | |
| 11.14 | 125 / 150 / 200 % scaling | Gauge, bar and text sharp and correctly sized | |
| 11.15 | Roam between two APs of the same SSID (walk, or disable one AP / radio) | Notification "AP change: A → B" for ~5 s, counter +1, "last" time set, event-log line | |
| 11.16 | Disconnect Wi-Fi, reconnect to the same AP | No AP change counted; reconnect to another AP: "Reconnected to another AP" counted | |
| 11.17 | Location services off (Wi-Fi details hidden) | Explanation shown, no false disconnection or AP change | |
| 11.18 | ⋯ > Sound on AP change, then roam | System sound once per AP change; off by default | |
| 11.19 | Classic view check box | Phase 6 dashboard shown (adapter selector, cards, chart, log); unchecked: workspace back | |
| 11.20 | Settings > change ICMP interval > Apply | Workspace layout and AP names kept in the file | |
| 11.21 | `EvaPulse.settings.json` | Sections "workspace" and "accessPoints" present and readable; monitoring fields unchanged by layout changes | |

## 12. Phase 6.1 refinement — toolbar, compact module, read cycle, AP history

| # | Check | Expected | Result |
|---|---|---|---|
| 12.1 | `powershell -ExecutionPolicy Bypass -File tools\Update-MacVendors.ps1` (no arguments, Windows PowerShell 5.1) | Files written to `src\EvaPulse.App\MacVendors`, no Join-Path error | |
| 12.2 | Same with `-Destination C:\Temp\mv` | Files written there | |
| 12.3 | Header at 1280 px and at the minimum window width | MODULES tile, Classic view, Start / Stop / Settings / Quit all visible; the title trims first | |
| 12.4 | Access Point tile while the module is shown | Greyed; tooltip "already in the workspace" | |
| 12.5 | ✕ on the module | Module gone, tile active again, monitoring still running (status unchanged, no new context in the log) | |
| 12.6 | Click the tile / Tab to it + Enter | Module back in its last zone | |
| 12.7 | Hide, then drag the tile into the Bottom zone | All zones appear as drop targets while dragging; module placed in Bottom | |
| 12.8 | Normal use with the module in one zone | The other zones are collapsed; the module uses its natural height at the top | |
| 12.9 | Restart after hide / move / resize | Same state restored; Reset layout brings back the default (Left, bar, sound off, 2 s) | |
| 12.10 | Module layout | SSID top, alias large, % and dBm readable, band / channel and AP changes on one line, Details expander with BSSID + Copy | |
| 12.11 | Bar and gauge | Fixed red / amber / green segments; gauge ≤ 200 px even in a tall zone; % and dBm not overlapping | |
| 12.12 | ⋯ > Read Wi-Fi every 1 / 2 / 5 / 10 s | Strip fills in that time and restarts; "Wi-Fi read" time in Details follows; ICMP / DNS not restarted | |
| 12.13 | Note how often the % / dBm actually change at 1 s and 2 s | Driver cadence recorded (values may repeat: cached by Windows) | |
| 12.14 | Disable the Wi-Fi adapter briefly | Strip turns red (failed read) or grey (stale) — never shows a fake new value | |
| 12.15 | Roam (or reconnect elsewhere) | Notice with old → new names, time and "AP change #N"; counter updated | |
| 12.16 | History button / ⋯ > AP history… | Window lists the session's BSSIDs, current one highlighted, visits, strongest / mean RSSI ("est." when estimated), reads with missing count | |
| 12.17 | Rename in History (select, type, Rename) | Name updated in the window and the module; empty or automatic name restores it; restart: alias kept | |
| 12.18 | Classic view | Phase 6 dashboard unchanged | |
| 12.19 | Small screen / narrow zone screenshots, both styles | Readable, no clipping | |

## 13. Phase 6.1 final refinements — launcher, first-run manufacturer database, Edit layout, gauge, AP History

Expected automated tests after this step: **612** (Core 379, Platform.Windows 63, Presentation 170).

| # | Check | Expected | Result |
|---|---|---|---|
| 13.1 | Double-click `Launch-EVA-Pulse.bat` before any build (or after deleting `src\EvaPulse.App\bin`) | Clear message "no Release build found — run Build-EVA-Pulse.bat first", window pauses | |
| 13.2 | `Build-EVA-Pulse.bat`, then double-click `Launch-EVA-Pulse.bat` | EVA Pulse starts directly (no rebuild, no tests, no UAC prompt); the console closes | |
| 13.3 | Same with the solution in a folder whose path has spaces and parentheses (e.g. `C:\Temp\EVA Pulse (test)\`) | Launches normally | |
| 13.4 | First start with no `MacVendors\*.csv` next to `EvaPulse.exe` (`src\EvaPulse.App\bin\Release\net10.0-windows\MacVendors`) | Cyan banner "Manufacturer database not installed" explaining the IEEE download (no MAC / BSSID sent); nothing downloaded yet; monitoring runs; APs named "Unknown AP" | |
| 13.5 | Click **Download** | Progress "Downloading oui.csv (1/4)…" … then banner disappears; UI stays responsive; event log shows the prefix count; AP names become "<Brand> AP NN"; **aliases unchanged** | |
| 13.6 | Restart | No banner, no download (files in `MacVendors` next to the exe, with `SOURCE.txt`) | |
| 13.7 | Delete the CSVs, start with the network unplugged, click Download | Failure text "Download failed … Retry", **Retry** button; app keeps working with Unknown AP; no `*.download` files left | |
| 13.8 | Replug, click **Retry** | Database installed | |
| 13.9 | **Not now** | Banner hidden for the session; ⋯ > *Manufacturer database…* in the AP module shows it again | |
| 13.10 | (Optional) Copy the Release folder to a read-only location, delete its CSVs, Download | Files written to `%LOCALAPPDATA%\Clearcomputing\EVA Pulse\MacVendors`; next start reads them from there | |
| 13.11 | Behind a proxy / captive portal (if available) | Rejected download (HTML page) gives a clear message; existing data kept | |
| 13.12 | Workspace > **Edit layout** with only the AP module | Left, Right and Bottom zones and both separators visible and resizable; each zone shows its usable size (e.g. "312 × 240"); no fake module | |
| 13.13 | Resize zones in Edit layout until the module is compact; switch bar / gauge | Module readable at the sizes noted; screenshots of the narrowest usable widths | |
| 13.14 | Uncheck Edit layout | Empty zones collapse again; the shares chosen are kept (and restored after restart); drag & drop, palette ✕ / add, Reset layout still work | |
| 13.15 | Gauge: watch the needle, the % inside the gauge, the bar (switch style) and the % text during a walk | The % in the gauge always equals the module % text; the needle moves to the same value in ≈ 0.35 s and stops exactly there; never jumps back to 0 when switching style | |
| 13.16 | Details > *Signal changed* while walking | "% at hh:mm:ss · dBm at hh:mm:ss": if the dBm changes while the % stays still, Windows refreshed them at different moments (the needle follows the %, not an RSSI conversion) — note what you observe | |
| 13.17 | AP History: narrow / widen / reorder columns, hover truncated cells, sort by Band | Full text in tooltips; horizontal scroll when needed; Name column frozen on the left | |
| 13.18 | Band badges in the module and in AP History | 2.4 GHz (slate), 5 GHz (cyan), 6 GHz (purple) immediately distinguishable; colours do not suggest good / bad | |
| 13.19 | Classic view | Phase 6 dashboard unchanged | |

## 14. Phase 6.2 revision 2 — Module 02: IP Configuration (field technician workspace)

Expected automated tests: **766** (Core 481, Platform.Windows 80, Presentation 205). Use a **spare / test interface**
(USB Ethernet adapter, lab switch) — never the production network of an event. Note Windows build, adapters and switch.

| # | Check | Expected | Result |
|---|---|---|---|
| 14.1 | Build; `EvaPulse.NetConfig.exe` next to `EvaPulse.exe` | Present (copied by the build) | |
| 14.2 | First start without saved workspace | One IP instance for the connected physical adapter (default route first) | |
| 14.3 | Palette IP tile: click, then drag into Bottom | New instance for the next physical adapter; when all have one, the existing instance is shown/flashed instead | |
| 14.4 | Instance adapter selector: pick the adapter of another instance | That instance is focused; the selection does not change; dashboard / AP selection unchanged | |
| 14.5 | ⋯ > Show disconnected / all interfaces | Disconnected Ethernet / virtual adapters appear; default list = connected physical | |
| 14.6 | **RJ45 outlets**: plug the cable (DHCP outlet) | Link up shown promptly; "Waiting for IPv4 (DHCP) · x s"; then the lease with "seen at hh:mm:ss, x s after EVA Pulse saw the link come up". Note *Update: Notification → display … ms* (target ≲ 500 ms after Windows has the data) | |
| 14.7 | Unplug | Link down promptly; previous address shown as historical "not usable"; selection stays on Ethernet (no jump to Wi-Fi while Wi-Fi stays connected) | |
| 14.8 | Plug into another outlet / VLAN (other subnet), then same subnet with another lease, then fast unplug/replug | Each new address shown separately; reconnections counted; never an old lease shown as new | |
| 14.9 | Outlet without DHCP | Waiting, then self-assigned 169.254.x.x "no usable DHCP lease"; never cached as DHCP data | |
| 14.10 | Draft: clean draft follows new leases; edit a field, replug elsewhere | Edited fields kept; the new actual IP still shown above | |
| 14.11 | Reset fields; replug | Draft stays empty (Windows unchanged); Load DHCP refills it from this adapter only and selects the last octet | |
| 14.12 | Apply with an address in use on the link | Review shows "in use" (ping/ARP) and Apply stays disabled | |
| 14.13 | Apply with a free on-link address | "No conflict detected… does not prove the address is free"; diff; UAC; read-back; Restore previous offered | |
| 14.14 | Apply an off-link address / with the cable unplugged | "Unable to verify" + explicit confirmation checkbox required | |
| 14.15 | UAC prompt: No | "Nothing was changed"; monitoring of that adapter resumes | |
| 14.16 | Two windows on the same adapter impossible; double Apply | Second operation refused ("another operation is already running") | |
| 14.17 | Return to DHCP; Renew; Release & Renew (confirmation) | Read-back shown; renew duration labelled as time until Windows answered, not DHCP server time; UAC only if Windows refuses without it | |
| 14.18 | Flush DNS | Confirmation says Windows-wide; result shown in every instance | |
| 14.19 | Play / Stop on two instances (Wi-Fi + Ethernet) | Independent dots (grey/cyan/green/amber/red), RTT, binding note; unplug → red; Apply → samples reset (not counted as loss) | |
| 14.20 | Detach, move to another monitor, Pin, hide dashboard to tray, Dock, Close | Same state (no second monitor); window stays visible when dashboard hidden; Pin = topmost; Dock returns to zone; Close releases the adapter in the palette | |
| 14.21 | Restart with a floating instance; unplug that monitor first | Window restored where saved, or centred when off-screen | |
| 14.22 | Quit from the tray with floating windows | Everything closes; instances restored at next start | |
| 14.23 | IPv6 addresses before / after any change | Unchanged | |
| 14.24 | Interface with secondary IPv4 or custom static routes | Write blocked with explanation | |
| 14.25 | Narrow dock (Edit layout) and tooltips | Readable at ~320 DIPs; tooltips after ~1.5 s; icons have names (Narrator) and keyboard access | |
| 14.26 | Details: VLAN | Only a driver-configured VLAN ID (labelled), otherwise "not configured"; never inferred | |

## 15. Phase 6.2 UI refinement — manual WPF checklist (IP Configuration)

Run on Windows 10/11 x64, at 100 % and at 150 % (or 200 %) scaling, and with two monitors if available.
Record pass / fail per line; nothing here needs a network change unless marked **(writes)**.

**IPv4 rows**
- [ ] Each row shows four octet boxes with fixed dots, monospaced digits, no heavy frame; focus is a subtle cyan line.
- [ ] Tab / Shift+Tab move row to row (one stop per row); Left / Right cross octets at the edges; "." advances.
- [ ] Typing three digits moves to the next octet; Backspace in an empty octet goes back to the previous one.
- [ ] Letters cannot be typed. "300" stays "300" (red octet, "!" marker, error line) — never changed to 255.
- [ ] Paste "192.168.1.20" into any octet → the whole row is filled. Paste "/24" into Mask → 255.255.255.0.
- [ ] Copy (row button) puts the whole address on the clipboard.
- [ ] Load DHCP → the last octet of the IPv4 row is selected.
- [ ] Fresh instance / after Reset: no red text. Leaving an incomplete row shows "Incomplete address (four parts)".
- [ ] Gateway, DNS 1, DNS 2 can be left empty without an error.
- [ ] Apply is greyed while any row is invalid (tooltip explains); it re-enables once fixed. Editing never prompts UAC.

**Row actions**
- [ ] Restore (row button) puts back that field only from this adapter's last DHCP data; other rows unchanged.
- [ ] On an adapter never seen with DHCP, every Restore button is disabled.
- [ ] Tooltips appear after about 1.5 s; Narrator reads the button names ("Copy IPv4", "Restore Mask from last DHCP data").

**Icons**
- [ ] Every module button shows a line icon (no empty squares / tofu) on a machine without Segoe MDL2 / Fluent fonts too.
- [ ] Hover: cyan border; pressed: darker fill; keyboard focus: cyan 2 px border; disabled: faded.
- [ ] Play ↔ Stop and the chevron ↓ ↑ switch with the state.

**Floating window**
- [ ] Detach: the window has no Windows title bar; the module header is the title bar (drag it to move).
- [ ] Header buttons and the adapter list still work inside the header; the window resizes from its edges.
- [ ] Expand / collapse: the height follows the content; on a small screen it stops at the work area and scrolls.
- [ ] Double-clicking the header does not maximise; Win+Up does not leave it maximised.
- [ ] Alt+F4 closes the instance (like Close); Dock returns it to the dashboard (one instance, one ping, no duplicate).
- [ ] Move to the second monitor (different DPI): crisp, correct size; quit and restart: same monitor, position, width.
- [ ] Unplug the second monitor, restart: the window opens centred on a visible screen.

**Latency and history**
- [ ] Before any change: Details → update latency = "Not measured yet (…)".
- [ ] Unplug / replug the cable: latency shows a small value (typically < 1000 ms), never a six-digit figure; it does
      not change on its own afterwards.
- [ ] **(writes)** Apply a static address: the cyan line reads "Current static address …"; the old DHCP lease appears
      in grey italics as "Last DHCP lease observed: … — history, not the current configuration."

## 16. Phase 6.2 UI refinement follow-up — automatic draft and per-row actions

**Initial state**
- [ ] Static interface (e.g. 10.77.11.24/8, gateway 10.99.99.1), never seen with DHCP: on opening or selecting it,
      the five rows show the active static values within a second; note "Draft from the current static configuration
      read at …"; no red text; Apply greyed (nothing to change) until a row is edited.
- [ ] DHCP interface: rows show the current lease; a new lease (Renew, other VLAN) updates a clean draft.
- [ ] Cable unplugged on an adapter seen with DHCP before: rows show the last lease, note "… history, not active now";
      the cyan current line does not show that address. Never seen with DHCP: empty rows, note "Draft empty: link down…".
- [ ] Self-assigned (169.254) / waiting: honest note, no red text.

**Keeping the user's draft**
- [ ] Edit a row, then Renew / replug / Detach / Dock: the edit is kept.
- [ ] Clear all, then replug: the rows stay empty, no red text. Load current refills them and follows again.
- [ ] Load DHCP on a static interface: the old lease stays in the rows (labelled history) after new reads.
- [ ] Edited draft, choose another adapter: a question appears; No keeps everything, Yes shows the new adapter's own values.

**Row actions** (IPv4, Mask, Gateway, DNS 1, DNS 2)
- [ ] Load current value fills only that row; disabled when Windows has no such value (no gateway, no DNS 2, link down).
- [ ] Clear empties only that row; IPv4 / Mask cleared → Apply greyed, no immediate "Required"; leaving it again shows it.
- [ ] Copy puts the row on the clipboard; right-click Copy (or Shift+F10) → Restore from the last DHCP lease.
- [ ] Tooltips in English after ~1.5 s; Narrator names ("Load current Gateway", "Clear DNS 1", "Copy Mask");
      Tab reaches the row buttons; layout still fits ~320–350 DIPs at 100 % and 150 %.
- [ ] No action in this section shows a UAC prompt or changes Windows.

## 17. Phase 6.2.1 package 1 — floating IP window activation and tray recall

**Detach**
- [ ] Docked IP module → Detach: the floating window appears **in front of the dashboard**, at its saved position/size,
      and accepts a click or a key without first clicking it.
- [ ] Same with an edited (unsaved) draft: the draft, the adapter, the ping and the details state are unchanged.
- [ ] Pin off → Detach: the window is not "always on top" afterwards (another app can cover it). Pin on: stays on top.
- [ ] While floating, network changes / polls / notifications never pull the window (or the dashboard) to the front.
- [ ] Only one window per instance after several Detach / Dock cycles (taskbar shows one entry per detached module).

**Tray double-click** (left button)
- [ ] One detached module, covered by another application (e.g. a browser) → double-click: the module window comes
      to the front; the dashboard is **not** opened or brought forward.
- [ ] One detached module, minimised → double-click: restored at the same position and size, in front.
- [ ] Dashboard hidden (closed with X) or minimised, one detached module → double-click: only the module comes forward.
- [ ] Pin on / off unchanged by the recall.
- [ ] No detached module → double-click: the dashboard opens as before. "Open EVA Pulse" (menu) always opens the dashboard.
      *(Superseded by §18 from Phase 6.2.2: the menu item is now "Show Workspace".)*
- [ ] Two detached modules → double-click: dashboard opens as before; neither module window moves, restores or changes.
      *(Superseded by §18 from Phase 6.2.2: several detached instruments → Launcher.)*
- [ ] Module window moved to a second monitor, monitor disconnected while running → double-click: the window is
      centred on the primary work area, not off-screen.
- [ ] Dock, Close, Alt+F4 and Quit still work afterwards; a closed module is never reopened by the tray.
- [ ] If Windows refuses the foreground (e.g. a full-screen app owns it), note what happens (expected: taskbar flash).

**Still outstanding (not waived):** real DHCP return / rollback validation and multi-interface validation (Phase 6.2).

## 18. Phase 6.2.2 — Module Manager & Launcher

Run at 100 % and 150 % (or 200 %), with two monitors if available. Note pass / fail per line.

**Both modules (Access Point and IP Configuration)**
- [ ] Header order on both: Settings, Dock / Detach, Minimize, Pin, Close; vector icons; tooltips after ~1.5 s; Tab reaches
      each button; Narrator reads "Module settings", "Detach into a window" / "Dock into the Workspace", "Minimize window",
      "Pin window on top" / "Unpin window (pinned on top)", "Close module".
- [ ] Settings opens that module's own options only (AP: bar / gauge, Wi-Fi read interval, sound, names, zone; IP:
      adapter list view, IP profiles, zone). No global dialog.
- [ ] Docked: Minimize and Pin are greyed, tooltip explains (detached windows only); the dashboard never minimises.
- [ ] Detach: own window in the foreground at its saved position; drag by the header; resize by the edges; Alt+F4 = Close.
- [ ] Minimize (header) → taskbar; restore from the Launcher, the tray or the taskbar: same position, size, pin, data.
- [ ] Pin on → stays on top after minimise / restore and after dock + detach. Pin off → not on top.
- [ ] Dock while the Workspace is hidden: the Workspace appears with the module in its last zone.
- [ ] Close then reopen (Launcher / palette): AP comes back with its style, interval, sound, window; an IP interface comes
      back with its pin, window, ping target.
- [ ] IP: edited draft → Close asks; No keeps it. During Apply / Renew → Close refused with a status message.

**Launcher**
- [ ] Shown at start without taking the focus; drag to move; position and pin kept after restart.
- [ ] Items: Access Point and each IP instance, state written under the icon (Docked / Window / Minimized / Closed); closed
      IP interfaces remembered appear as "Closed".
- [ ] Click on a closed item opens it (in its own window when the Workspace is hidden; in its zone otherwise); on a window
      item brings it forward (restores if minimised); on a docked item shows the Workspace. A second click never closes.
- [ ] Right-click an item → Close (same questions as the module's own Close).
- [ ] Add IP: next free interface; when none is free, the existing instance is shown (no duplicate).
- [ ] Workspace button: Hidden / Shown. Hiding keeps every floating window and every docked module's place.
- [ ] Hide (Launcher) and Alt+F4 on it: hidden, the application keeps running; tray > Show Launcher brings it back.

**Desktop-only use**
- [ ] Hide the Workspace, keep only floating instruments and the Launcher; restart: the Workspace stays hidden, the
      instruments and the Launcher come back (no focus stolen, nothing off-screen).
- [ ] Hide both the Workspace and the Launcher, restart: the Launcher is shown (recovery).

**Tray**
- [ ] Menu: Show Workspace (bold), Show Launcher, Start / Stop, Copy IP address, Quit.
- [ ] Double-click, one detached instrument (visible or minimised): only that window comes forward; a hidden Workspace stays hidden.
- [ ] Double-click, two detached instruments: the Launcher comes forward; no instrument window moves or restores.
- [ ] Double-click, nothing open: the Launcher.
- [ ] Double-click, only docked instruments, Workspace shown: the Workspace. Workspace hidden: the Launcher.
- [ ] A closed instrument is never reopened by the tray.

**Recovery and Quit**
- [ ] Classic view: still available; showing a docked module from the Launcher switches back to the Workspace view.
- [ ] Quit (tray or File): no window, taskbar button or tray icon left; a restart restores the layout.
- [ ] Quit during an IP Apply: a warning asks first; No keeps the application running.
- [ ] Multi-IP: two IP instances detached and docked in turn; no duplicate window, instance or ping.

**Still outstanding (not waived):** real DHCP return / rollback validation and multi-interface validation (Phase 6.2).

## 19. Phase 6.2.2 addenda — Pulse Dock start-up, lazy modules, configuration snapshot

In §18, "Launcher" is now **Pulse Dock** and "Workspace" **Pulse Workspace**.

**Start-up**
- [ ] Fresh profile (rename the settings file aside): only Pulse Dock appears (no focus stolen); no Pulse Workspace; no
      instrument; Monitoring stopped; no settings file created until something is changed.
- [ ] Settings from 6.2.1 or earlier: the previous behaviour (Pulse Workspace and the instruments that were open).
- [ ] Pulse Dock > Settings: *Start with Pulse Workspace* on → restart → Workspace shown, no instrument opened by it.
- [ ] *Restore previous session* off (default) → open AP floating + one IP pinned, restart → nothing opens; opening them
      from Pulse Dock brings back their window, position and pin (*Restore saved layout* on).
- [ ] *Restore previous session* on → restart → the same instruments reopen, same placement, minimised / pinned state.
- [ ] *Restore saved layout* off → restart → instruments open at default places; AP style / interval / sound and IP ping
      target are kept.

**Lazy lifecycle**
- [ ] Opening the same IP interface twice (Pulse Dock, palette): one instance, brought forward.
- [ ] Minimise an IP window for a minute with Play on: the ping keeps running; restore shows the same history.
- [ ] Close an IP instance with Play on: the ping stops (no traffic in a capture / Resource Monitor); reopen: a clean
      instance with the same pin, window and ping target.
- [ ] 20 open / close cycles of an IP instance: no growth of handles or windows (Task Manager > Details: Handles, GDI
      objects); no stray windows.

**Configuration**
- [ ] Save configuration… → file chosen explicitly; existing file → overwrite question; the file opens as readable JSON.
- [ ] Restore configuration… with that file on another profile: preview (targets, intervals, AP options, start-up
      options); No → nothing changes; Yes → second question "reopen the instruments"; No keeps them closed.
- [ ] Restore with a damaged / renamed text file / file with "formatVersion": 99 → clear message, nothing changed, no backup.
- [ ] Restore while an IP draft is edited → question; No keeps the draft. During Apply → refused.
- [ ] Reset to defaults… → confirmation; No → nothing; Yes → defaults, instruments closed, selected adapter kept,
      access point names and IP profiles kept; a "…before-reset-…" copy next to the settings file.
- [ ] None of these actions shows a UAC prompt, changes an adapter's IP / DNS or starts monitoring.

**Measurements (record; nothing is claimed until measured)** — Windows 11, Release build, same machine, monitoring
stopped unless noted, 3 runs each, median reported:
1. Start-up time: from launching `EvaPulse.exe` to Pulse Dock visible (stopwatch or `Measure-Command` around a
   script that waits for the window title "EVA Pulse — Pulse Dock").
2. Memory: Task Manager > Details > *Memory (active private working set)* and *Commit size*, 30 s after start-up, for
   (a) Pulse Dock only, (b) one IP instance open (Play off), (c) AP + IP open docked with the Workspace, (d) after 20
   open / close cycles of an IP instance. Managed heap separately: `dotnet-counters monitor -n EvaPulse
   System.Runtime` (GC heap size, gen 2 count) — a lower GC heap is not the same as a lower working set.
3. CPU: Resource Monitor > CPU, average over 60 s, same four states.
4. Network: Resource Monitor > Network > EvaPulse.exe, bytes/s over 60 s — expected 0 for (a) and (b) with Play off and
   monitoring stopped.
Results: _pending (to be filled by the owner)._

## 20. Phase 6.2.2-a2 — Pulse Dock visual polish

Check at 100 %, 125 %, 150 % and 200 %, on a narrow screen (≤ 1366 px) and with two monitors if available.
Please attach a screenshot of Pulse Dock at 100 % and 150 % to the review.

- [ ] **No black area**: the dark shell ends exactly at the window edge — nothing black below or beside it; clicking just
      outside the visible shell reaches the window behind (no invisible hit area).
- [ ] Windows 11: rounded corners, thin grey border, no black corners. Windows 10: square corners with a thin border.
- [ ] Header: heartbeat mark + "PULSE DOCK" on the left, dot grip in the middle, Pin and ✕ (Hide) on the right on one line.
- [ ] Drag by the header (mark, wordmark, grip, empty header space) moves Pulse Dock; the tiles do not start a drag.
- [ ] One tile row, identical squares, icons centred, labels on one baseline, status marks on one line.
- [ ] Status marks: AP closed → grey ring; AP docked → cyan square; IP in a window → green dot; minimized → amber ring;
      Workspace shown → cyan square, hidden → grey ring. Tooltips and Narrator give the state in words.
- [ ] Hover lightens a tile, pressing darkens it, Tab shows a cyan focus outline; Enter / Space activate; right-click →
      Open / show, Close.
- [ ] Five IP instances (or USB adapters): Access Point + 3 IP tiles + "More (2)"; the menu lists the others with their
      state; selecting one opens / restores it. A closed IP interface appears in that menu as Closed.
- [ ] Pin → filled pin, Pulse Dock stays on top; ✕ hides it (EVA Pulse keeps running); tray > Show Pulse Dock and the
      tray double-click rules bring it back at the same place.
- [ ] Moved to a second monitor with another scaling: crisp, same proportions; restart → same position, never off-screen.
- [ ] Settings tile → menu with the start-up options, Main settings, Save / Restore / Reset configuration.
- [ ] Also check a detached Access Point / IP window: if a black band appears under it, report it (it uses a different
      window type; not changed in this package).

## 21. Phase 6.2.2-a3 — IP flyout, interface icons, tray recall

In §18 and §20, the tray double-click rules and the individual IP / More tiles are superseded by this section.

**IP Config tile and list**
- [ ] Pulse Dock shows Access Point, IP Config, Workspace, Settings — the same width with 0, 2 or 5 IP interfaces open.
- [ ] Badge = number of open IP instances (none when 0); the mark under the tile follows window / docked / minimized.
- [ ] Click with nothing open → the list opens (no instance is created); click with instances open → the last used one
      comes forward (restored if minimised).
- [ ] Chevron, right-click > Interfaces…, F4 and Alt+Down open the list; ↑ / ↓ / Tab move, Enter opens, Escape and a
      click outside close it; focus returns to the tile.
- [ ] Pulse Dock at the bottom of the screen and at the right edge: the list stays fully on screen (opens upward / shifts).
- [ ] 5+ interfaces (USB adapters, VPN): the list scrolls, nothing is cut or off-screen.
- [ ] Open instances first (icon, name, Window / Docked / Minimized), then closed remembered interfaces in italic
      "Closed"; clicking a closed one opens it with its remembered window / pin; Add new IP… adds the next free interface
      or shows the existing one.
- [ ] Right-click an entry > Close: edited draft → question; running change → refused.

**Interface icons** (list, IP header, IP adapter selector)
- [ ] Wired → RJ45; Wi-Fi → Wi-Fi; VPN that Windows reports as tunnel / PPP (e.g. built-in VPN, IP-HTTPS) → shield;
      Hyper-V / vEthernet / VPN client adapters reported as Ethernet → stacked squares (virtual); anything else →
      generic. Tooltip / Narrator give the type in words. Note any adapter shown with an unexpected icon.

**Tray**
- [ ] Double-click with 0, 1 and several widgets open, Workspace shown or hidden, Pulse Dock hidden or behind other
      windows → only Pulse Dock comes forward, at its last place; no widget restores, no pin changes, the Workspace stays
      as it was.
- [ ] Right-click → Show Pulse Dock, Show Pulse Workspace, Start / Stop, Copy IP address, Quit all still work.

## 22. Phase 6.2.2-a4 — one Pulse shell, active-only IP list

There is now ONE EVA Pulse window. "Pulse Dock" = compact mode, "Pulse Workspace" = expanded mode (earlier sections
that mention a separate Workspace window or Launcher window are superseded).

**Modes**
- [ ] Fresh start: compact Pulse Dock only (same look as a3), no blank area, no black band, no taskbar button.
- [ ] Workspace tile → expanded on the monitor that holds the Dock, **maximized within the work area: taskbar visible**,
      header "PULSE WORKSPACE" with Minimize, Maximize / Restore, Hide; the work area shows the monitoring row, the zones
      (empty state readable, not clipped) or the docked AP / IP; no white title bar, no second toolbar.
- [ ] Restore down → normal window, resize from every edge and corner, drag by the header; double-click the header →
      maximize again. Minimize → taskbar; click the taskbar button → back.
- [ ] Workspace tile again → compact at the Dock's previous place; repeat compact → expanded → normal → collapse several
      times: no growth, no jump, no black area.
- [ ] Two monitors with different scaling / resolution, one to the left (negative coordinates): expanding uses the Dock's
      monitor; unplug the other monitor → collapse / expand stay on screen.
- [ ] Collapse with AP / IP docked: they disappear with the work area and come back in the same zones with the same
      data; detached widgets do not move; drafts and pins unchanged.
- [ ] Compact: open AP / Add new IP → floating windows. Dock one → the shell expands with it in its zone. Choose a docked
      module in the Dock while compact → the shell expands to it.
- [ ] Drag the AP or IP tile into a zone (expanded) → docked there, as the former module palette.

**Global actions**
- [ ] Expanded monitoring row: status, Start, Stop, Classic view. Settings tile: start-up options, Start / Stop, Classic
      view, Main settings…, Save / Restore / Reset configuration…, Quit EVA Pulse. F5, Shift+F5, Ctrl+, still work.
- [ ] Classic view shows the Phase 6 dashboard inside the expanded shell.

**Hide / tray**
- [ ] X or Alt+F4 (either mode) hides the window only; widgets and monitoring keep running.
- [ ] Tray double-click: hidden → compact Dock at its place; visible expanded → brought forward, still expanded.
- [ ] Tray > Show Pulse Dock → compact; Show Pulse Workspace → expanded; never two EVA Pulse main windows.
- [ ] Pin: the shell stays on top in both modes until unpinned.

**IP list (open instances only)**
- [ ] Close an IP widget → its row disappears at once; minimized and docked instances stay listed.
- [ ] Close refused (edited draft → No, or during Apply) → the row stays.
- [ ] Zero instances → "No interface open yet." and Add new IP…; Add new IP… reopens a remembered interface with its
      window / pin / ping target, never a duplicate.

## 23. Phase 6.2.2-a5 — widget title bar, IP monitoring control, responsive docked IP width

Prerequisite: the a4 checks (§22), performance measurements and real DHCP / rollback / multi-interface checks remain
open; they are not waived by this phase.

**Title bar (AP and IP, docked and floating)**
- [ ] Header reads: grip, typed icon, identity (SSID / "IP — <interface>"), then ⋯, Minimize, Pin, Close — nothing else.
- [ ] ⋯ opens the module menu (mouse, Enter / Space on focus). AP menu: AP history…, Manufacturer database…,
      Detach / Dock, Move to zone, signal bar / gauge, Wi-Fi refresh, sound, rename / restore name. IP menu: Show / Hide
      details, Detach / Dock, adapter views, IP profiles…, Move to zone. Each entry works as before.
- [ ] Detach / Dock label follows the state; Minimize and Pin are disabled while docked (tooltip says why) as before.
- [ ] Long SSID / interface names are trimmed with an ellipsis; full text in the tooltip; no overlap with the actions.
- [ ] Narrator reads "More actions", "Minimize window", "Pin window on top", "Close module".

**IP monitoring control**
- [ ] Right of the adapter selector: mark + word + Play / Stop; the selector keeps its icon and the full name tooltip.
- [ ] Stopped (grey ring) → Play → Waiting (amber ring) → Running (green dot) within ~1 s on a connected interface.
- [ ] Unplug the cable while running → Waiting; target unreachable (e.g. firewall) → still Running, the small result dot
      turns red / amber and the tooltip shows the losses.
- [ ] Two instances: Play on one does not start the other.
- [ ] Interface carrying the default route: tooltip says "Results are for this interface". Other interface: "route is
      not verified, results may reflect another interface". Compare with `route print` / `Get-NetRoute`.
- [ ] Narrator reads "Monitoring of this interface: Running" (etc.) and the Play / Stop button name.

**Responsive docked width**
- [ ] Docked IP widgets fill their zone width (small margins); move a splitter, resize, maximize / restore the shell →
      they follow; two IP widgets stacked in one zone are aligned left and right.
- [ ] Height unchanged (content-driven); no vertical stretch; widgets never placed side by side.
- [ ] Narrow zone: minimum width respected (no clipped Play / Stop or Apply); wide zone: field rows stay grouped with
      their buttons; the selector takes the extra width.
- [ ] Floating IP windows: same width and bounds as before a5 (persisted bounds restored). AP widget unchanged.

## 24. Phase 6.3 — Dynamic Workspace, drag & detach / redock, unified main menu

Prerequisite: §22–§23 open items, performance measurements, real DHCP return / rollback and multi-interface checks
remain open (not waived). The route-verification engine proposal is not part of this phase.

**Migration**
- [ ] Start with an a5 settings file (custom left / top shares, AP and IP docked in different zones, closed IP
      placements, AP names, IP profiles): same three zones and sizes, every module in its zone, names and profiles kept.
- [ ] Save configuration, Restore it, Reset to defaults: zones follow; backups present.

**Drawing (Edit layout > Draw)**
- [ ] Edge to edge vertical cut across the bottom separator: crosses it, 5 zones.
- [ ] Top edge → horizontal separator (partial): only the top-right region is cut.
- [ ] Separator → separator (inside a zone): T junction; asymmetric layouts look right.
- [ ] Stroke ending in the middle of a zone: red preview and reason; release adds nothing.
- [ ] Stroke that would make 6 zones / a 5th separator: red with the reason, nothing added.
- [ ] Esc during a stroke cancels; Alt+Tab during a stroke cancels; no widget moves during the preview.
- [ ] Split horizontally / vertically buttons on a zone; keyboard only (Tab to the button, Enter).

**Resize, remove, undo, reset**
- [ ] Drag a separator: attached separators follow; it stops at the minimum; no overlap or gap. Arrow keys / Shift.
- [ ] Esc during a separator drag restores it. Resizing works outside Edit layout too.
- [ ] Eraser on a separator with another ending on it: refused with the reason. On a free one: zones merge, the
      modules of both stacks stay (order kept), nothing closes.
- [ ] Undo after draw / remove / resize / reset; move a module between edits, then Undo: zones back, the module is not
      moved back and nothing reopens. Done / Esc clears the history.
- [ ] Reset (confirmation No → nothing; Yes → default zones, modules kept, drafts intact).

**Sizing**
- [ ] Docked IP widgets take their zone width (a5), height content-driven; AP compact. Empty zones stay as empty areas.
- [ ] Resize / maximize / restore the Workspace; small window or 150–200 % DPI: scroll bars instead of squeezed zones.

**Drag & detach / redock**
- [ ] Docked AP / IP grip → another zone: moved (same instance, draft and monitoring intact).
- [ ] Release outside the window (desktop, other monitor at negative coordinates): opens floating near the point,
      inside that monitor's work area, saved size, pin kept. Release on the shell header or toolbar: nothing. Esc: nothing.
- [ ] Floating grip over the expanded Workspace: target zone highlighted; release → docked there, window closed, no
      duplicate. Release elsewhere: normal move. Esc during the move: back in place, not docked. Header (not grip)
      drag: normal move only.
- [ ] Workspace maximized: More > Detach still works; dropping on another monitor works if available.

**Main menu (⋯)**
- [ ] Same menu in Pulse Dock and Pulse Workspace; Settings tile and monitoring row gone; no second toolbar.
- [ ] Monitoring group: status and duration, Start / Stop enabled as before, Classic view toggle.
- [ ] Configuration group: Main settings, start-up options, Save / Restore configuration, Reset to defaults
      (confirmations unchanged); Quit EVA Pulse at the bottom.
- [ ] F5, Shift+F5, Ctrl+, and tray commands unchanged; Narrator reads "EVA Pulse main menu" and the status.
- [ ] Workspace footer shows the monitoring status; notices (manufacturer database, adapter) still shown.

## 25. Phase 6.3.1 — Smart Workspace

Prerequisite: §24 open items, performance, real DHCP / rollback, multi-interface and route-verification items stay open.

**Field case (asymmetric five zones, AP + two IP)**
- [ ] Reproduce the screenshot layout. Rapidly drag every separator to both extremes, both axes: no widget changes zone,
      disappears, reappears or flickers; zones move only at the release; the ghost turns amber at the limit.
- [ ] Esc during a drag, Alt+Tab during a drag: nothing changes. Arrow keys on a focused separator stop at the same limit.
- [ ] Two stacked IP widgets + AP in one zone: the zone cannot get shorter than the stack nor narrower than the widest
      widget; expand an IP widget: the limit follows (no jump of other zones).

**Auto Fit**
- [ ] Double-click a separator beside one occupied zone → fits; both occupied → nearest; impossible → nothing. Enter on a
      focused separator and the separator menu do the same. Undo restores.

**Merge**
- [ ] Drag a separator onto a parallel one: green ghost, amber zone(s) to remove, cyan destination; release → merged,
      widgets moved into the merged zone, nothing closed / floating. Move away before release → plain resize.
- [ ] With a separator between them (or crossing into the gap): red ghost + reason; release changes nothing. Undo after a
      merge restores the zones.

**Scrolling and look**
- [ ] No scroll bar inside zones (white bars gone); the mouse wheel still scrolls a zone whose content is taller.
- [ ] Small window: the whole workspace scrolls with dark thin bars and the "needs more room" note; nothing hidden.
- [ ] 100 / 125 / 150 / 200 % DPI, maximized / restored shell, layout reload: same zones and widgets.

**Capacity / performance (report measured values)**
- [ ] Draw up to 16 separators / 32 zones; the 17th separator or a crossing beyond 32 zones is refused with the reason.
- [ ] Drag responsiveness at 32 zones (subjective + Task Manager CPU during a drag); start-of-drag delay.
- [ ] Detach / redock (§24) still work.

## 26. Phase 6.3.2 — Dual Mode Experience (superseded by §27–§29 where they differ)

Prerequisite: §25 open items (Smart Workspace), performance, real DHCP / rollback, multi-interface and route-verification
items stay open. Two displays (one at negative coordinates if possible), mixed DPI if available.

**Collapse / expand**
- [ ] Move the expanded Workspace to the secondary monitor; collapse (Workspace tile): Pulse Dock appears at the header's
      top-left on that monitor, fully inside its work area (taskbar edge respected). Expand again: same monitor.
- [ ] Maximized and restored Workspace; repeat 10 switches quickly: no flash of windows from the other mode, no duplicate.
- [ ] Recall a visible Workspace (tray / menu): it does not move. Unplug the secondary monitor while compact: Dock and
      compact widgets come back on a present monitor.

**Compact toggles**
- [ ] AP tile: show (first time just below the Dock) → hide → show at the same place; minimise then tile → restored.
- [ ] Two or three IP instances: tile toggles the last used; flyout rows toggle their own instance; rows stay for hidden
      instances with "Hidden"; Close removes the row (draft / running change refusals unchanged). Add new IP… still works,
      one instance per interface.
- [ ] Nothing in compact mode opens the Workspace except its tile, the tray / menu command, or More > Dock into Pulse
      Workspace (or the redock gesture over a visible Workspace).
- [ ] First appearance of several widgets: cascaded below the Dock; Dock at the bottom of the screen → above it.

**Two memories**
- [ ] Move compact widgets (one on another monitor); expand; rearrange zones, detach a widget elsewhere; collapse →
      compact positions intact; expand → Workspace arrangement intact. Same after restart with Restore previous session.
- [ ] Monitoring keeps running across switches; an IP draft survives switches; no probe restart in the event log.
- [ ] Upgrade from a 6.3.1 settings file: detached widgets stay shown at their place, docked ones stay hidden.
- [ ] Save / Restore / Reset configuration; backups present.

## 27. Phase 6.3.2-a1 — Independent external widgets and IP family toggle

Prerequisite: two displays with different scaling / resolution (one at negative coordinates), taskbar visible. §25 and
the route-verification, real DHCP / rollback, multi-interface and performance items stay open.

**Same windows through every shell transition**
- [ ] Detached AP on monitor 2, two detached IP windows (one pinned, one minimised) on both monitors, one IP docked.
      Collapse / expand 20 times quickly (tile, tray "Show Pulse Dock / Workspace", hide with X and recall from the tray,
      shell normal / maximized / minimised): every external window keeps the same position, size, monitor, minimised
      state and pin; none closes, re-opens, flashes, moves, comes to the front or takes the focus.
- [ ] Same check with Spy++ / Task Manager "Details > Window handles" or Inspect: the HWND of each widget window is
      unchanged across the transitions (no close / re-create).
- [ ] The docked IP: hidden with the work area, back in the same zone and order on expand; topology never reset.
- [ ] Monitoring keeps running; an IP draft survives; event log shows no probe restart.

**Recall / redock / hide**
- [ ] Collapsed, click the docked IP's flyout row: it appears just below the Dock (first time), then at its last place;
      the shell does not expand. Expand: the window stays, the zone shows no copy and no placeholder. Header Dock → it
      returns to its zone (shell expands).
- [ ] Hide a recalled window, expand, show it again: it returns to its zone. Hide a detached window, expand, show: its
      window at its place. Minimise ≠ hide ≠ close (Close keeps the draft / running-change safeguards).

**IP tile (family)**
- [ ] Mixed set (docked visible, window, minimised, hidden; 0, 1, 3 interfaces): any visible → tile hides all; none
      visible → tile shows all, minimised restored; none open → the flyout. Count badge = open instances; "N shown" /
      "hidden" cue and Narrator name / tooltip follow. AP tile unaffected; flyout rows toggle one instance.

**Upgrade from 6.3.2**
- [ ] Settings saved collapsed with compact windows shown: same windows at the same places after upgrade, nothing else
      opens; saved expanded: the Workspace arrangement as it was. A `*.before-6.3.2-a1-*` backup exists; the desktop
      section no longer has `compact`. Save / Restore / Reset configuration still work.

## 28. Phase 6.3.2-a1 — Separator alignment, welding and splitting

- [ ] Two vertical segments on either side of a horizontal separator, almost aligned: drag one near the other — ghost
      snaps, cyan junction ring and partner segment shown; plain release: aligned, both still move independently.
- [ ] Shift + release on the highlighted alignment: one continuous vertical, the horizontal split into left / right
      segments; the four zones and their widgets do not move; dragging the welded separator moves both former segments.
      Undo (Ctrl+Z) restores the unaligned layout in one step.
- [ ] Edit layout: junction marker — mouse click, Enter / Space, context-menu key — opens "Weld … (split …)"; applying
      it on the new junction gives the inverse. Plain crossing marker: split vertical / horizontal. Same horizontally.
- [ ] Refusals (16 separators, vanished junction) show a reason and change nothing; Esc / lost capture cancels a drag;
      content minimums still block a resize; parallel merge (6.3.1) behaves as before; Auto Fit unchanged.
- [ ] Narrator reads the marker names; keyboard-only path works end to end.

## 29. Phase 6.3.2-a1 — Smooth shell expand / collapse

- [ ] Windows animation effects on: expand → the shell grows once to maximized (taskbar visible) on the Dock's monitor
      and the work area fades in; collapse → the work area fades out, then the shell becomes the Dock at the header's
      top-left — no blue / white flash, no intermediate normal-size frame, no jump to another screen, no full screen.
- [ ] Rapid toggles (double-click the tile, tray spam): no stuck half-faded state; input and tray recall stay responsive.
- [ ] Settings > Accessibility > Visual effects > Animation effects off (or a Remote Desktop session): immediate switch,
      still flash-free.
- [ ] Restore down the expanded shell, collapse, expand: the normal bounds come back (not the animation geometry); the
      saved settings never contain intermediate sizes.
- [ ] (Superseded by 6.4.1-fix4: the shell keeps its taskbar button in both modes.) Compact Dock shows no taskbar button; expanded Workspace shows one (if Explorer re-adds the button in compact mode,
      note it: only effect is an extra button — the window is never hidden / re-shown for it).
- [ ] Mixed DPI: collapse on the secondary monitor, expand there; the Dock stays inside that monitor's work area.

## 30. Phase 6.4 — Per-interface routing (packet capture)

Setup: two active adapters on different networks (e.g. Ethernet with the default route + Wi-Fi), Wireshark or
`pktmon` capturing on **both** interfaces, filter `icmp or dns`.

- [ ] IP instance on the **non-default** adapter, Play, target 1.1.1.1: either (a) the echo requests appear only on
      that adapter's capture, source = its address, and the instance says "route check matches"; or (b) Windows routes them
      through the other adapter: the instance shows Error "route mismatch", and **no** request from this instance
      appears on either capture (no loss counted). Never: requests on the other adapter while the instance shows
      results.
- [ ] Same on the default-route adapter: requests on that adapter only, "route check matches".
- [ ] Add a host route for the target through the non-default adapter (`route add 1.1.1.1 mask 255.255.255.255
      <gateway> if <index>`), then remove it: the instance switches between "route check matches" and route mismatch within a
      second or two; no burst, no loss recorded during the mismatch.
- [ ] Unplug / disable the instance's adapter: Waiting, nothing sent, no loss; re-enable: resumes.
- [ ] Classic monitoring on the selected adapter: DNS queries leave that adapter (capture), as before.
- [ ] `pktmon`/Wireshark: no request ever leaves an adapter other than the one named by its consumer.

## 31. Phase 6.4 — Shared measurements and lifecycle

- [ ] Classic monitoring on Ethernet (Internet target 1.1.1.1) + an IP instance on the same Ethernet with the same
      source and target 1.1.1.1: the capture shows only Classic's cadence (default 200 ms: 5 requests / s), not 6;
      the IP instance shows one result per second (6.4-a1: FirstPerInterval). With Classic set to 1 s: one request
      per second, not two.
- [ ] Stop the IP instance: Classic monitoring continues without a gap or reset. Stop / restart Classic: the IP
      instance continues.
- [ ] Two IP instances on different adapters, same target: two separate streams (one request per adapter per second).
- [ ] Hide, minimise, dock, detach, recall the IP widget, expand / collapse the shell: the capture shows no gap and no
      extra requests; statistics continue.
- [ ] Idle: fresh start, no monitoring started, no IP Play → the capture shows no ICMP / DNS from EVA Pulse.
- [ ] Sleep / resume with monitoring running: no burst of requests after resume; Classic starts a new context; no loss
      recorded for the sleep.
- [ ] Quit with Classic + 3 IP instances running: the process exits promptly, no request after exit.
- [ ] Long run (≥ 1 h) with Classic + 4 IP instances: memory stable (history bounded at 15 min), CPU low.

### §30–31 additions — Phase 6.4-a1 (review corrections)

- [ ] Classic monitoring on the selected (non-default) adapter while Windows routes the target elsewhere: the probe
      card shows "Windows routes these probes through another adapter: results may not reflect the selected adapter";
      with a matching route, no warning. Never "guaranteed". The event log notes "not guaranteed" at context start.
- [ ] Classic + IP instance, same adapter / source / target, route mismatch for that adapter: the capture shows the
      Classic requests (Automatic, labelled); the IP instance shows route mismatch and counts **nothing** from them.
- [ ] Classic interval set slower than an IP instance on the same measurement (or the reverse): the slower one keeps
      its own cadence of samples (≈ one per its interval), the faster one sees every send; the capture shows one
      request per fast slot.
- [ ] Sleep / resume (limitation until 6.4.2): power events are not forwarded to Pulse Core yet. Requests in flight
      across the sleep are reclassified as suspended (cancelled, not loss) by the shared stream on both paths; the
      schedule skips the missed slots (no burst). Classic starts a new context on resume (its own power handling); an
      IP instance keeps its context across the sleep — check that its loss counter does not increase for the sleep.

## 32. Phase 6.4.1 — Probe Launcher, Probe Manager and the constellation

Setup: Classic monitoring running (default 200 ms ICMP / 1 s DNS) and two IP instances (Ethernet + Wi-Fi) playing;
Wireshark / pktmon capture on both adapters.

- [ ] Fresh launch: the satellite icon is at the right of the Pulse Dock palette after a thin divider; the Probe
      Launcher is hidden; the dot is a neutral ring while nothing runs (idle is normal), cyan once monitoring runs.
- [ ] Hover: tooltip lists the engine state, active streams, streams, consumers (and suspended / faulted when any).
- [ ] Left click: the Probe Launcher opens in its own window (compact and expanded shell alike; the shell is not
      expanded); click again: hidden (same window, same position). Rapid clicks: no duplicate window, no flicker.
- [ ] Keyboard: Tab to the icon, Enter toggles; Shift+F10 / menu key opens Pause / Resume all, Probe Manager, Show / hide.
- [ ] Probe Launcher header: grip moves the window; More (⋯) shows Pause / Resume all and Probe Manager; Minimize,
      Pin (on top), Close work; no Dock / Move to is offered. Close then reopen: same position and pin.
- [ ] Rows: one per actual stream (Classic Internet + an IP instance on the same adapter / source / target share ONE
      row with "2 consumers"); 7+ streams → 6 rows and "+N more — open Probe Manager".
- [ ] Glow vs capture: a 1 s stream's satellite pulses about once per second, in step with the requests in the
      capture; the 200 ms Classic stream pulses at the refresh rate (coalesced), never in a burst; a shared stream
      with several consumers pulses once per request, not once per consumer.
- [ ] No glow when: globally paused, the stream is suspended, every consumer paused, or an IP instance's route is
      refused (route mismatch) — and the capture shows no request then.
- [ ] Unplug the target's network (timeouts): the satellite still pulses (requests are dispatched) while the result
      mark turns to a red cross "timeout" — a dispatch is never shown as a success.
- [ ] Settings > Accessibility > Visual effects > Animation effects off: no pulse; a static halo while the stream is
      active instead. Remote Desktop (software rendering): same, no lag.
- [ ] Pause all (Launcher / Dock menu / Manager): asks first with the number of streams and consumers; the capture
      stops; the dot shows amber bars; IP instances show "Pulse Core is paused"; AP readings continue; Resume all does
      not ask and does not resume a suspended stream or a paused consumer.
- [ ] Probe Manager: one window (opening again brings it forward); independent of the shell (collapse / hide the
      shell: it stays); filters (protocol, interface, state) and search (target, interface, consumer id / name) keep
      the order and the selection; selected stream shows route ("route check matches" / mismatch; DNS: "socket bound
      to interface" only for pinned streams), counters, last dispatch age with "(stale)" when overdue, consumers.
- [ ] Suspend a shared stream: the question names its consumers; both consumers show waiting; resume restores both.
      Pause one consumer: the other keeps receiving; the stream keeps sending; the paused consumer stays listed.
- [ ] Stop an IP instance: its consumer disappears from the stream (not shown as "stopped"); stop the last consumer:
      the row disappears.
- [ ] Hide / close the Launcher and close the Manager: Task Manager shows no extra CPU; the capture shows no change in
      traffic whether the views are open or not (no traffic from the monitoring UI).
- [ ] Mixed DPI / two monitors: Launcher and Manager on the secondary monitor, move between monitors: crisp icon,
      list readable, no clipped rows.
- [ ] 20+ streams (several IP instances with different targets): Manager list scrolls smoothly; CPU stays low.
- [ ] Event log: Classic start shows "not guaranteed" as Information (not Warning); make Windows route the target
      through another adapter: ONE Warning for the probe until the route returns (one Information "matches … again").
- [ ] Quit with the Launcher and the Manager open: both close, the process exits promptly.

### §32 additions — 6.4.1-fix4 (Windows testing)
- [ ] Hover the EVA Pulse taskbar icon with the Dock compact: the thumbnails list the Pulse Dock (live) beside the
      Probe Launcher and the widgets; expanded: the Workspace (live). No stale thumbnail.
- [ ] Taskbar moved to the TOP (also left / right): collapse the Workspace 10× (maximized and restored, both monitors):
      the Dock never sits under the taskbar; a Dock saved under it in an older session is pulled into the work area at start.

## 33. Phase 6.5-m1 — Pulsator (live widget)

- [ ] Dock: the heartbeat tile (before Workspace). Click with none open: a Pulsator opens on an interface, **stopped**;
      the capture shows no traffic until Play. Click again: hidden / shown (all Pulsators). Menu: New Pulsator.
- [ ] Play on Ethernet: Gateway (green) = the Ethernet gateway "(auto)", Internet (cyan) = 1.1.1.1 "(auto)", Upstream
      (amber) = "Unavailable — … manual target"; the capture shows ICMP to the gateway every 200 ms and to 1.1.1.1
      every 500 ms, from the Ethernet address, on the Ethernet adapter only; nothing for Upstream.
- [ ] Probe Manager: the Pulsator's consumers appear; with Classic running on the same adapter, 1.1.1.1 is one shared
      stream (no duplicate requests in the capture).
- [ ] Readings: last, min / avg / max, jitter, loss "x / n (…) · last 60 s" and "since Play"; unplug the target path:
      loss counts real timeouts only.
- [ ] Edit Upstream with a manual IPv4 (e.g. the ISP router seen with tracert): it is monitored at 1 s.
- [ ] Edit Internet → DNS check (query example.com): the capture shows DNS queries to 1.1.1.1 every 1 s (no ICMP to it
      from this Pulsator); below 500 ms is refused with a message.
- [ ] Pause: readings stop growing, the chart gets a gap; Classic / IP on the same targets continue. Play resumes.
      Stop: the Probe Manager no longer lists the Pulsator's consumers.
- [ ] Second Pulsator on Wi-Fi: separate streams on the Wi-Fi adapter; route mismatch (if Windows would route via
      Ethernet) shows "Route mismatch — nothing sent".
- [ ] Unplug the Pulsator's adapter: probes Waiting, no loss counted; replug: resumes.
- [ ] Quit and restart: Pulsators reopen with their interface and probe settings, **stopped**.

## 34. Phase 6.5-r2 — ModuleShell, InterfaceContext and window state

- [ ] Access Point, IP instance, Probe Launcher and Pulsator: same header (grip, icon, title, More, Minimize, Pin,
      Close); tooltips after ~1.5 s; Pin fills the pin icon.
- [ ] More menu: the module's entries, then Dock / Detach and Move to zone (Access Point, IP only; not shown for Probe
      Launcher and Pulsator). Every former entry still works (AP history, display, refresh, sound, rename; IP details,
      adapter views, profiles; Pulsator Play / Pause / Stop; Launcher Pause all / Probe Manager).
- [ ] Grip: docked AP / IP → drag to another zone moves it; drag outside the shell detaches it near the cursor. Floating
      AP / IP → the grip moves the window; release over a visible zone docks it. Probe Launcher / Pulsator → the grip
      only moves the window (no zone highlight).
- [ ] Two IP instances (Ethernet, Wi-Fi) and a Pulsator: each keeps its own interface; changing one changes no other and
      not the Classic adapter. Plug a USB adapter: it appears in the IP list (≤ 5 s) and in the Pulsator list without
      reopening. A capture shows no traffic from opening modules or from adapter list reads.
- [ ] Quit with: AP detached + pinned, an IP instance minimised, a Pulsator hidden and another minimised, Probe Launcher
      pinned at a custom place. Restart: same placements; the Probe Launcher is closed but reopens pinned at its place;
      Pulsators are stopped.
- [ ] Start once with a settings file from 6.5-r1: everything restored as before; no `before-6.5-r2-module-state` backup
      is written (no newer state).

## 35. Phase 6.5-r3 — Module registry and generic hosting

- [ ] Start with a 6.5-r2 settings file: AP and IP instances, zones and windows exactly as before; Pulsators reopen
      stopped in their windows at their bounds and pin; the Probe Launcher is closed and reopens at its place.
- [ ] Pulsator: More → Dock into Pulse Workspace: it appears in its zone (no window left behind, one taskbar button
      less); Move to zone; grip-drag to another zone; grip-drag outside the shell → its own window near the cursor;
      More → Detach. Same for the Probe Launcher. The constellation keeps pulsing docked and stops while hidden.
- [ ] Docked Pulsator and Launcher with the shell collapsed: their Dock tiles show them as recalled windows (zone kept);
      expand → back in their zones.
- [ ] Draw / erase / merge zones and Reset layout with a docked Pulsator: it stays in a zone; Undo restores it.
- [ ] Quit with a docked Pulsator and a docked Launcher; restart: the Pulsator is in its zone, **stopped** (no traffic
      in a capture until Play); the Launcher is closed and reopens docked in its zone.
- [ ] Close a docked Pulsator (stopped: no question; running: asked first): it disappears and does not come back.
- [ ] Taskbar thumbnails, pin on top and minimise for undocked Pulsator / Launcher windows in both shell modes; windows
      stay inside the work area at every DPI.

## 36. Phase 6.5-r4 — Module Kit

- [ ] Pulse Dock main menu → Modules → Module Kit sample: a sample window opens (header, More / Minimize / Pin / Close).
      Pick an interface, type a note. A capture shows no traffic.
- [ ] Dock it (More → Dock, or grip onto a zone), move it, detach it; open a second sample on another interface: each
      keeps its own interface and note.
- [ ] Quit and restart: the samples come back where they were with their notes; close one: it does not come back.
- [ ] Everything from §34–35 unchanged (AP, IP, Pulsator, Probe Launcher, zones, windows, Pulse Dock tiles).

## 37. Phase 6.5-r5.1 — Interface Stability

- [ ] BUG-01: pin Pulse Dock, expand the Workspace, click another application: it comes in front of EVA Pulse. Collapse:
      the Dock is on top again. Passive updates (monitoring, Wi-Fi reads) never bring EVA Pulse forward.
- [ ] BUG-04: with EVA Pulse open (monitoring stopped, then running), plug a USB adapter: it appears in the Classic, IP
      (connected view when up; "including disconnected" otherwise), Pulsator and sample lists within ~5 s, or at once
      with ↻. Unplug + ↻: it disappears (a selected one stays, shown as gone). No selection changes; no traffic.
- [ ] BUG-06: three columns — AP above an empty zone (left), empty centre, two IPs (right). Open AP Details: only the
      AP zone grows into the empty zone below; the IP column, its separator and the centre do not move; no Workspace
      scroll bar. Close Details: everything is back exactly. Repeat several times: no drift. Restart: the saved layout is
      the base one.
- [ ] Same with an IP in the zone below the AP: nothing moves; the AP zone shows its own scroll bar.
- [ ] BUG-03: dividers above / between IP widgets move down to the tallest widget's useful height (no clipped header or
      controls); stacked widgets scroll inside their zone.
- [ ] Drag a separator while AP Details are open: the zones show the saved layout during the drag; after release the
      edit is kept and the AP zone borrows again.
- [ ] BUG-05: detached IP / AP / Probe Launcher / sample windows: dragging the bottom edge snaps back to the content
      height (no empty band); expanding IP details refits it; width beyond 420 DIPs is refused for IP. Pulsator: height
      can grow (chart), and is restored at restart. Mixed DPI / monitors: windows stay in the work area.

## 38. Phase 6.5-r5.2 — Module Experience (Simple / Advanced)

- [ ] AP, IP, Probe Launcher and Pulsator headers show the sliders button (tooltip, Tab + Enter/Space work); the sample
      module has none.
- [ ] A new IP / Pulsator / fresh install starts Simple. Upgrading from r5.1 settings: every existing module keeps its
      full (Advanced) view.
- [ ] Two IP instances in different modes: restart → each keeps its own mode (docked and detached).
- [ ] IP: type an address (draft), start monitoring, switch modes several times: the draft and the monitoring are kept,
      nothing is applied; stop monitoring from Simple. Unplug the cable: Simple shows "Last known — link down".
      Copy buttons copy the address, subnet, gateway and DNS.
- [ ] AP: the dial follows the RSSI in dBm (not the quality %); disconnected → no value.
- [ ] Probe Launcher Simple: one satellite per shared stream (more than 12 → "+N"), flashes only when a probe is sent;
      Windows animations off → no flash; pause / resume all works from Simple.
- [ ] Pulsator: Simple hides edit / statistics; a running Pulsator keeps running across switches.
- [ ] Switching modes with AP in the Workspace: only local adaptation (r5.1), nothing else moves; restart → base layout.

## 39. Phase 6.5-r5.2.1 — Module Polish & Interaction Fixes

Automated tests cover the view-model rules (draft / apply intent, source resolution, rebinding, stale-read drop, version
source). The items below need a real Windows machine (WPF rendering, interaction, animation, native WLAN).

- [ ] AP: Classic monitoring on Ethernet, Wi-Fi associated → the AP shows the Wi-Fi AP (Auto → Wi-Fi). Unplug the
      cable / switch Classic between Ethernet and Wi-Fi several times: the AP keeps working, no restart.
- [ ] AP: Wi-Fi off / on, disassociate / reassociate: "Not connected" then the AP again; no stale RSSI / SSID / BSSID;
      the roam count does not increase for a reconnection to the same AP.
- [ ] AP: USB Wi-Fi adapter — plug: listed (↻ or within ~5 s); select it explicitly; unplug: "Wi-Fi 2 — not present",
      the built-in Wi-Fi is NOT used; plug back: it resumes. Restart: the choice is kept.
- [ ] AP Simple: SSID line distinct from the AP name; dial in dBm; "No access point" when not associated.
- [ ] IP Simple: rows aligned, separators discreet, copy buttons work. Double-click the address / subnet / gateway / DNS
      and also Tab to ✎ + Enter: inline editor opens with focus; Enter / Escape / clicking elsewhere closes it and
      applies nothing. A changed value shows "→ draft"; Apply / Discard appear only then. Review & apply… shows the review
      with the adapter and the changes; cancelling writes nothing. Discard: draft back, Windows unchanged. Switch to
      Advanced: the same draft is there. On a DHCP interface the notice says it would become static.
- [ ] Probe Launcher Simple: constellation turns slowly, labels upright and readable, no clipping at 12 streams; the
      flash happens only when a probe is sent; Windows animations off → still; minimised / hidden → no CPU from it.
- [ ] Footer: "Version 6.5-r5.2.1".

## 40. Phase 6.5-r5.3 — Theme Engine & Theme Gallery

Automated tests cover the theme format, validation, contrast arithmetic, collections, persistence, fallback, resource
completeness, the absence of hard-coded colours in views, global mode and names. CI does **not** render WPF: every item
below needs a real Windows machine.

- [ ] Each theme (Upper Deck, Clear Lab, Crystal Blue): Dock, Workspace (zones, empty zones, separators, drag preview),
      every module docked and detached, Simple and Advanced, Probe Manager, AP History, IPv4 review dialog, Settings,
      tooltips, combo boxes, text boxes, disabled and focus states, charts, gauges, the dial, orbit and emission flash.
      Text readable everywhere; nothing keeps the previous theme's colours.
- [ ] Apply a theme while monitoring runs, with an IP draft edited and a Pulsator running: nothing restarts, the draft
      and the selected adapters stay; no extra traffic.
- [ ] Hidden and minimised modules, then shown: in the new theme. Restart: the theme is kept.
- [ ] Theme Gallery: docked / detached / recalled; compact size scrolls inside; the active mark moves; Restore default.
- [ ] Import an exported theme; import a broken file (message, nothing changes); export over an existing file (Windows
      asks); duplicate an official theme; remove the active personal theme (Upper Deck applied).
- [ ] Global sliders: mixed modes → click → all Simple; right-click choices; hidden modules follow; closed modules stay
      closed; header toggles still work per module.
- [ ] Dock: no tile squares; shown modules accent with a subtle glow, hidden ones grey; Pulsator / Launcher dots still
      show activity; hover and keyboard focus visible; tooltips after ~1.5 s; small screens and 125 / 150 / 200 % DPI.
- [ ] Names: WiFi Comms, IP Navigator (with interface), crosshair and palette icons.
- [ ] Windows animations off: no orbit motion; software rendering: no glitches.
- [ ] Footer: "Version 6.5-r5.3".

## 41. Development: Ship Update

- [ ] Without `Update-EvaPulse.ps1` next to EvaPulse.exe: no Ship Update button.
- [ ] With it: button → confirmation → EVA Pulse closes, a console shows installed → available version; confirm: the
      new build is installed and EVA Pulse reopens with the same layout and settings; decline: it reopens unchanged.
- [ ] On a computer without GitHub CLI: the script installs it (winget) and opens the sign-in once; next time it skips.

## 42. Phase 6.5-r5.4 — Space Shipyard

CI tests the editor's rules (draft isolation, overrides, validation, save / update / export, the reversible test, state
preservation). Real rendering, pickers, keyboard and DPI need Windows:

- [ ] Open from the Gallery (button, card "Edit in Space Shipyard"), from Modules; window resizable; two columns wide,
      one column narrow and when docked; local scrolling; keyboard reaches every control (Tab, sliders with arrows).
- [ ] Colours: swatch selects; the HSL picker and the hex box change the colour; Required / Override / Derived words;
      derive again; revert; a contrast problem is listed and blocks Save / Test.
- [ ] Previews follow at once (sliders smooth), in all three source themes; orbit still with animations off.
- [ ] Test on Workspace: every window, detached ones included, takes the draft; Stop from the editor, the Gallery banner
      and the Dock TEST button; choose a theme in the Gallery during a test: it wins; close the editor during a test:
      back to the saved theme; restart during a test: the saved theme.
- [ ] During a test: IP draft, adapters, modes, monitoring, Pulsator and history unchanged; no layout drift after
      several radius / spacing changes.
- [ ] Save an official copy, update it, Save & apply, Export and re-import (overrides kept), duplicate names.
- [ ] Probe Launcher orbit tracks visible in Clear Lab and Crystal Blue.
- [ ] Pulsator adapter selector shows the interface (also after refresh / replug).

## 43. Phase 6.5-r5.4 addendum — bounded Workspace

- [ ] Reproduce Kura's case: drag a large module window into a narrow zone. The Workspace stays inside the window (no
      global scroll bar); the zone borrows from an empty neighbour, or its module scrolls inside the zone with the note.
- [ ] Edit layout: drag separators in and out repeatedly; the canvas never grows; the zone shrinks back.
- [ ] An older settings file saved with an oversized layout (6.5-r5.3-ship1): loads inside the window; separators move.
- [ ] Two monitors with different resolution / scaling / taskbar side: move, maximize / restore, resize; every zone
      reachable; back on the first monitor the layout is as before (no drift).
- [ ] Space Shipyard test with large radius / spacing: no growth, nothing clipped, back after Stop.
- [ ] Stacked modules in a constrained zone: all reachable by scrolling; headers and grips usable.

## 55. Phase 6.5-m5.1 — long sessions, one CSV, readability

Close EVA Pulse first. Use a **separate test folder** (your normal recordings are not touched):
1. `EvaPulse.exe --recordings "D:\EVA test" --synthetic-session 8` → OK → after about 10 s: "Done: 225 200 measurements…".
   Then `--synthetic-session 72` (about 1–3 min). Trying `--recordings "%LOCALAPPDATA%\Clearcomputing\EVA Pulse\Recordings"
   --synthetic-session 8` is refused.
2. `EvaPulse.exe --recordings "D:\EVA test"` → Recorded sessions…: the header shows the test folder. Select the 72 h
   session: the window stays responsive; the chart shows the **whole 72 h** (dates on the axis, e.g. "Tue 01 Dec 08:00");
   "drawn as … buckets" is stated; figures (whole session) show ~2.07 M sent in total.
3. Near the end: **Last hour** → the 1500 ms spike (2 min before the end), the 45 s link-down band (10 min before the end)
   and the Internet failure burst (5 min before the end) are visible; zoom **+** until "Every attempt shown". Pan ◀ fast
   several times: no freeze; the last request wins. The pause (40 %) and the writer gap (75 %) show no line across them.
4. Switch Latency / Jitter / Loss on the whole session and zoomed: values stay plausible, failures stay marked.
5. Figures table: all columns readable (no "…"), aligned; untick "visible window" → whole session; Loss / p95 present.
6. Readability in **Upper Deck, Clear Lab, Crystal Blue** and a custom theme: list names, selected row, focus, incident
   rows and disabled buttons are legible; hover a disabled Rename on a recording session: the reason is shown.
7. **CSV…** (whole session): one `.csv` file only, opens in Excel, rows = sent total. **Complete CSV archive…** (visible
   window): one `.zip` with measurements / events / outages / gaps.csv. Cancel a whole-session export with **Cancel**:
   "nothing was written", no file. **Export .evapulse…** on the 72 h session: refused with the reason (too large);
   on the 8 h session: written, re-import works.
8. **PNG…** at 100 %, 150 % and 200 % display scaling, light and dark: title, time range, legend, y-axis with unit and the
   full bottom time labels are visible and not clipped.
9. The live Pulsator timeline still shows "−1 min … now" (unchanged).
10. Retention (known, reported): do not use your real folder for synthetic data; protect real event sessions.

## 54. Phase 6.5-m5 — Session Manager / historical review

Keep the existing `EvaPulse.recordings.db` (from m4 / m4.1). Use synthetic or your own test data; do not commit
customer screenshots.
1. **Before the first launch of m5**, copy the database aside. Open **Recorded sessions…** from a Pulsator menu: the
   list shows the m4 / m4.1 sessions newest first, nothing is sent, no Pulsator starts, the file is unchanged
   (no `.v1.bak` yet). On a computer with no recordings: "No recordings yet…" and no `Recordings` folder is created.
2. Press **● Rec** once on a Pulsator: the recorder upgrades the database to schema 2 and writes
   `EvaPulse.recordings.db.v1.bak` first. The previous sessions are still listed, unchanged.
3. **List:** search (part of a name, the interface), filter (state, origin), sort (oldest, name, longest), **Load
   more** past 100. Local times shown; the live recording shows *Recording* and refreshes without freezing the window.
4. **Review** the m4.1 test session (and one longer than 15 min if you have one): whole session shown; zoom − +,
   ◀ ▶, *Whole session*; Latency / Jitter / Loss; *Full range*; probe toggles. Spikes, failures (red), outage bands,
   writer gaps and context changes appear; no curve is drawn across an outage. Per-probe figures change with the
   window; an outage period shows no loss.
5. **m4 session with duplicated outage rows (§53):** the incidents list shows each row as stored, labelled *legacy m4
   row, end not recorded* and/or *possible legacy duplicate*; nothing is merged. Close and reopen: still unchanged.
6. **Actions:** rename; protect → Delete is disabled; unprotect → Delete asks first; Cancel keeps it; OK removes it.
   A session still recording cannot be renamed, deleted or exported (CSV / PNG of its snapshot are allowed).
7. **Export .evapulse…** to a folder you choose; replacing a file asks first. **Import .evapulse…** of that file: a new
   session marked *imported*, same figures and timeline as the original, original untouched. Import a damaged copy
   (truncate it in Notepad): "Import refused, nothing was added" and the list is unchanged.
8. **CSV…** (whole session, then *visible window only*): four files open in Excel with correct columns, decimal
   points and UTC times; a session named `=1+1` stays text. **PNG…**: the visible timeline with axes and legend, sharp
   at 100 % and 150 % display scaling, in light and dark themes.
9. Session Manager window: theme-aware, resizes cleanly, closes with the main window; recording and monitoring
   continue while it is open.

## 53. Phase 6.5-m4.1 — Black Box acceptance hotfix (fresh retest, no reset)

Keep the existing `EvaPulse.recordings.db` (nothing is migrated or rewritten). Use **new** test recordings:
1. **Rec** on a running Pulsator: recording starts at once, red "● REC 00:0x"; no panel opens; nothing else moves.
   Menu → **Record options…**: a small overlay under Rec (name, pre-roll); Escape / click outside closes it; Enter
   starts. Same in Simple, Advanced, docked and detached.
2. **Disconnect test:** while recording, unplug the cable (or disable the adapter) ~25 s, reconnect, wait for the
   probes, then **■** stop. With EVA Pulse closed, on a copy of the database:
   `SELECT start_utc, end_utc, kind, end_kind, end_reason FROM outage WHERE session_id = '<new session id>';`
   → exactly **one** row, `end_kind = Restored`, duration ≈ the interruption.
3. **Stop while down:** start a recording, disconnect, stop the recording while still disconnected → one row,
   `end_kind = ObservationEnded`, reason "recording stopped while the interface was still down"; reconnect.
4. **No Open row in finalized sessions:**
   `SELECT COUNT(*) FROM outage o JOIN session s ON s.id = o.session_id WHERE s.state = 'Finalized' AND o.end_kind = 'Open' AND s.start_utc > '<time of this retest>';` → 0.
5. **Boundary:** `SELECT COUNT(*) FROM session_measurement sm JOIN measurement m ON m.id = sm.measurement_id JOIN session s ON s.id = sm.session_id WHERE sm.preroll = 0 AND m.sent_utc < s.start_utc;` for the new sessions → 0.
6. Kill EVA Pulse during a recording with the cable unplugged → reopen: that session is Interrupted and its outage row
   stays Open (end unknown).

**m4 rows already stored** (before m4.1) are left as they are. They can be recognised: several `outage` rows of one
session whose `start_utc` differ by less than a few milliseconds come from one interruption (distinct real outages are
at least one interface read — ≈ 1 s — apart). Within such a group the Restored row carries the observed end; its Open
siblings are duplicates, and which kind came last is not recorded. A repair is **proposed, not implemented**: an explicit,
reversible step that would move those siblings to a separate table and keep the Restored row (awaiting Eva / Kura).

## 52. Phase 6.5-m4 — Pulsator Black Box / Recording

0. Before any recording: `%LOCALAPPDATA%\Clearcomputing\EVA Pulse\Recordings` does **not** exist, even after
   opening Pulsators, Play, mode / theme / layout changes and a restart.
1. **Normal session:** Play, **● Rec** → name proposed and editable, pre-roll unticked → Start: red **● REC mm:ss**,
   the folder and `EvaPulse.recordings.db` appear. 2 min later **■ Stop recording**.
2. **Record while stopped:** Stop monitoring, Record: state says "monitoring stopped: nothing measured until Play"; no
   probe starts (Probe Manager / Pulse Core counters unchanged). Play, then Pause 30 s, Resume, Stop recording.
3. **Disconnect / reconnect** during a recording (cable or adapter disable 20 s), then Stop recording.
4. **Pre-roll:** after 2 min of monitoring, Record with pre-roll ticked.
5. **Two Pulsators** on the same interface recording at once; one stops, the other continues.
6. **Restart:** quit EVA Pulse while recording → it closes within ~3 s; reopen: nothing records by itself.
   Kill EVA Pulse (Task Manager) while recording → reopen, record once more (the killed session becomes Interrupted).
7. **Verify stored records** (optional, with any SQLite browser, EVA Pulse closed): `session` (states Finalized /
   Interrupted, end reasons, UTC times), `measurement` (no RTT on failures, none 0), `session_measurement` (shared samples
   once, two attributions), `event` (pause / resume / failures / link), `outage` (the 20 s span), `gap` (normally empty).
8. **Faults:** make the database read-only (file properties) and Record → visible message, monitoring continues; restore.
9. Simple and Advanced, docked and detached, Upper Deck / Clear Lab / Crystal Blue, 100 / 150 / 200 % DPI.

## 51. Phase 6.5-m3.2 — signature instrument & outage visibility

1. **Disable / re-enable the adapter** (Settings or `ncpa.cpl`) while a Pulsator runs on it, ~20 s: within ~1–2 s the
   three lights turn red with "Adapter unavailable — probe unavailable, no measurement", Simple shows "ADAPTER
   UNAVAILABLE · n s" under "—", Advanced shows the red badge; the timeline shows the red dotted rail and band for the
   whole interval with "ADAPTER UNAVAILABLE · 20 s". After re-enabling: green dashed end line, hover says when the
   probes answered again. No red diamonds unless real pings failed. Note whether Windows reports it as link down first.
2. **Unplug / replug an authorized test cable** 20 s: "LINK DOWN"; same checks.
3. **Wi-Fi** disassociate / reassociate: "WI-FI DISCONNECTED".
4. **Pause** during an outage: the span ends (grey dotted, "observation ended"), lights neutral; Play while still down:
   a new span "earlier start not observed". Stop: nothing red. Sleep / resume: no red span for the sleep.
5. Block only 1.1.1.1: red diamonds (hover: Internet ×N), no rail, lights per measured health.
6. Simple ≈ 320 × 210: lights evenly spaced, the arcs frame the numeral (not a gauge), lifeline readable; Upper Deck,
   Clear Lab, **Crystal Blue** (contrast), custom theme, 100 / 150 / 200 % DPI, docked and detached.
7. Advanced detached without saved geometry: ≈ 660 × 460, chart ≈ 200–260 DIP; resizing grows / shrinks the chart
   first; no main scroll bar; themed check boxes and Incidents toggle (no white native controls).

## 50. Phase 6.5-m3.1 — Pulsator readability & incident timeline

1. Advanced, Play on Ethernet. Untick **Upstream**: its curve disappears, its row keeps updating, alerts unchanged;
   untick all three → "All series are hidden…", event ticks remain. Restart the app: the choice is kept.
2. Add a spike (e.g. a large download): Auto keeps the normal curve readable, ▲ at the spike with its peak on hover,
   "▲ N ms clipped"; **Full range** shows it whole. Loss metric stays 0–100 %. Freeze / Live, period, mode keep the
   choice.
3. Open a probe's details in a small window: no main scroll bar; the chart shrinks, details scroll with the thin
   themed bar (no white native bar).
4. 1h period right after Play: ⓘ says "monitoring started later"; after > 15 min: the memory note.
5. Unplug the cable 5 s: red marks (hover ×N), "Ethernet link down / up" (detected by a 1 s read), **Incidents (1)**:
   "Observed local Ethernet link loss (not necessarily an unplugged cable)", duration, recovery.
6. Wi-Fi Pulsator: roam between two APs of one SSID → "Access point changed (roam)"; switch SSID; disconnect →
   "reason not reported", last RSSI. With location privacy denied: no Wi-Fi event (not a fake disconnection).
7. Switch the adapter DHCP ↔ static (IP Navigator) while monitoring: addressing / address / gateway / DNS events,
   correlated (not causal) in a following incident.
8. Block 1.1.1.1 only (firewall): incident "Only the Internet target failed…"; a single lost ping: "Transient".
9. Keyboard: Tab to a row checkbox (Space toggles), to **Incidents**, arrow keys in the list. Narrator reads them.

## 49. Phase 6.5-m3 — Pulsator visual refit & timeline

- [ ] Simple, detached: about 232–280 DIP wide, natural height (no blank area under the lifeline), header usable;
      three lights breathe slowly (not blinking), Internet ms readable, lifeline shows the three series. Docked in a
      small zone: same, no clipping.
- [ ] Advanced: exactly three rows (destination, current, jitter, loss) under the lights; a row opens details &
      settings (edit works with an unavailable target); chart fills the remaining height; resize both axes; narrow →
      toolbar wraps, nothing clipped; Workspace does not grow.
- [ ] Switch Simple ⇄ Advanced (header and Dock global switch) while monitoring: no restart, history kept, open edit
      kept, window size policy changes (Simple compact / Advanced stretch).
- [ ] Timeline: Latency / Jitter / Loss (units, tooltip definitions); 1m / 5m / 10m / 1h (1 h shows the 15-min note);
      ◀ ▶ − +; Freeze keeps the view while monitoring continues (not Pause), Live returns; Pause / Play / unplug /
      sleep / address change → gaps, gray / amber ticks, no line across; block 1.1.1.1 → red tick then green.
- [ ] Health: lights green / amber / red / gray as defined; tooltips and screen reader say the state; reduced motion
      (Windows "Animation effects" off) → static halos; minimized / hidden Pulsator → no CPU from breathing.
- [ ] Notifications: off by default; enable alerts + sound / flash / shake / recovery on Internet, block it → one sound,
      3 taskbar flashes, lights shake once; no focus change; no repeat within 30 s; Acknowledge; unblock → recovery.
- [ ] Themes: Upper Deck, Clear Lab, Crystal Blue, a custom theme — series colours, lights and halos readable (no
      neon on light themes); DPI 100 / 150 %, two monitors.
- [ ] Previous unconfirmed checks (§44–§48) remain open.

## 48. Phase 6.5-m2 — Pulsator Intelligence

CI proves the rules on fakes only: real routing, ICMP TTL handling, DNS binding, power events and WPF rendering need
these checks (authorized test machine; no customer data in screenshots).

- [ ] Open a Pulsator, leave it stopped 2 min (Wireshark / Resource Monitor): no ICMP, no DNS from it. Switch Simple /
      Advanced, change theme: still nothing.
- [ ] Play on Ethernet: Gateway = the router; Upstream shows "discovering…" then an observed hop (TTL n, "not proof of
      the provider"); Internet 1.1.1.1. Wireshark: ≤ 14 TTL-limited echoes to 1.1.1.1 from the Ethernet address, then
      none until a context change / Rediscover.
- [ ] Network whose first hops do not answer (filtered): Upstream *Unavailable* with the reason, no loss counted;
      manual upstream target works.
- [ ] Two NICs (Wi-Fi + Ethernet) and a VPN: a Pulsator on Wi-Fi never sends discovery / probes through Ethernet or
      the VPN (route mismatch → nothing sent, reason shown); several gateways on one NIC → the one Windows uses.
- [ ] Host name as Internet target (e.g. a public name): resolved through the interface's DNS (Wireshark: query from
      that interface), "name → address" shown; an unknown name → *Unavailable*.
- [ ] DNS check on Gateway (resolver = router) with a query name: genuine DNS queries, not pings.
- [ ] Pause / Play, unplug / replug, change Wi-Fi network while running: discovery waits ~2 s after the change, runs
      once, old hop dropped; paused → nothing new.
- [ ] Alerts: enable on Internet with threshold 50 ms and failures 3; block 1.1.1.1 (firewall rule) → *ALARM* after 3
      failures, Acknowledge, unblock → *Recovered*; Pause during the alarm → alarm cleared, no recovery claim.
- [ ] Sleep / resume with a running Pulsator and IP Navigator: no burst after resume, a gap (new segment) instead of
      loss, alerts not raised by the sleep.
- [ ] Classic monitoring with an explicitly chosen adapter whose route goes elsewhere (VPN full tunnel): nothing sent,
      route reason shown; automatic adapter unchanged.
- [ ] Previous unconfirmed checks (§44–§47, overlay sizing) remain open.

## 47. Phase 6.5-r5.4.4 — IP Navigator Configuration Overlay

CI proves the view-model rules only; everything below needs a real Windows check (use an authorized test interface).

- [ ] DHCP switch on a DHCP interface: overlay beside the IP Navigator ("DHCP → Static", "Keep current settings",
      amber lease notice); no before/after table; Force Apply → UAC → interface keeps its address and all DNS servers
      (compare `ipconfig /all` before/after, including more than two DNS servers if the network gives them).
- [ ] Switch back: "Static → DHCP", Apply → lease read back (or "no lease yet" if none); no false lease claim.
- [ ] Simple / Advanced: change the address → overlay shows only the changed rows; Check → short line then rows
      appearing; with a known device on that address → conflict (reply / host refused) and only Force Apply; with a free
      address → "No conflict detected (not a guarantee)" and Apply. Off-subnet address → checks skipped, nothing sent
      (optional: Wireshark on the interface during Check, and nothing during Force Apply).
- [ ] ARP qualifiers: an address just pinged (in the neighbour cache) → "ambiguous"; behind proxy ARP if available.
- [ ] Check on an open overlay: the window grows downward in place (no scroll bar); it moves up only at the
      bottom of the screen.
- [ ] Force Apply during a running Check: no further probe, the write happens once; Cancel / Escape / × never write.
- [ ] Placement: docked and detached IP Navigator near each screen edge (right, left, bottom), second monitor with
      another DPI, small screen → overlay stays on screen, scrolls inside, actions reachable; no Workspace shift.
- [ ] Follow: move / resize the detached window, dock ↔ detach while open, hide Workspace / tray, minimize → overlay
      follows, hides with it, or closes without writing; never above unrelated applications; no taskbar button.
- [ ] Two IP Navigator instances: one overlay at a time, the other's draft kept; themes (official and custom) readable.
- [ ] Failure paths: cancel UAC → "Nothing was changed", overlay stays open; unplug the interface before Apply →
      refused, nothing written.
- [ ] Previous unconfirmed checks (§44–§46) remain open.

## 46. Phase 6.5-r5.4.3 — DHCP switch

- [ ] IP Navigator on a DHCP interface: switch green; click → review shows a fixed IP with the same address, mask,
      gateway and DNS; confirm → the interface keeps its address (no drop beyond the reconfiguration), switch grey.
- [ ] Click again → review "Return to DHCP"; confirm → DHCP lease obtained, switch green.
- [ ] Cancel at the review: nothing changes. Without admin rights / write service: switch disabled with its tooltip.
- [ ] Interface with only 169.254.x.x: the editor opens on the draft and asks for an address.

## 45. Phase 6.5-r5.4.2 — window fit and compact Workspace

- [ ] Detached Pulsator, tall and narrow (Crystal Blue and one dark theme): header and buttons fully visible (the
      controls wrap to two lines when narrow), the chart reaches the bottom of the window, no pale band below it.
- [ ] Pulsator / Probe Launcher made lower than their content: they scroll inside; made larger: they fill. Width cannot
      go below the module's useful minimum.
- [ ] A saved too-tall / too-narrow Pulsator (edit the settings file or resize then restart) comes back inside the work
      area at a usable width.
- [ ] Pulsator selector shows the selected interface after: opening, restart, Refresh interfaces, unplug / replug,
      choosing another interface; the status line and the box always agree.
- [ ] IP Navigator / WiFi Comms / Gallery: still content-fit height, width only; Space Shipyard: three columns, both
      axes; docked modules unchanged; r5.4.1 top / bottom bands still do not resize content-fit modules.
- [ ] Workspace: no instruction band; `?` tooltip after ~1.5 s (mouse and Tab focus); `!` appears only when a zone
      really lacks room, tooltip explains, click enters Edit layout; Edit layout toggle themed in every theme (no white
      button), its guidance text visible while editing.

### 45-C. Developer transparency prototype (optional, developer only)

- [ ] Without `EVA_PULSE_DEV_WINDOW_OPACITY`: every window opaque, DWM border and rounded corners as in r5.4.1.
- [ ] `set EVA_PULSE_DEV_WINDOW_OPACITY=0.85` then start EVA Pulse from that console: detached IP Navigator shows the
      desktop through its panel surface; text, fields and buttons readable and opaque; edge visible; drag, resize width,
      pin, minimize, close, re-dock, theme change, DPI 100 / 150 %; note smoothness while moving / resizing.
- [ ] Other modules, the Dock and the Workspace stay opaque with the variable set.

## 44. Phase 6.5-r5.4.1 — window chassis and Space Shipyard studio

- [ ] Detached WiFi Comms, IP Navigator, Probe Launcher, Pulsator, Gallery, Space Shipyard in each official theme: one
      thin edge like the Pulse Dock, rounded corners on Windows 11, no side bands, header aligned; compare with the Dock.
- [ ] IP Navigator / WiFi Comms / Gallery: top and bottom edges do not resize (no resize cursor, no glimpse); left / right
      and the side corners resize the width; Simple / Advanced, draft rows and data changes still refit the height.
- [ ] Probe Launcher, Pulsator, Space Shipyard: resizable on both axes; heights kept after restart.
- [ ] Drag, pin, minimize / restore, recall, close, dock / undock, monitor change and DPI 100 / 150 %: unchanged.
- [ ] Space Shipyard opens in three columns on a normal desktop; narrower window → two, then one column; actions always
      visible; main colours visible, groups expand; problems summary expands; preview and Test on Workspace as before.
- [ ] Bounded Workspace (r5.4) still holds with detached / re-docked modules.

