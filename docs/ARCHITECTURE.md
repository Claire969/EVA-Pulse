# EVA Pulse — Architecture

Status: **Phase 6 of V0.1** (1: statistics — 2: monitoring engine — 3: diagnostics and event log — 4: Windows integration — 5: settings and persistence — 6: graphical interface).
Sections marked *planned* describe approved design not yet implemented.

## Layers

```
EvaPulse.App (net10.0-windows, WPF)      Phase 6
   views (XAML), LatencyChart (DrawingVisual), tray icon, composition root
   │  binds to
   ▼
EvaPulse.Presentation (net10.0, no WPF)  Phase 6
   MainViewModel, SettingsViewModel, pure mappers, chart model and decimation
   │  reads immutable snapshots (UI refresh ~10 Hz, independent of sampling)
   ▼
EvaPulse.Platform.Windows                Phase 4
   IcmpProbeService (IcmpSendEcho2Ex), DnsProbeService (UDP + TCP fallback),
   NetworkAdapterService, NetworkConfigurationService, WirelessInformationService,
   PublicIpService, JsonSettingsService
   │  implements Core abstractions
   ▼
EvaPulse.Core (net10.0, no Windows/WPF)
   Models · Collections · Statistics · Configuration   Phase 1
   Monitoring (MonitoringEngine, ProbeRunner, ProbeSchedule) Phase 2
   Diagnostics (ProbeAssessor, DiagnosticEngine), Events (EventLogService)  Phase 3
```

Rule: `EvaPulse.Core` never references WPF or Windows APIs, so all monitoring logic is
unit-testable with simulated probes.

## Core models (Phase 1)

| Type | Purpose |
|---|---|
| `ProbeKind` | Gateway / Internet / Dns |
| `ProbeOutcome` | Final outcome of one request. No "pending" value: in-flight requests have no outcome. |
| `ProbeResult` | One completed request: context ID, sequence number, monotonic send/complete times, outcome, RTT, origin. The constructor rejects an RTT on outcomes where the target did not answer, and requires one where it did — timeouts can never be represented as zero latency. |
| `MonitoringContext` | Kind + adapter + source address + target (+ DNS name) + interface-binding guarantee, with a unique ID. |
| `Reading<T>` | Value + provenance (`Measured`, `Estimated`, `Configured`, `Simulated`, `Unavailable`). |
| `SampleOrigin` | `Network` or `Simulated`; simulated samples are flagged in snapshots. |
| `MonitoringSettings` | Settings and defaults from the specification, with validation. |
| `IMonotonicClock` | `Stopwatch`-based monotonic time for scheduling/latency; wall clock for display only. |

## Outcome classification

| Outcome | Success | Target responded | Failure | Counted |
|---|:-:|:-:|:-:|:-:|
| Success (ICMP reply / DNS NOERROR) | ✔ | ✔ | | ✔ |
| DnsNameError, DnsServerFailure, DnsRefused, DnsOtherResponseError, DnsTruncatedTcpFailed | | ✔ | ✔ | ✔ |
| Timeout, IcmpUnreachable, LocalError | | | ✔ | ✔ |
| Cancelled | | | | ✘ |

"Target responded" is what separates **DNS server responsiveness** from **DNS resolution success**
(Requirement 4). For ICMP the two columns are identical.

## StatisticsEngine

One engine per `MonitoringContext`. Thread-safe (a single `System.Threading.Lock`).

### Request lifecycle

1. `TryRegisterSent(seq, sentAt)` before sending. Sequence numbers strictly increase.
   Returns `false` when `MaxOutstandingRequests` (in flight + awaiting ordering) is reached:
   the slot is counted as **skipped** and nothing is queued.
2. Exactly one `RecordResult(result)` per registered request.
3. `CancelAllPending()` on Stop / adapter change.

Invariant, always: `Sent = Completed + Cancelled + Pending + AwaitingOrdering`.

### Out-of-order responses (Requirement 1)

With overlapping requests, #5 can succeed before #4 times out. Results are held in a
sorted buffer and **applied in send order** as soon as every earlier request has completed
or been cancelled. Jitter and consecutive-failure runs are therefore computed in send
order. `Latest` (current response time) is updated immediately on arrival, keeping the
highest sequence number. Duplicate, unknown and foreign-context results are rejected and counted.

### Session vs rolling (Requirement 2)

* **Session** — running totals (`LatencyAccumulator`, O(1) memory) updated as each result is
  applied. Never derived from the sample buffer, so eviction cannot change them.
* **Rolling** — recomputed on demand from the bounded `RingBuffer<FinalizedSample>` for requests
  *sent* within the last `RollingWindow`. If a sample inside the window has been evicted, the
  snapshot sets `RollingWindowTruncated = true` instead of silently reporting a shorter window.

### Calculations

All latency arithmetic uses integer ticks (100 ns).

* Min / max / average — over samples with a target response time.
* **Failure %** = `Failed / Completed × 100`. Pending and cancelled requests are excluded.
  For DNS, this is the **DNS query failure** rate, not ICMP packet loss.
* **No-response %** = `(Completed − TargetResponses) / Completed × 100`.
* **Jitter** = mean absolute difference between consecutive response times, in send order,
  within the session or within the rolling window:

  ```
  jitter = Σ |RTTᵢ − RTTᵢ₋₁| / (n − 1)
  ```

  where RTT₁..RTTₙ are the successive samples that carry a response time; failed requests
  between them are skipped (the pair is formed with the previous successful sample).
  Null when n < 2. For DNS, "response time" includes error responses (NXDOMAIN, SERVFAIL...),
  because they measure server responsiveness.

### Bounded memory

* Sample buffer: `StatisticsOptions.For(interval, timeout, window, history)` sizes it as
  `ceil(max(history, window) / interval) + 64`, capped at 100 000. Default 200 ms / 15 min → 4 564.
* In-flight limit: `clamp(2 × ceil(timeout / interval) + 2, 4, 256)`. Default 200 ms / 1000 ms → 12.

### Context isolation (Requirement 6)

An engine accepts only results whose `ContextId` equals its context. A change of adapter,
source address, target, DNS name or binding guarantee — and any reconnection — creates a new
context with a new ID and a new engine, so a late result from the previous network is rejected.

## MonitoringEngine (Phase 2)

```
MonitoringEngine ──(one Session at a time)──┬── ProbeRunner Gateway ─┐
   ▲ INetworkStateSource.StateChanged       ├── ProbeRunner Internet ├─ ContextRun ── StatisticsEngine
   │ IProbe × 3 (platform or simulated)     └── ProbeRunner DNS ─────┘   (one per MonitoringContext)
```

### Abstractions

| Type | Role |
|---|---|
| `IProbe` | `ExecuteAsync(ProbeRequest, CancellationToken) → ProbeResponse`. Must honour the request timeout and cancellation, be safe to call concurrently, and stay read-only. `Origin` flags simulators. |
| `ProbeRequest` | Context (target, source address, adapter, DNS name), sequence number, timeout. |
| `ProbeResponse` | What the probe observed. Factories forbid a response time without a target answer. |
| `INetworkStateSource` / `NetworkState` | Selected adapter: connected, source IPv4, gateway, DNS servers, binding guarantee. |
| `ProbeTargetResolver` | Settings + state → `ProbeTarget`, or an idle reason (disconnected, no gateway, no DNS server). |
| `TimeProvider` | All timers and timestamps (monotonic). `TimeProviderMonotonicClock` adapts it for statistics. |

### Scheduling — no cumulative drift

`ProbeSchedule`: slot *n* is due at `anchor + n × interval` on the monotonic clock, never at
"previous send + interval". Lateness (timer resolution ≈ 15.6 ms on Windows, thread-pool delay,
slow probes) therefore never accumulates. If the loop is late by one interval or more (system
sleep), missed slots are skipped and counted (`MissedSlots`) — no burst of catch-up requests.

### Request execution

Each slot: register in the context's `StatisticsEngine` (refused → *skipped*, nothing queued),
then start the attempt **without awaiting it**, so a slow target never delays its own schedule
or the other probes.

| Situation | Recorded outcome |
|---|---|
| Probe reports a response within the timeout | that outcome and response time |
| Probe reports a response time above the timeout | `Timeout` (late reply) |
| Probe reports a timeout / ICMP error / local error | that outcome, no response time |
| Probe exceeds timeout + 250 ms (hard deadline) | `Timeout`; call cancelled; `AbandonedAttempts` + 1 |
| Probe throws | `LocalError`; `ProbeExceptions` + 1 |
| Stop, disconnection or context change while in flight | `Cancelled` — never loss |

An abandoned probe call's token source is disposed only once the call really ends, and its
exceptions are observed.

### Bounded concurrency

In flight + awaiting ordering ≤ `clamp(2 × ceil(timeout / interval) + 2, 4, 256)` per probe
(12 at the defaults, 22 at 100 ms / 1000 ms). There is no request queue anywhere.

### Lifecycle

* One session at a time: `StartAsync` returns `false` while running (concurrent calls are serialised).
* `StopAsync` (idempotent): unsubscribes from network events, cancels the session, waits for every
  loop and every in-flight request, records them as cancelled, disposes all token sources.
  When it returns, no probe call is started anymore and no timer is left.
* `DisposeAsync` stops, then refuses new sessions.
* Settings are fixed for a session; changing them = Stop + Start.

### Network changes and context isolation

* **Disconnection** → every probe becomes `Idle (NetworkDisconnected)`; current contexts end;
  in-flight requests are cancelled; no request is sent and no sample is produced.
* **Reconnection** → always new contexts, even with identical addresses.
* **Configuration change** (adapter, source address, gateway, DNS server) → only the probes whose
  `ProbeTarget` changed get a new context.
* In-flight results always go to the `StatisticsEngine` of the context they were sent in, so
  results of an ended context can never reach the new one. Snapshots show the last ended
  context's statistics while idle, flagged `StatisticsFromEndedContext`.

### Events

`SessionStarted`, `SessionStopped`, `ContextStarted`, `ContextEnded` (with reason), `ProbeIdle` —
raised outside internal locks; subscriber exceptions are swallowed. Consumed by the event log in Phase 3.

## Diagnostics and event log (Phase 3)

### In one paragraph

Every UI refresh, the `DiagnosticEngine` looks at the three probes and answers two questions,
shown separately: **what did we measure?** (per probe: responding, degraded, not responding...)
and **what does it probably mean?** (one overall diagnosis). The `EventLogService` writes down
only what *changed*, so a 2-hour outage is a few lines, not 36 000.

### Step 1 — Measured status of each probe (`ProbeAssessor`)

Evaluated top to bottom, first match wins. Thresholds come from settings
(3 consecutive failures, 5 %, 20 samples, 60 s window).

| Measured status | When |
|---|---|
| Disabled / Stopped / Idle | Probe off, monitoring stopped, or nothing to probe (disconnected, no gateway, no DNS server) |
| Waiting for data | No result yet |
| **Probe error (local)** | Last 3 requests could not even be sent from this computer, or the probe implementation stopped returning. *Not packet loss.* |
| **Not responding** | No answer to the last 3 requests |
| **DNS resolution failing** | DNS only: last 3 queries failed, but the server did answer (SERVFAIL, REFUSED...) |
| **Degraded** | ≥ 5 % of the requests sent on the network failed in the last 60 s, with at least 20 requests |
| **Responding** | Otherwise |

Local errors are counted apart (`LocalErrors`, `NetworkFailurePercent`), so a problem on this
computer can never make the network look lossy.

### Step 2 — Unified truth table (`DiagnosticEngine.Decide`)

G = Gateway, I = Internet, D = DNS. **Up** = responding or degraded. **Down** = not responding.
**DNS reachable** = the DNS server answers, even with errors. Rules are checked in order.

| # | Situation | Diagnosis shown | Kind |
|---|---|---|---|
| R1 | Monitoring stopped | Monitoring stopped | fact |
| R2 | No probe enabled | No probe enabled | fact |
| R3 | Adapter reports no connection | **Network disconnected** | fact |
| R4 | A probe cannot send requests | **Probe error on this computer** (not packet loss) | fact |
| R5 | No probe has a verdict yet | Collecting data | fact |
| R6 | G down, I down, DNS not reachable | **Possible local network issue** | hint |
| R7 | G down, I down, DNS reachable | **ICMP may be filtered** | hint |
| R8 | G down, but I up or DNS reachable, DNS fine | **Gateway may not respond to ping** (ICMP probably filtered; not proof the gateway is fully healthy) | hint |
| R9 | G down, nothing shows the network works | **Possible local network issue** | hint |
| R10 | I down, DNS not working — G up | **Possible Internet connectivity issue** | hint |
| R10b | I down, DNS not working — G not measured | **Possible connectivity issue** | hint |
| R11 | I down, DNS works | **Internet target may filter ping** | hint |
| R12 | DNS server silent, the rest works | **Possible DNS issue** | hint |
| R13 | DNS server answers but cannot resolve | **Possible DNS issue** | hint |
| R14 | Everything answers, some probe degraded | **Connection degraded** | fact |
| R15 | Everything measured answers | **Network operational** | fact |

*Facts* are measured or reported by Windows. *Hints* are probable causes and are always worded
"Possible…", "…may…" or "…probably…" — a test checks all 729 combinations for this.
When the gateway does not answer ping but traffic demonstrably passes (R8), the gateway is
treated as working for the DNS rules, so a DNS failure is never hidden behind it.

### Event log (`EventLogService`)

* Levels: Information, Success, Warning, Error. Timestamps stored in UTC, shown in local time.
* Records **transitions only**: monitoring started/stopped, network disconnected/reconnected,
  probe targets (with a warning when routing through the adapter is not guaranteed), probe paused
  (no gateway / DNS server), probe failure detected / restored, DNS failure detected / restored,
  degraded / back to normal, local probe errors, overall diagnosis changes, system resume.
* **Anti-flood**, three rules:
  1. *Coalescing* — the same event again within 2 s with nothing in between is one occurrence
     (e.g. "Network disconnected" reported by the three probes at once).
  2. *Grouping* — the same event again within 60 s increments the count of the existing line
     (a flapping link gives "×25", not 50 lines).
  3. *Bounding* — at most 500 lines (configurable); the oldest are dropped and counted.
* Thread-safe (one lock, subscribers notified outside it; a faulty subscriber cannot break it).
* Time windows use the monotonic clock: deterministic under test, immune to clock changes.

### Sleep, resume and misbehaving probes

* **Schedule gap**: when a probe loop wakes up ≥ max(2 s, 5 intervals) late, the engine raises
  `ScheduleGap`; the log shows one neutral "Monitoring was paused … (scheduling gap)" line.
  Skipped slots are not loss. Since Phase 4 an OS resume is only reported from the native signal.
* **Failures spanning a suspend**: a failed attempt that lasted longer than timeout + 250 ms + 2 s
  cannot be judged (the computer was asleep or frozen): it is recorded as *cancelled*, not loss,
  and counted in `SuspendedAttempts`. Real answers are never reclassified.
* **Abandoned probe calls are capped** at the in-flight limit. A probe implementation that ignores
  cancellation can hold at most *limit + in-flight* tasks; then the probe stops sending
  (`SendingSuspended`, slots skipped) and is diagnosed as a local probe error.
* **Stale statistics**: when a context ends or monitoring stops, the snapshot keeps the last
  figures but sets `StatisticsStale` and `StatisticsEndedAtUtc`, so the UI shows them greyed and dated.

## Windows integration (Phase 4)

### Projects

```
EvaPulse.Core                 net10.0          logic, models, DNS codec (no Windows API)
EvaPulse.Platform.Windows     net10.0-windows  real Windows services (this phase)
EvaPulse.SmokeTest            net10.0-windows  command-line test on the real network
```

### Services

| Service | How | Notes |
|---|---|---|
| `WindowsNetworkAdapterService` | .NET `NetworkInterface` + `GetBestInterface` | Default view hides non-IP pseudo-interfaces (NDIS filters); `GetAllAdapters` for an advanced view. Ethernet / Wi-Fi / other, Up/Down, MAC, link speed, default-route adapter; IPv4/IPv6 + prefix, gateways, DNS, DHCP enabled and server |
| `WindowsNetworkStateSource` | `NetworkChange` events, 500 ms debounce, 15 s safety refresh | Raises only when something relevant changed (`NetworkStateMapper.SameNetwork`) |
| `WindowsPowerEventSource` | `PowerRegisterSuspendResumeNotification` (callback, no window) | **Real** suspend/resume signal → `SystemSuspending` / `SystemResumed`; resume restarts all contexts |
| `IcmpProbe` | `IcmpSendEcho2Ex` (IPv4), `Icmp6SendEcho2` (IPv6), event-based async | Source-bound; 1 ms RTT resolution; buffers freed only when Windows completes |
| `DnsProbe` | UDP socket bound to the source, TCP on truncation | Random ID; only our ID + question from the server accepted; RCODE → outcome |
| `WindowsWirelessInformationService` | `wlanapi.dll` (`WlanQueryInterface`, `WlanGetNetworkBssList`) | SSID, BSSID, quality, RSSI measured or estimated, channel, frequency, band, standard, PHY rates |
| `PublicIpService` | HTTPS to api.ipify.org, socket bound to the source, no proxy | Disabled by default; on demand only; 5 min cache; ≥ 30 s between requests |

### Interface binding — never a silent fallback

* Every probe sends **from the selected adapter's address** (IPv4, or its global IPv6 for IPv6 targets).
* Windows uses the *strong host* model by default: a packet with source address X leaves only
  through the adapter that owns X, or the send fails. A failure is recorded as a **local error**,
  never as success through another adapter and never as packet loss.
* If the adapter has no address of the target's family, the probe is idle
  (`NoIPv6Address`) instead of using another adapter.
* Targets must be **IP literals**: a host name would require a DNS lookup that could use any adapter.
* Limitation, stated in the UI: weak-host-send can be enabled per interface by an administrator
  (`netsh interface ipv4 set interface … weakhostsend=enabled`); EVA Pulse does not read that flag.
  Public IP: the HTTPS connection is bound, but the name api.ipify.org is resolved by Windows.

### ICMP outcomes

| Windows result | Outcome |
|---|---|
| `IP_SUCCESS` | Success, RTT in ms (0 = under 1 ms) |
| `IP_REQ_TIMED_OUT` | Timeout |
| Destination/host/protocol/port unreachable, TTL expired, bad destination (ICMP error from the network) | IcmpUnreachable |
| No route, bad source, no resources, general failure, refused before sending | **LocalError** (not loss) |

### DNS outcomes

| What happened | Outcome |
|---|---|
| NOERROR | Success (resolved) |
| SERVFAIL / NXDOMAIN / REFUSED / other RCODE | Server answered, resolution failed (responsiveness ≠ resolution) |
| Datagram with another ID, another question, or from another host | Ignored; keep waiting |
| TC bit, TCP answer received | Outcome of the TCP answer, `DnsUsedTcp` |
| TC bit, TCP failed | DnsTruncatedTcpFailed (server did respond) |
| Nothing before the timeout | Timeout |
| ICMP port unreachable (Windows "connection reset") | IcmpUnreachable |
| Cannot bind or send (address gone, no route) | **LocalError** |

### Wi-Fi provenance

| Value | Measured when | Otherwise |
|---|---|---|
| RSSI | `wlan_intf_opcode_rssi` succeeds | **Estimated** from quality (0 % = −100 dBm … 100 % = −50 dBm), labelled |
| Band | BSS centre frequency known | Estimated from channel only for Wi-Fi 5 or older (6 GHz channel numbers overlap 2.4 GHz); else unavailable |
| SSID / BSSID | Windows returns them | Location privacy: explanation shown, values unavailable (never invented) |

### Sleep: real signal vs timing gap

* `SystemResumed` comes only from the native Windows notification.
* A `ScheduleGap` (loop woke up late) is logged neutrally: "Monitoring was paused for …
  (scheduling gap)". It is no longer called a resume (design review, Phase 3).

## Settings and persistence (Phase 5)

### Where the file lives (`SettingsLocator`)

| Order | Situation | File used |
|---|---|---|
| 1 | `EvaPulse.settings.json` exists next to EvaPulse.exe | That file (portable). If the folder is read-only, changes apply to this session only and the user is told. |
| 2 | `%APPDATA%\Clearcomputing\EVA Pulse\settings.json` exists | That file |
| 3 | EvaPulse.exe folder writable | New portable file next to the executable |
| 4 | Otherwise (documented fallback) | New file in AppData |

No registry, no admin rights, no credentials, no telemetry. Public IP and audible alerts are off by default.

### Format (`SettingsJson`, schema version 1)

Human-readable, indented JSON with sections `adapter`, `targets`, `intervals`, `probes`, `display`,
`diagnostics`, `alerts`, `publicIp` and a `schemaVersion`. Comments and trailing commas are tolerated
(hand-edited files on site).

* **Field by field**: each value is accepted only if the settings stay valid; a wrong value (250 ms
  interval, host name as target, text instead of a number…) falls back to its default with one
  plain-English warning, without discarding the other fields.
* **Unknown fields are preserved** when saving.
* **Versioning**: documents without `schemaVersion` are version 0 and migrated in memory (fields are
  identical to v1); a newer version is read but protected from overwriting.
* **Adapter identity**: the stable Windows interface GUID; the name is stored as a display hint only.

### Safe save (`SettingsService`)

1. Validate; invalid settings are never written.
2. Write `….tmp-<guid>` in the same folder and flush it to disk.
3. Replace the file in one operation (`File.Replace`), keeping the previous version as `.bak`.
4. On any failure: delete the temporary file, keep the original untouched, return a clear message
   ("changes apply to this session only"). Saving never throws.

| Load status | Settings used | File |
|---|---|---|
| NotFound | defaults | nothing is created until the user saves |
| Loaded | file values (invalid fields → defaults + warnings) | normal |
| Migrated | converted values | rewritten in the new format at next save |
| Corrupt (not JSON, > 1 MB) | defaults | kept; renamed `.corrupt-yyyyMMdd-HHmmss` before the next save |
| NewerVersion | known values | **protected**: saving requires explicit confirmation |
| Unreadable (locked, denied) | defaults | **protected**: saving requires explicit confirmation |

### Applying changes (`SettingsChanges`)

| Change | Impact | What happens |
|---|---|---|
| Chart history, audible alert, public IP option | DisplayOnly | Nothing restarts |
| Failure threshold, degraded %, minimum samples | DiagnosticsOnly | New `DiagnosticEngine`; measuring continues |
| Targets, intervals, timeout, probes on/off, statistics window | RestartMonitoring | `MonitoringEngine.RestartAsync`: stop (in-flight cancelled, not loss), start a new session with new contexts |
| Adapter | ChangeAdapter | Select the adapter in the network source, then restart |

Invalid settings are rejected **before** stopping, so a bad change never interrupts monitoring.
Statistics measured with different settings are never mixed. One "Settings changed: …" line is logged.

### Saved adapter missing (`AdapterSelection`)

The saved GUID is matched case-insensitively, never by list position or name. If it is absent, EVA Pulse
says so ("The saved adapter "USB Ethernet" is not present. Temporarily monitoring Wi-Fi; your saved
choice is kept.") and uses the automatic choice without overwriting the saved one.

## Graphical interface (Phase 6)

### Projects and threading

- `EvaPulse.Presentation` (net10.0, no WPF, no NuGet): view models, small MVVM base (`ObservableObject`,
  `RelayCommand`, `AsyncRelayCommand` without re-entry), pure mappers. Fully unit-tested on any OS.
- `EvaPulse.App` (net10.0-windows): XAML views, `LatencyChart`, `TrayIconManager`, composition root (`App`).
- A `DispatcherTimer` calls `MainViewModel.Tick()` every 100 ms on the UI thread. `Tick` only reads the
  engine snapshot and new chart samples; anything slow (adapter list, IP configuration every 10 s, Wi-Fi every
  1 s, opt-in public IP) runs with `Task.Run`, and the result is published by reference and taken with
  `Interlocked.Exchange` on the next tick. The UI thread never waits for the network.

### Window sections

| | Section | Source |
|---|---|---|
| A | Header: logo, status, session duration, Start / Stop / Settings / Quit | `MainViewModel` |
| B | Adapter selector (standard list, "Show all interfaces" advanced list) | `AdapterChoices`, `SelectedAdapter` |
| C | Wi-Fi details with provenance (measured / estimated badge / unavailable in grey with reason) | `DetailMapper.Wifi` |
| D | Adapter and IP configuration, public IP ("Off" unless enabled) | `DetailMapper.AdapterAndIp` |
| E | Gateway / Internet / DNS cards: current reading, rolling window, current context, local errors apart | `ProbePanelMapper` |
| F | Latency history chart, history choice, series toggles, legend | `LatencyChart` + `ChartDecimator` |
| G | Diagnosis banner: headline, explanation, "Measured" or "Probable cause — not a certainty" | `DiagnosticBanner` |
| H | Event log, newest first, with repeat counts | `DetailMapper.LogLine` |

States never shown as healthy by default: "Collecting data" (cyan, info) until the first results; stopped →
"Monitoring stopped"; disconnection → "<adapter>: disconnected" in red; figures from an ended context or a
stopped session stay visible in grey with "Previous connection — as of HH:mm:ss" / "Monitoring stopped — as of
HH:mm:ss". A missing saved adapter is reported in a warning bar; it is never silently replaced. Settings
messages (recovery, newer file, read-only folder, save failures) appear as warning bars and in the log.

### Latency chart

- One `DrawingVisual`, redrawn when the data, the time window, the size or a toggle changes (≈10 Hz while
  monitoring); bounded history (`ChartSeries`, 9 200 points per probe ≈ 15 min at 100 ms).
- `ChartDecimator`: one column per device-independent pixel with min, max, entry and exit values, so a single
  spike among thousands of samples stays visible.
- The line is broken on loss, local error, context change and on gaps longer than 2.5 sampling intervals.
  It never interpolates across missing data and never plots a timeout as 0 ms.
- Markers: loss / timeout red at the top; DNS error answers amber at the top (plotted at their response time);
  local errors amber at the bottom (not loss); dashed vertical line at a new connection.
- Y scale: 1/2/5×10ⁿ ms with 10 % headroom (minimum 5 ms), 5 labelled ticks; X labels −history … now.

### Notification-area icon

- Icons from the project icon pack (`Assets/Icons`, WPF resources, 16–256 px frames): `EvaPulse_Active`
  (cyan, operational), `EvaPulse_Degraded` (amber), `EvaPulse_Error` (red, problem), `EvaPulse_Stopped` (grey:
  stopped, collecting data, nothing to monitor). Loaded once at the notification-area size and cached; disposed
  after the `NotifyIcon`. Colour is never the only signal: the tooltip starts with the diagnosis headline
  (collecting, disconnected, stopped, degraded…). If a resource cannot be read, a drawn heartbeat of the same
  colour is used instead.
- `EvaPulse.ico` is the executable icon (`ApplicationIcon`) and the window icon.
- Quick View = the native tooltip (Windows limit 127 characters): diagnosis, adapter and Wi-Fi summary
  (SSID, band, channel, signal), local / public IP, gateway and Internet latency and loss while monitoring.
  Least important lines are dropped first. Built from data already on screen: no extra probe.
- Double-click opens the window. Menu: Open, Start/Stop monitoring, Copy IP address, Quit.
- Closing the window (X) hides it; monitoring continues and a one-time balloon says so. Minimizing keeps the
  taskbar button. Quit stops monitoring, disposes the view model (engine, pending probes) and the ICMP, WLAN,
  power and network-change resources, removes the icon and exits. Windows sign-out does the same.
- Single instance per user session (named mutex).

### Splash screen

`Assets/Splash/Splash.png` (approved artwork, resized to 836 × 470) is a WPF `SplashScreen` item: the generated
`Main` shows it before WPF initialises and it closes automatically when the main window has loaded. No
artificial delay. The artwork contains "V0.1.0" as text: replace the image when the version changes. The window
footer reads the version from the assembly.

### Settings window

Nothing changes until Apply. Parsing and `MonitoringSettings.Validate` errors are listed and the window stays
open. Apply uses `SettingsChanges` (restart only when needed), then saves. A protected file (newer version,
unreadable) is overwritten only after an explicit Yes; on No the settings apply to the session only and a
notice explains it. "Reset to defaults" keeps the monitored adapter.

### Accessibility

Keyboard: Tab order follows the layout, access keys (Alt+S Start, Alt+T Stop, Alt+G Settings, Alt+Q Quit), F5 Start,
Shift+F5 Stop, Ctrl+, Settings; visible focus border on buttons. Screen readers: `AutomationProperties.Name`
on commands, selectors and the chart. DPI: PerMonitorV2 manifest, vector logo, chart text rendered with the
monitor's pixels-per-dip.

## Modular workspace and Access Point module (Phase 6.1)

### Workspace

- Three zones: Left and Right (top row) and Bottom, separated by `GridSplitter`s (mouse or arrow keys).
  Sizes are stored as shares (`leftFraction`, `topFraction`), clamped to 15–85 %, applied as star sizes, so
  the layout follows the window; minimum zone sizes 240 × 150 px (bottom 120 px).
- A module moves by drag and drop (⠿ handle) or with its ⋯ menu ("Move to Left / Right / Bottom").
  Empty zones stay visible as drop targets. "Reset layout" restores the default (Access Point left, bar,
  sound off).
- The Phase 6 dashboard is hidden, not removed: the "Classic view" check box in the header shows it
  (adapter selection, probe cards, chart, event log). Header commands and the tray icon are unchanged.

### Persistence (settings file, independent sections)

`SettingsService.SaveSection(current, name, node)` replaces one top-level section and saves the file with
the current monitoring settings unchanged, so no restart is ever triggered. Monitoring saves keep the
sections. Names used by the monitoring settings are refused. Protected files (newer version, unreadable) are
overwritten only after an explicit Yes, asked at most once per session; otherwise changes stay in memory.

```json
"workspace":    { "version": 1, "leftFraction": 0.5, "topFraction": 0.7,
                  "modules": [ { "id": "accessPoint", "zone": "left", "style": "bar", "sound": false } ] },
"accessPoints": { "version": 1, "counters": { "Ruckus": 2 },
                  "known": [ { "bssid": "aa:bb:cc:dd:ee:ff", "vendor": "Ruckus", "organization": "Ruckus Wireless",
                               "number": 1, "alias": "Stage left", "firstSeen": "…", "lastSeen": "…",
                               "ssid": "EventNet", "vendorPending": false } ] }
```

### Module 01 — Access Point

- Source: the Wi-Fi sample the main view model already reads every second in the background
  (`WlanQueryInterface` current connection). No active scan; nothing on the UI thread. Windows may refresh
  the signal value less often than once per second (driver / scan cache): the "Updated" time shows when
  the sample was read, and the manual checklist verifies the real cadence.
- Identity: alias (editable, ≤ 40 characters, keyed by BSSID), manufacturer, original BSSID, SSID.
  Automatic names "<Brand> AP NN" are numbered per manufacturer, assigned once and never reused.
  Different BSSIDs are never grouped. Records are created only for connected BSSIDs (at most 1 000,
  oldest unnamed first).
- Manufacturer: IEEE Registration Authority listings in `MacVendors\` next to the executable
  (`oui.csv` 24-bit, `mam.csv` 28-bit, `oui36.csv` / `iab.csv` 36-bit), longest prefix first. Locally
  administered and multicast addresses are never resolved ("Unknown"). Best effort: the organization that
  registered the prefix, not the model. No Internet lookup. Without the files every AP is "Unknown AP NN";
  records first seen without the database are resolved once when it is installed.
- Signal: Windows signal quality 0–100 % drives both styles (horizontal bar, 240° speedometer gauge), with a
  450 ms eased transition. Colours describe the signal only: ≥ 70 % green, 40–69 % amber, < 40 % red. RSSI is
  shown as text with an "estimated" badge when derived from the quality.
- AP changes (`RoamingTracker`): the first association is not counted; a different BSSID with no
  disconnection observed between two samples is "AP change"; after a disconnection, reconnecting to the same
  BSSID is not counted and reconnecting to another one is counted as "Reconnected to another AP". Times are
  sample times (≈ 1 s resolution), not measured interruptions. Samples without Wi-Fi details (privacy
  settings) are not treated as disconnections. A notification shows previous → new names for 5 s; the event
  log records each change; optional system sound, off by default. The count restarts when the adapter changes.
- Responsive: below 300 × 330 px the details are hidden; below 240 × 260 px the gauge shrinks. The AP name and
  the signal value always stay visible; the content scrolls rather than overflowing.

## Phase 6.1 refinement — toolbar, compact module, read cycle, history

- **Palette.** `WorkspaceViewModel.Palette` lists module tiles (`ModuleTile`: id, name, availability,
  place command). A tile is available only while its module is hidden, so a module can never be added twice.
  Click / Enter adds it to its last zone; drag drops it in a zone. `Hide` removes a module from the zones
  without touching monitoring.
- **Zone visibility** (superseded in Phase 6.3, see Dynamic Workspace). `LeftVisible` / `RightVisible` / `BottomVisible` were true when a zone held a module or
  while `IsPlacing` (any module or tile drag). The view collapses hidden zones (zero size, no splitter, no
  minimum) and gives a lone zone its whole row or column; saved shares only change when two zones are
  visible.
- **Wi-Fi cadence.** `MainViewModel.WifiInterval` = module setting (1 / 2 / 5 / 10 s, default 2). One read at
  a time in the background (`_wifiBusy`). Read state for the strip: *Waiting* (progress = time since the
  request ÷ interval), *Reading* (a read has taken > 1 s), *Error* (exception or `WifiStatus.Error`; values
  stay those of the last successful read), *Stale* (no success for max(3 intervals, 5 s)). Slower cadence
  means coarser roaming detection: a change is seen at the next read, and A → B → A within one interval is
  invisible.
- **AP History.** `AccessPointSessionHistory` (Core) keeps one `AccessPointVisit` per connected BSSID: first /
  last seen, associations (first association, AP change or reconnection to it), reads, measured RSSI
  (strongest, arithmetic mean of dBm), estimated RSSI kept apart, missing reads counted. Up to 200 BSSIDs
  (least recently seen dropped), cleared when the adapter changes, not saved. It keeps running while the
  module is hidden or monitoring is stopped (Wi-Fi reads do not depend on probes). Aliases stay in the
  persistent directory.

## Phase 6.1 final refinements — vendor initialization, Edit layout, signal movement

- **Manufacturer database.** `MacVendorStore` (Core, behind `IMacVendorStore`) owns the IEEE listings on disk.
  Read order: `MacVendors` next to `EvaPulse.exe` (where the build copies the files, where the manual updater
  writes, and where `Launch-EVA-Pulse.bat`'s executable looks), then
  `%LOCALAPPDATA%\Clearcomputing\EVA Pulse\MacVendors`; the first complete valid set wins, a partial set is
  loaded as *Incomplete*. Each file is validated (exact IEEE header, expected registry in every row, assignment
  length, minimum rows: 10 000 MA-L, 1 000 for the others), so an HTML error page or a truncated file is never
  loaded. `DownloadAsync` writes `*.download` files with `IVendorFileDownloader` (Platform.Windows
  `HttpVendorFileDownloader`: HttpClient, HTTPS only, User-Agent, system proxy, 120 s timeout, 64 MB cap),
  validates all four, then replaces the installed files (`File.Replace` / `Move`) and writes `SOURCE.txt`
  (SHA-256 of each listing). Any failure — offline, HTTP error, timeout, invalid content, read-only folders,
  cancellation on Quit — deletes the temporary files, keeps the existing data and returns a plain-English
  reason. `VendorDataViewModel` (Presentation) loads in the background at start-up, shows the banner when data
  is missing / incomplete / failed, downloads only on request and hands each new database to
  `MainViewModel.UseVendors`, which re-resolves records seen without data (or still "Unknown") and never
  changes aliases.
- **Edit layout.** `WorkspaceViewModel.IsEditingLayout` makes the three zones (and therefore both splitters)
  visible whatever they hold; the view shows each zone's usable size. Not persisted. (Phase 6.3 replaces the
  splitters and `SetSizes` with drawn separators; see Dynamic Workspace.)
- **Signal movement.** `SignalTween` (Presentation) is a pure, clock-driven ease-out toward the latest sample
  (350 ms): `Retarget` ignores identical targets, starts from the shown position, and `ValueAt` returns the
  target exactly once the duration has elapsed. `SignalVisual` drives it from `CompositionTarget.Rendering`
  only while moving and visible; the gauge's % text and colour come from the sample, the needle and inner arc
  from the tween. The % is Windows' reported link quality (`wlanSignalQuality`) and the dBm the driver RSSI
  (`wlan_intf_opcode_rssi`), read separately: the module records when each last changed so field tests can
  tell a still needle (quality not refreshed by Windows) from a rendering problem.

## Phase 6.2 revision 2 — Module 02: IP Configuration

- **Layers.** Core `Ipv4` (pure): strict parsing (`Ipv4Math`), `Ipv4Snapshot` (+ fingerprint, blockers), `Ipv4Target`,
  `Ipv4Validator`, `Ipv4Diff`, request / result contract, `NetshPlan` (allowlist), `Ipv4ChangeExecutor` (revalidate →
  write → read back → rollback; renew), `Ipv4Status`, `ConflictRules`, `IpProfileBook` (profiles, previous configuration,
  DHCP cache). Platform.Windows `Ipv4`: reader (NetworkInterface + TCP/IP registry + GetIpForwardTable2 + driver class key),
  `NetshRunner`, `ElevatedIpv4Writer`, `ArpAddressConflictProbe`, `WindowsNetworkChangeNotifier`, `DhcpLeaseNative`,
  `DhcpLeaseControl`, `DnsCacheFlusher`. Helper `EvaPulse.NetConfig` (requireAdministrator, one request, exits).
  Presentation `IpConfig`: `IpInstanceViewModel` (+ `RefreshScheduler`, `PingTracker`, `AdapterOperationGate`,
  `DnsFlushCoordinator`, `AddressConflictChecker`), `Ipv4EditViewModel` (review), `IpProfilesViewModel`.
- **Chosen write mechanism.** `netsh interface ipv4 set address / set dnsservers / add dnsservers` with
  `ProcessStartInfo.ArgumentList` (no shell, values from parsed IPAddress / integers only), interface addressed by the
  index resolved from its GUID right before writing. Why: supports DHCP ↔ static and independent DNS modes, no new
  dependency; IP Helper alone cannot toggle DHCP. Alternative kept in mind: WMI `Win32_NetworkAdapterConfiguration`.
- **Request path.** EvaPulse.exe (non-elevated) writes `%LOCALAPPDATA%\Clearcomputing\EVA Pulse\NetConfig\ipv4-<id>.request.json`,
  starts the helper with `runas` and `--request / --sha256 / --result`; the helper checks names, hash, contract, re-reads
  the interface (fingerprint must match), revalidates, refuses unconfirmed risks and complex configurations, runs the plan,
  reads back, rolls back on failure, writes the result (new file only). UAC cancelled (1223), missing helper, timeout and
  invalid results are distinct outcomes.
- **Live refresh.** Each instance is ticked at 10 Hz by the UI timer. Notifications set a flag; the scheduler coalesces
  (150 ms), reads fast (300 ms) for 20 s after a change or while waiting for an address, else every second; one read at a
  time per instance on the thread pool; a generation counter drops results started before an adapter switch. Expected
  visible latency ≈ notification + 150 ms + read + ≤ 100 ms tick; measured value shown in Details.
- **Monitoring interaction.** A write on the adapter used by the global monitoring stops and restarts only that monitoring
  (new contexts); other instances and their pings continue; the instance's own ping samples are reset (not loss).
- **Not done / limits.** No DORA stages (Windows does not expose them); lease times are Windows' registry values; ISP lookup
  not implemented (no provider approved); VLAN only from the driver's configured value.

## Phase 6.2 UI refinement — IPv4 control, validation timing, floating chrome

- **Edit model** (`Presentation/IpConfig/Ipv4Octets.cs`, pure and unit-tested): split / join of four octets, octet
  validity (0–255, 1–3 digits, never clamped), paste normalisation, per-field problems. The WPF control
  (`App/Controls/Ipv4Box.cs`) only moves the caret and exposes one `Text` string bound to the view model.
- **Mask prefix.** Only the mask row converts, and only on paste: `/n` (1–32) → dotted mask. An invalid prefix (`/33`)
  is kept as typed and reported. Typed characters are digits only, so `/` cannot be typed into an octet.
- **Validation timing.** Field problems are computed on every change; a field's message is *shown* once the field has
  been left (`Touch`) or all four parts are present. Cross-field errors from the Core `Ipv4Validator` are shown only
  once the user is editing (touched or dirty). `ApplyCommand.CanExecute = CanWrite && DraftValid`. A clean draft that
  equals the current configuration is "nothing to change" for the Core validator, so Apply stays disabled.
- **Latency.** `RefreshScheduler.Notify` records the first notification of a burst; the read started after it consumes
  that time (`ConsumeNotification`) and the display time of that read gives the figure. Rebind drops a pending value.
  Same monotonic clock on both ends; ordinary polls never measure.
- **Floating chrome.** `FloatingModuleWindow` uses `WindowChrome` (caption 32 DIPs = the module header row; header
  buttons and the adapter list are `IsHitTestVisibleInChrome`). `SizeToContent=Height` is re-applied on
  `IsExpanded`; `MaxHeight` follows the work area of the window's monitor (MonitorFromWindow / GetMonitorInfo,
  converted to DIPs); maximise is reverted. Width and position are persisted; the height follows the content.

## Phase 6.2 UI refinement follow-up — draft initialisation

- `IpInstanceViewModel` keeps one flag, *follow*: the draft is clean and follows the current configuration. It is set
  by Bind (adapter selection) and by **Load current**; it is cleared by any edit, a row action, **Clear all**,
  **Load DHCP** and a profile load. After every read, `SyncDraft` runs only while following:
  1. a usable current configuration (`CurrentValues()`: link up, static or DHCP, primary address) replaces the draft
     when it differs (note: "Draft from the current static configuration / DHCP lease read at …");
  2. otherwise an *empty* draft gets this adapter's cached DHCP lease, labelled history;
  3. otherwise the draft stays empty and the note gives the reason.
  DNS rows come from the static DNS list when DNS is static, else from the effective list; DNS beyond the second and
  the gateway metric are kept by `DraftTarget()` as before.
- `HasUnsavedDraft = dirty || (!follow && draft not blank)` drives the adapter-switch confirmation. Bind always
  starts from an empty draft ("reading the current configuration…").
- Row commands are typed `RelayCommand<DraftField>` (Load current value, Clear, Copy, Restore from DHCP). Row loads
  are disabled when the source has no value; the global loads stay enabled and explain in the status line.
- An empty required row shows "Required." only when the row was left **and** the draft is dirty; clearing a row
  forgets that it was left.

## Phase 6.2.1 package 1 — floating window activation and tray recall

- `IpInstanceViewModel.WindowActivationRequested` is raised only by explicit user actions (Detach). Reads, polls,
  notifications, layout restore (`IsFloating` set directly), Pin and expand never raise it; a docked instance never does.
- `MainWindow.ActivateFloating` defers `FloatingModuleWindow.BringToFront()` to `DispatcherPriority.ApplicationIdle`.
  `BringToFront` shows, restores a minimised window, re-centres it only when its position is on no screen, applies the
  work-area cap and calls `Activate()`; it never sets Topmost.
- Tray routing: `MainViewModel.TrayRecallTarget()` returns the single floating instance, or null (none or several).
  `App.RecallFromTray` → `MainWindow.RecallFromTray` → `BringToFront`, falling back to `ShowMainWindow`. The double-click
  runs inside the shell's notification callback, which is what lets Windows grant the foreground to this process.

## Phase 6.2.2 — Module Manager & Launcher

**Lifecycle (Presentation/Workspace/HostedModule.cs).** `HostedModule` is the base of every instrument
(`AccessPointModuleViewModel`, `IpInstanceViewModel`). It owns placement state (`IsFloating`, `IsMinimized`, `IsPinned`,
`Bounds`, `Placement`), the standard header commands (Settings, ToggleDock / Detach / Dock, Minimize, Pin, Close) and the
events `SettingsRequested`, `DockRequested`, `HideRequested` (Close agreed), `WindowActivationRequested`. Rules:
Minimize only while floating (docked → ignored, command disabled); docking clears Minimize; Pin kept across minimise /
restore and dock / detach; `TryPrepareClose()` lets a module refuse or ask (IP: refused while `IsBusy`, confirmation
when the draft has unsaved edits). Identity: `Id` (stable instance), `TypeId` (stable type).

**Window host (App/ModuleWindowHost.cs).** Owned by `App`, not by the Workspace window: one `FloatingModuleWindow` per
open floating module, from `MainViewModel.OpenModules` and `ModulesChanged`. The window follows `IsMinimized` and
reports Windows' own minimise / restore back. Activation only on `WindowActivationRequested` (deferred to
ApplicationIdle, Phase 6.2.1). Alt+F4 → the module's Close (with its safeguards). Quit closes windows without
releasing modules.

**Persistence.** Workspace section: `AccessPointFloating`, `AccessPointPinned`, `AccessPointBounds` (AP stays a
singleton; `AccessPointVisible` = open) and `ClosedIpInstances` (entries flagged `"closed": true`, at most one per
interface, 16 max). New "desktop" section (`DesktopLayout`): `launcherVisible`, `launcherPinned`, `launcherBounds`,
`workspaceVisible`; `Recovered()` shows the Launcher when both would be hidden. Missing values → defaults (migration
is implicit; no field is renamed). Minimised is a session state and is not saved.

**Ownership of settings.** Module-local: Access Point display style, Wi-Fi read interval, sound, names (workspace
section, AP fields); IP instance adapter, ping target, placement (workspace section, per instance); IP profiles and DHCP
history (ipProfiles section, per interface). Global (unchanged): monitoring targets, intervals, probes, diagnostics,
public IP, Classic view. No setting has two owners.

**Launcher and routing.** `LauncherViewModel` keeps one `LauncherItem` per instrument (AP; open IP instances;
remembered closed IP instances whose interface is present), updated in place. Click → `MainViewModel.ActivateLauncherItem`:
closed → open (floating when the Workspace is hidden), window → `Restore()`, docked → `IsWorkspaceVisible = true` +
`ModuleFocusRequested`. `TrayRouting.Decide(detached, docked, workspaceVisible)` encodes the tray rules;
`MainViewModel.TrayRoute()` applies them to the open modules (minimised windows count as detached).

**Deliberate limits.** Fixed three-zone layout kept. Docked Minimize disabled (not emulated). Several detached
instruments + tray → Launcher, none activated. The Launcher has no taskbar button (tray and Launcher toggle recall it).

## Phase 6.2.2 addenda — Pulse Dock, lazy lifecycle, start-up policy, configuration snapshot

**Names.** UI: Pulse Dock (`LauncherWindow` / `LauncherViewModel` in code) and Pulse Workspace (`MainWindow`).

**Registry and lazy lifecycle.** `ModuleDescriptor.All` describes the instruments (type, name, icon, multiplicity,
capabilities); describing constructs nothing. IP instances are created by `AddIpInstance` (palette, Pulse Dock,
session restore) and disposed by `CloseIpInstance`; nothing keeps a closed instance: Pulse Dock drops its item, the
workspace drops its module, `ModuleWindowHost` unsubscribes it (fixed retention). The Access Point view model stays a
singleton **by design and as a reviewed exception**: it is a light mirror of the shared Wi-Fi reader (no timer, worker,
OS subscription or read of its own; the shared reader and the Classic view need its tracking); its view (the costly
part) exists only while the module is open, and its manufacturer database is read only once it is first opened.

**Start-up policy (`DesktopLayout`, `MainViewModel.StartupLayout`).**
- Fresh start (no settings): `DesktopLayout.Default` — Pulse Dock only.
- Settings without a "desktop" section (before 6.2.2): `DesktopLayout.ForExistingUser` — Workspace at start and
  session restored, i.e. the previous behaviour; persisted as soon as the user changes an option.
- `RestoreLayout` off → `WorkspaceLayout.WithoutPlacement()` (default fractions, zones, windows, pins; preferences,
  identities and ping targets kept). `RestoreSession` off → `WorkspaceLayout.WithoutSession()` (open IP → remembered
  closed placements, Access Point closed). Workspace at start = `StartWithWorkspace || (RestoreSession && WorkspaceVisible)`.
  `Recovered()` shows Pulse Dock when nothing else would be.
- Module preferences are applied when a module is created from the layout (AP style / interval / sound; IP ping target,
  pin, window).

**Configuration snapshot (`ConfigurationSnapshot`).** JSON `{ format: "EvaPulse.Configuration", formatVersion: 1,
createdUtc, monitoring, workspace, desktop }`. `TryParse` refuses empty, over-size (512 KiB), non-JSON, non-object,
unknown format, newer format, missing or invalid monitoring settings; ignored values become warnings in the preview.
`MainViewModel.RestoreConfigurationAsync` / `ResetToDefaultsAsync` → `ReplaceConfigurationAsync`: running IP change →
refused; edited drafts → confirmation; `SettingsService.SaveBackupCopy` ("&lt;file&gt;.before-restore-…" /
".before-reset-…"); `SettingsService.SaveWithSections` writes monitoring + workspace + desktop in one atomic replace
(in-memory sections rolled back if it fails); only then the IP instances are released and recreated, the layout
replaced and the monitoring settings applied (running stays running, stopped stays stopped). Reset keeps the selected
adapter. Not in the snapshot: "accessPoints" (names), "ipProfiles" (profiles, DHCP history), event log, statistics.

## Phase 6.2.2-a3 — module-type tiles, IP flyout, interface icons, tray

- **Module type vs instance.** Pulse Dock shows one tile per module type. A single-instance type (Access Point) is its
  own item; a multi-instance type (IP Configuration) has a tile (count, aggregate mark, last-used recall) and a flyout
  listing its `LauncherItem`s (`LauncherViewModel.IpItems`). A future multi-instance instrument reuses the same pattern
  (tile + item list); nothing else is implemented.
- **Last used.** `MainViewModel` keeps a most-recently-used list of IP instance ids, updated on explicit use only
  (opened, shown again, recalled, chosen in the flyout). `LastUsedIp()` = first id still open, else the first open
  instance; `RecallLastUsedIp()` returns false with none open (the view then opens the flyout).
- **Limits (unchanged).** Concurrent IP instances: one per interface present (no numeric cap). Remembered closed
  placements: at most one per interface and 16 in total (`WorkspaceLayout.ClosedIpLimit`); only those of interfaces
  present are listed.
- **Interface icons.** `AdapterIcons.Classify`: `AdapterKind.Tunnel` (Windows `NetworkInterfaceType.Tunnel` / `Ppp`)
  → VPN / tunnel; `AdapterFilter.IsLikelyVirtual` (existing rule) → virtual adapter; Wi-Fi; Ethernet; otherwise generic.
  No VPN from a friendly name. `IconGeometryConverter` maps the key to the shared geometry.
- **Tray.** `MainViewModel.TrayRoute()` is constant (`TrayTarget.Launcher`); `App.RecallFromTray` shows Pulse Dock only.
  `TrayRouting` and `TrayRecallTarget` were removed.

## Phase 6.2.2-a4 — one Pulse shell

- **Window.** `MainWindow` is the only main window: `WindowStyle=None` (no white title bar), `WindowChrome` with
  `CaptionHeight=0` (the bar moves the window with `DragMove`) and `GlassFrameThickness=0`. Compact:
  `SizeToContent=WidthAndHeight`, `ResizeMode=NoResize`, resize border 0, no taskbar button. Expanded:
  `SizeToContent=Manual`, `ResizeMode=CanResize`, resize border 6, taskbar button. `WindowStyle=None` means there is no
  caption / frame for WPF to add to a content-sized window (the a1 band came from `WindowChrome` + `SizeToContent` with
  the standard window style).
- **Maximize** uses the real `WindowState.Maximized`, kept inside the monitor work area by `WM_GETMINMAXINFO`
  (`MonitorFromWindow` + `GetMonitorInfo`; also the minimum tracking size). A borderless window would otherwise cover
  the taskbar. Expanding from compact chooses the monitor under the Dock (`MonitorFromPoint`), clamps the saved normal
  bounds into its work area (or centres 1280 × 860), then maximizes unless the user left it restored. Re-applying the
  current mode does nothing (no move, no forced maximize on recall).
- **State (one source).** `DesktopLayout.LauncherVisible` = shell shown; `WorkspaceVisible` = expanded. Expanded implies
  shown; hiding the shell collapses it. `MainViewModel.ShowPulseDock`, `ShowPulseWorkspace`, `RecallShellFromTray`;
  `MainWindow.ApplyMode` / `BringToFront` apply them; `App` owns the window, the tray and the module window host.
- **Precedence at start-up** (unchanged rules, one window): Workspace at start = `StartWithWorkspace ||
  (RestoreSession && WorkspaceVisible)`; if so the shell starts expanded and shown, else compact if `LauncherVisible`
  (recovery keeps it shown when nothing else would be). Migration: existing "desktop" sections load with
  `expandedMaximized = true` and no expanded bounds; nothing else changes.
- **Pin** = `Topmost` of the shell in both modes (the user's choice; never used as an activation trick).
- **IP list** (`LauncherViewModel.IpItems`): open instances only; closed placements stay in `Items` / the layout and are
  reused by `AddIpInstance`.

## Phase 6.3 — Dynamic Workspace, drag & detach / redock, unified main menu

### Geometry: `DockTopology` (Presentation, pure, unit-tested)
- **Representation.** A rectangular partition of the work area in shares (0..1). Each `DockSeparator` is
  axis-aligned: `Axis`, fixed `Position`, and two end anchors — `null` (outer edge) or the id of a perpendicular
  separator. Spans are computed from the anchors, so moving a separator moves every end attached to it: connected
  segments cannot drift apart (no gap, no overlap, no orphaned end). This is the single source of truth: zone
  rectangles are recomputed from it (grid cells joined where no separator covers the shared boundary) and checked to
  be rectangles.
- **Rules.** Every end lies on the outer edge or strictly inside a perpendicular separator (T junction); crossings
  are allowed (a full-width cut is one separator even when it borders several zones); no two parallel separators on
  the same line overlap; anchor chains must be acyclic; every zone ≥ 10 % of the width and height
  (`MinimumZoneShare`). Initial capacity: **4 separators** (migrated ones included) and **5 zones**; separators are
  counted as drawn, zones as resulting rectangles. A stroke that would exceed either limit is invalid, never
  truncated.
- **Drawing.** `Draw(x1, y1, x2, y2, tolX, tolY)`: direction = the drag's main axis; the line is at the press point's
  coordinate; each end snaps to the nearest boundary crossing the line (outer edge or perpendicular separator) within
  the tolerance (the view passes ~16 px). An end that is not near a boundary makes the stroke invalid with a reason:
  a partial stroke is never extended silently. Edge-to-edge strokes cross existing separators; edge-to-separator and
  separator-to-separator strokes only divide the intended region.
- **Edits are transactional.** `Draw`, `Remove` and `Move` return a new validated topology or explain why not; the
  current one is kept otherwise. `Remove` refuses while another separator ends on the one removed (the merge would
  not be rectangular). `Move` goes to the requested position or the closest valid one (binary search).
- **Zone identity.** Zones have stable ids (`DockZone`, a string): the fixed layout's `left`, `right`, `bottom`, and
  `zone-N` for new ones. After an edit each former id stays on the new zone it overlaps most (ties: reading order);
  merged-away ids are never reused in the same step. `MapFrom` sends a vanished zone's modules to the zone covering
  most of its former area. Positions are rounded to 4 decimals and rectangles to 6, so recomputation and JSON give
  equal values.
- **JSON.** `topology` object (version 1): separators (id, axis, position, start, end) and zones (id + rectangle,
  used only to match ids on load). Invalid, cyclic or later-version topologies are rejected.

### Layout, migration and persistence (`WorkspaceLayout`, format version 2)
- `Topology` replaces `LeftFraction` / `TopFraction`. Version 1 sections (two shares) migrate to
  `DockTopology.Classic(left, top)`: a full-width horizontal cut and a vertical cut in the top row, zone ids `left`,
  `right`, `bottom` — every live or remembered assignment, preference, AP name and IP profile is kept.
- A corrupt topology falls back to the default zones with a warning; modules are kept. `Clamped()` puts any module
  whose zone id does not exist (hand edit, corrupt file) in `right` when it exists, otherwise in the first zone
  (Access Point: `left`, otherwise the first zone). Save / Restore / Reset configuration carry the topology like any
  other part of the workspace section; the settings service keeps its backups.
- `WithTopology(next)`: the same modules in another topology (zone kept when it exists, otherwise `MapFrom`; stack
  order kept). Only committed edits are saved; previews, the edit mode and the tool are session state.

### Workspace view model (`WorkspaceViewModel`)
- `Zones` (`WorkspaceZone`: id, rectangle, label "Zone 2 — top right", stacked `Modules`, `IsTarget`) and
  `Separators` (`SeparatorHandle`) mirror the shown topology; zone objects and their module lists are reused by id.
  `LeftModules` / `RightModules` / `BottomModules` remain as accessors of the migrated zones.
- Edit layout: `Tool` (`Resize`, `Draw`, `Erase`); `PreviewDraw` / `CommitDraw` / `CancelDraw`; `RemoveSeparator`;
  `BeginResize` / `PreviewResize` / `EndResize(commit)` (live, not saved until release; Escape restores) and
  `NudgeSeparator` (keyboard); `SplitZone` (keyboard / button alternative to drawing); `UndoLayout`;
  `ResetLayout` (asks through `Confirm`). Resizing also works outside Edit layout, as the former splitters did.
- **Undo** is per edit session, bounded to 20 entries, cleared on leaving Edit layout or on a configuration restore.
  It restores zones only: module placements made in between (moves, opens, closes) are not reverted; modules in a zone
  that no longer exists go to the zone covering it. It never reopens a closed module and never touches network
  settings or monitoring.
- **Reset layout** = default zones; open modules keep their zone when it still exists, otherwise go to the default
  zone covering most of it. It no longer resets module options nor reopens a closed Access Point (those are
  configuration changes: main menu > Reset to defaults…).
- Display: once something is docked every zone is shown (an empty zone is an intentional empty area — modules are
  never stretched into it); with nothing docked the empty hint replaces the zones, except in Edit layout or while
  placing a module.
- Modules: "Move to zone" lists `HostedModule.ZoneChoices` (one per zone, current one checked); `MoveTo(zone)` docks a
  floating module there.

### View (`WorkspaceView`, `ShareCanvas`)
- `Controls/ShareCanvas` arranges children by shares (zones with a gap, separators as 10 px handles centred on the
  line), so zones follow resize, maximize and DPI with no pixel state. Below what the smallest zone needs (320 × 140
  px per zone; at least 640 × 360) the area scrolls instead of squeezing zones; zones are never removed because of a
  resize. Docked IP widgets keep the a5 rule (zone width, content height).
- Pencil: a transparent surface over the zones (only while drawing) captures the mouse; the preview is cyan when
  valid, red with the reason in the toolbar when not; release commits only a valid stroke; Escape or a lost capture
  cancels. Separator handles are `Thumb`s (drag, arrow keys, Delete, eraser click).

### Drag & detach / redock (`Views/ModuleDragging`, decisions in `ModuleDrop`)
- Docked grip → OLE drag of the module id. A zone drop moves the instance. After the drag, `ModuleDrop.Decide`:
  Escape → nothing; dropped on a zone → nothing more; released inside the shell window (toolbar, header, gap) →
  nothing; released outside → **Detach**: `Bounds` = saved size (or 340 × 320) with the grip under the point, clamped
  to the work area of the monitor holding the point (`PlaceNear`), then `DetachCommand` after the OLE loop has
  unwound. Pin is kept.
- Floating grip (now hit-testable inside the window caption) → Windows' own move loop (`DragMove`); the zone under the
  pointer is highlighted while moving (`DockTargets`, the registered workspace view); on release `ShouldDock` docks
  into that zone only if the window moved (Escape restores the position) and a visible zone is there. Dragging the
  rest of the header is a plain move. More > Dock / Detach remains the explicit, accessible fallback.
- **OS limits.** WPF reports no drop target for the desktop: "outside" is decided from the cursor position after the
  drag. Pixel → DIP conversion uses the shell's DPI; on mixed-DPI monitors the new window may land slightly off and is
  then pulled into the work area by `FloatingModuleWindow`. With the Workspace maximized there is no desktop to drop on
  (another monitor works).

### Unified main menu
- The Settings tile and the expanded monitoring row are replaced by one ⋯ button in the shared shell header (Pulse
  Dock and Pulse Workspace). Groups: **Monitoring** (status line with session duration, Start F5, Stop Shift+F5,
  Classic view), **Configuration** (Main settings Ctrl+,, start-up options, Save / Restore configuration, Reset to
  defaults with their confirmations), then **Quit EVA Pulse** at the bottom. The status stays visible in the expanded
  footer (read-only, live region). Notices are unchanged. Layout controls stay contextual to the Workspace.

## Phase 6.3.1 — Smart Workspace

- **Root cause of widget migration / flicker during resize.** (1) `AssignIds` matched zone ids by largest overlap after
  every geometry change: during an extreme resize the growing neighbour overlapped the shrinking zone's former area
  more than the shrinking zone itself, so it took that id and the widgets assigned to the id appeared in the
  neighbour; the shrunken zone received a fresh id, i.e. a new empty `WorkspaceZone` host (and the old host was
  cleared and removed) — the disappear / reappear. (2) `PreviewResize` rebuilt and re-synchronised zones on every pointer
  move and `SyncGeometry` reordered `Zones` (container regeneration). ShareCanvas and WPF layout were not at fault,
  except that the canvas reported an 800 × 500 desired size under an infinite (scrolling) constraint.
- **Structural identity.** A zone's key is the separator (or edge) under the middle of each of its four sides. Build
  matches keys first, overlap only for zones whose boundaries changed (draw, remove, merge). A resize keeps every key,
  so ids — and assignments — are invariant. `SyncGeometry` never reorders or recreates zone hosts.
- **Ghost resize.** `BeginResize` captures the baseline topology, limits and the separator's `LegalRange` (two binary
  searches over full validations, once per drag); `PreviewResize` only clamps and publishes `Ghost`
  (`SeparatorGhost`: position, span, blocked, merge); `EndResize(commit)` applies one `Move` (or the merge) if the
  layout did not change meanwhile. Nothing is saved on pointer moves. The view commits only after a real button
  release (a lost capture cancels) and Esc cancels the Thumb.
- **Limits.** `ZoneLimits` (shares) = content minimums of occupied zones (`WidgetMetrics` of the docked widgets: widest
  `MinWidth` + chrome; Σ `MinHeight` + spacing + chrome) and a structural minimum elsewhere (48 DIPs, or 2 % without a
  known area), relaxed to the baseline sizes (`RelaxedTo`) so an already tight layout is legal and can only be relieved.
  `WidgetMetrics`: widths declared per module type; heights measured by `WidgetMetricsProbe` (view) at those widths on
  load / data change / height-only size change; changes under 1 DIP ignored (no feedback loop).
- **Auto Fit** (`AutoFitSeparator`): candidates from `ZonesBeside` — low side: max(zone start + preferred size); high
  side: min(zone end − preferred size); nearest to the current position first (tie: low side); first legal one wins;
  otherwise nothing.
- **Magnetic merge** (`DockTopology.Merge`): remove the source, re-attach every end anchored on it to the target, Build.
  Refused when not parallel / not facing, when a parallel separator lies in the gap, or when validation fails (e.g. a
  perpendicular separator inside the gap would collapse — never deleted silently). Eliminated zones and their
  destinations (`MapFrom`) are reported for the preview. Offered while the pointer is within 12 DIPs of the target,
  kept until 20 DIPs (hysteresis); a resize stopped at its minimum never merges by itself.
- **Capacity and cost.** 16 separators / 32 zones; grid ≤ 17 × 17 cells (union-find), parallel checks O(n²) with
  n ≤ 16; saved lists over 64 separators are rejected before validation. Per drag: ~2 × 24 validations at the start, then
  O(1) per pointer move (plus a merge check when the target changes).
- **Overflow.** `RequiredAreaSize` = max over zones of content minimum ÷ share; the view sets it as the area's minimum, so
  a small window scrolls the whole workspace (dark bars, `IsOverflowing` note) instead of squeezing widgets; zone
  viewers hide their bars (`ScrollBarVisibility.Hidden`: wheel / keyboard / BringIntoView still work).

## Phase 6.3.2 — Dual Mode Experience (superseded by 6.3.2-a1 below for presentation and hosting)

- **Model.** One registry of live widgets (AP singleton, IP instances keyed by adapter), unchanged. Each `HostedModule`
  carries two presentation memories:
  - expanded (Workspace): `IsFloating` (detached vs docked), `ExpandedBounds`, its minimised flag, plus the zone / order
    in `WorkspaceLayout` (topology, ids, constraints — untouched);
  - compact (Pulse Dock): `IsCompactVisible`, compact minimised flag, `CompactBounds`.
  `IsCompactMode` is set for every module by `MainViewModel` (`IsCompactMode = !WorkspaceVisible`, also while the
  shell is hidden). Derived: `IsWindowed` (compact: visible; expanded: floating), `IsMinimized` and `Bounds` of the
  current mode, `Placement` (compact: Visible / Minimized / Hidden; expanded: Docked / Visible / Minimized). Header
  commands use `IsWindowed`; Detach is expanded-only; compact Dock hides the compact window, docks the Workspace memory
  and raises `DockRequested` (the only module path that expands the shell).
- **Writes are mode-owned.** `FloatingModuleWindow` is created for one mode (`IsCompactPresentation`) and writes only
  that memory (`SetWindowBounds(compact, …)`, minimise state ignored when the module is in the other mode). Compact
  changes raise `CompactChanged` → `DesktopLayout.WithCompact` → "desktop" section; expanded writes go to the workspace
  layout as before. No placement field is shared between modes.
- **Hosting.** `ModuleWindowHost.Sync`: (1) close every window that is not windowed in the current mode or belongs to
  the other mode; (2) create the current mode's windows (never activated by the sync itself; explicit actions call
  `RequestWindowActivation`). Right after a switch to compact, step 2 is deferred to Background priority so the first
  placement uses the Dock's final position. Docked views stay in their zones while compact (Workspace collapsed); they
  ignore module events when not visible (settings menu, attention, focus, metrics probe), so only one host is active.
- **Commands.** `ToggleModule` (Pulse Dock tile / flyout row): compact → `ToggleCompact`; expanded → `ActivateModule`.
  `ActivateModule` in compact → `ShowCompact` (never expands). `OpenAccessPoint` / `AddIpInstance` no longer force the
  Workspace memory to "detached" in compact mode; they show the compact window. Asking an open interface again shows it
  (compact) or focuses it in the Workspace (expanded).
- **Placement rules** (`ShellPlacement`, pure): `CollapseTo` (header top-left, clamped in the header monitor's work
  area), `BelowDock` (gap 8, cascade 28, above when below does not fit), `Clamp` (remembered bounds into a work area).
  The App supplies monitor work areas in DIPs (`MainWindow.WorkAreaOf`, `DockBounds`).
- **Persistence and startup.** `DesktopLayout` v2: `Compact` (≤ 64 entries, bounded, invalid entries dropped with a
  warning) and `HasCompactMemory` (false for older sections → derived once from the Workspace memory: detached → shown at
  the same bounds; docked → hidden; persisted lazily on the first compact change). `CompactAtStartup` applies the
  start-up options (session off → hidden; layout off → no bounds). Closing a widget keeps its compact entry hidden.

## Phase 6.3.2-a1 — Independent widgets, smooth shell, separator welding

### One presentation per widget (`HostedModule`)
- State: `_isFloating`, `_isRecalled`, `_isHidden`, `_isMinimized` (+ `IsPinned`, `Bounds`, `Zone`). Derived:
  `IsWindowed` (floating ∧ ¬hidden), `IsDockedPresentation` (¬floating ∧ ¬hidden), `IsDetached` (floating ∧ ¬recalled),
  `IsRecalled`, `IsVisiblyPresented` (shown, not minimised window — or docked while the shell is expanded).
  `Placement`: Hidden / Docked / Minimized / Visible. Every change raises `PresentationProperty` ("Presentation"),
  which `MainViewModel` (IP) and `WorkspaceViewModel` (AP) persist into the layout.
- `IsCompactMode` is only information (set by `ApplyModeToModules`): it never changes a presentation; it decides how an
  explicit `Show()` recalls a Workspace-assigned widget and whether a docked one is seen.
- Transitions (explicit only):

  | From \ action | Detach | Dock / redock / Move to | Hide (toggle) | Show (toggle, tile, flyout, reopen) |
  |---|---|---|---|---|
  | docked | detached window | (zone) | hidden, zone kept | — |
  | detached window | — | docked in zone | hidden (window hidden, kept) | restore + activate |
  | recalled window | — | docked in zone | hidden | restore + activate |
  | hidden, detached | — | docked | — | its window |
  | hidden, Workspace-assigned | — | docked | — | expanded: its zone · collapsed: recalled window |
  | docked, shell collapsed | — | — | — | recalled window (zone kept) |

  Shell expand / collapse / hide / restore: no row applies — nothing changes.
- Family toggle: `MainViewModel.ToggleFamily(family, focus)` — any visibly presented → `Hide()` all; else `Show()` all
  (only `focus` activated). `ToggleIpFamily` = IP instances, focus = last used. AP keeps `ToggleModule`.

### Hosting (`ModuleWindowHost`)
- At most one `FloatingModuleWindow` per open module while `IsFloating`; created once (not for a widget hidden before
  it was ever shown), `HideKeepingPlace` / `ShowKeepingPlace` for hidden ⇄ shown (same HWND), closed only when docked or
  closed. `Sync` is idempotent and re-entrancy safe (bounded re-run). No owner window (no minimise / hide coupling); no
  activation except `WindowActivationRequested` from explicit actions. First placement: remembered bounds clamped to a
  present monitor; none and shell collapsed → `ShellPlacement.BelowDock` (cascade); otherwise centred.
- Late-geometry guard: a window writes `Bounds` only while shown, normal, loaded and its module still windowed (timer
  and closing included).

### Persistence and migration
- `IpInstanceLayout` / `WorkspaceLayout` AP: `Recalled`, `Hidden`, `Minimized` (JSON flags written only when true).
  `WithoutSession` clears hidden / minimised of the remembered closed placements; `WithoutPlacement` clears all three.
- `DesktopLayout` v3: `Compact` is read-only legacy. `PresentationMigration.Migrate` (pure) merges a 6.3.2 file once:
  last shown mode wins (compact last: shown compact window → shown window, recalled for a docked widget; not shown →
  docked stays docked, detached becomes hidden); bounds = displayed memory, else the other; zones / topology / order
  untouched. `MainViewModel` writes a backup (`before-6.3.2-a1`) then both sections in one save; a failed backup leaves
  the file as is (warning). Configuration restore applies the same merge.

### Shell transition (`MainWindow.ApplyMode`)
- Root causes of the 6.3.2 flash: window churn (fixed above), `ShowInTaskbar` toggling on a visible window (WPF hide /
  show), binding-driven work-area visibility out of step with the geometry, multi-step geometry. Now: `ShowInTaskbar`
  constant, compact taskbar button via `ITaskbarList.DeleteTab / AddTab` (best effort, re-applied when shown);
  `ExpandedArea.Visibility` set by code with the geometry; one `SetWindowPlacement` (workspace coordinates = screen −
  primary work-area origin) per switch, managed fallback while hidden / refused.
- Fade: work area only, `DoubleAnimation` on `Opacity` (in 200 ms CubicEase out, out 140 ms ease in) when
  `SystemParameters.ClientAreaAnimation` and render tier 2; collapse completes on the fade's end through a token (a
  toggle back cancels it, nothing moved). `_applying` guards saves during the switch.

### Separator welding (`DockTopology`)
- `Junctions(tolerance)`: (through P, low L, high H) with `L.End == P`, `H.Start == P`, `L ∥ H ⟂ P`, |L − H| ≤ tolerance;
  `IsAligned` below 1e-4. `Reorient(junction)`: T = L with `End = H.End` (keeps L's id), P → P_low (`End = T`, keeps P's
  id) + P_high (new id, `Start = T`); anchors on H → T, anchors on P → the piece under them; built through the normal
  validator; accepted only if the zone rectangles are exactly the same (ids re-attached by rectangle). Separator count
  unchanged. The inverse is `Reorient` on the junction it creates.
- `Crossings()` / `SplitAt(separator, crossing)`: plain crossings (neither anchored to the other); splits one into two
  segments anchored on the other (+1 separator, refused at 16). Same exact-geometry rule.
- Representation unchanged (anchors already express welded / split forms; no cycles possible: the welded separator's
  anchors are L.Start / H.End, perpendicular separators that never end on it). Topology JSON unchanged.
- Editing: `WorkspaceViewModel.PreviewResize` — merge first (unchanged), then collinear alignment snap (8 / 14 DIPs,
  within the legal range) → `SeparatorGhost.Junction`; `EndResize(commit, weld)` aligns (geometry) and, with Shift, welds
  in one `Commit` (one undo step). `ReorientJunction`, `SplitAtCrossing` for the markers (`Junctions`, `Crossings`).

## Phase 6.4 — Pulse Core Engine

### Audit of network probe code (before 6.4)

| Code | What it sends | Recurring? | 6.4 decision |
|---|---|---|---|
| `MonitoringEngine` / `ProbeRunner` (Gateway, Internet, DNS) | ICMP echo, DNS query, own scheduler per probe | yes | **Pulse Core consumer** (`classic:<kind>`) |
| `IpInstanceViewModel` Play / Stop ping | ICMP echo from the instance's address, own 1 s loop | yes | **Pulse Core consumer** (`ip:<id>`, InterfaceConstrained) |
| `AddressConflictChecker` | ICMP + ARP, once before Apply | no (safety check) | stays outside Pulse Core |
| DHCP guards / renew / release | DHCP operations | no | outside |
| `PublicIpService` | HTTPS on demand | no | outside |
| AP widget (`WindowsWirelessInformationService`) | nothing (passive WLAN reads) | polled read | outside; semantics unchanged |
| IP snapshot reads, `NetworkStateMapper` | nothing (OS state) | polled read | outside |

Note from the audit: `NetworkStateMapper` used to report `InterfaceBindingGuaranteed = true` for Classic targets — a
label of the source binding, not a route proof. Removed in 6.4-a1 (always false); the Classic card shows the route
check verdict instead. Classic consumers stay `Automatic` (labelled as before); only
`InterfaceConstrained` consumers rely on the route verifier.

### Structure

```
PulseCore (one per application; MainViewModel owns it, disposed last)
 ├─ streams: Dictionary<PulseStreamKey, PulseStream>
 │    PulseStream : IStatisticsObserver
 │     ├─ ContextRun (MonitoringContext + StatisticsEngine: shared bounded raw history, ordering, in-flight)
 │     ├─ ProbeSchedule (drift-free), AttemptTiming (deadline, suspend), abandoned-call cap
 │     └─ views: PulseConsumerView (own LatencyAccumulator, rolling stats from shared samples, excluded ranges)
 ├─ leases: consumer id → PulseLease (idempotent)
 ├─ scheduler: one loop, RunDue over all streams; NextDue wait, woken on change (ManualScheduling for tests)
 ├─ limits: MaxInFlight (256), MaxInFlightPerInterface (96)
 ├─ IRouteVerifier (Platform.Windows: WindowsRouteVerifier) — optional
 └─ pause: global flag, suspended keys (remembered), consumer pause on the view
```

Lock order: core → stream → statistics → view. A view never calls into statistics while holding its own lock;
statistics call the observer (stream → views) under the statistics lock, and views only take their own lock.

### Stream key and sharing

`PulseStreamKey` = transport (reference identity of the `IProbe`), protocol, adapter id (case-insensitive), source
address, target, timeout, DNS query name (case-insensitive, trailing dot ignored). Two consumers share a stream only
when every field matches — a different timeout or source is a different measurement. The ContextKind (Gateway /
Internet / DNS label) and the consumer's statistics window are **not** part of the key: they belong to the consumer.

### Cadence

Effective interval = min(interval of active, non-paused consumers). When it changes the schedule is re-anchored at
`max(now, lastSent + interval)` — never a burst. Slower consumers:
- `FirstPerInterval` (**default** since 6.4-a1): the first send in each of their own interval buckets is theirs, the others are excluded at send
  time (decision recorded, so late answers cannot change it). Excluded samples are neither loss nor success.
- `AllSamples` (explicit opt-in): every shared sample counts for them (more samples than they asked for).
Decimation applies only while the stream runs faster than the consumer; at equal cadence nothing is excluded (a late
slot can move a send across a bucket boundary — excluding it would change existing behaviour). Defaults: Classic
ICMP 200 ms, Classic DNS 1 s, IP instance 1 s. When Classic Internet and an IP instance share a stream (same adapter,
source, target 1.1.1.1, 1 s timeout), the stream runs at 200 ms: Classic sees every send (as before), the IP instance
keeps one sample per second (its pre-6.4 meaning; in 6.4 it had received all of them).
Statistics never contain fabricated, repeated or interpolated values.

### Consumer views

A view starts at the stream's next sequence number (no history from before it joined, except the shared chart
history it may read through `GetSamplesAfter`). It keeps: its own session accumulator, the rolling window recomputed
from the shared retained samples (minus excluded sequences), its counters (deltas of the stream counters from its
baseline) and its `MonitoringContext`. Releasing a view freezes it: pending requests become cancelled for it, later
answers are ignored. Context renewal (`PulseLease.RenewContext`, e.g. resume from sleep) cancels in flight for every
consumer of that stream and gives all of them a new context (never mixed).

### Routing guarantees and limits

- `RouteCheck` = verdict (NotChecked, Matched, Mismatch, Unavailable), intended / actual interface index, detail.
  **Matched** is a route check (Windows' routing decision just before the send), not proof of egress; it was named
  `Verified` before 6.4-a1. Three levels are distinguished: route match (ICMP and DNS), socket bound to the interface
  (DNS only, pinned streams), unavailable / not checked. Binding is never claimed as guaranteed.
- Checked before every send (read-only `GetBestRoute2(interface LUID, source, destination)`; the chosen row's
  interface index is compared with the requested one). A `GetBestRoute2` failure or an unknown interface is
  **Unavailable**, never Matched; so is a verifier that throws. `NotChecked` only means "no verifier configured"
  (tests / non-Windows); constrained consumers then fall back to the a5 labelling.
- `InterfaceConstrained` consumers: on Mismatch / Unavailable nothing is counted for them. If every active consumer
  of the stream is constrained, nothing is sent (`RouteRefusals`++). No other adapter is ever substituted.
- Automatic consumers keep the a5 labelling: results are labelled with the route state, not refused.
- DNS: UDP and TCP sockets are pinned with `IP_UNICAST_IF` (IPv4: index in network byte order) / `IPV6_UNICAST_IF`
  (host order) when a constrained consumer uses the stream. ICMP: `IcmpSendEcho2Ex` with the source address; Windows'
  weak-host routing is why the route check exists.
- Limit: the route check is a prediction made just before the send; a route change in the following milliseconds is
  caught on the next slot. The definitive proof is the packet capture in WINDOWS_VALIDATION §30.

### Sharing key, generations and invalidation (6.4-a1 report)

Everything that changes the wire request is in the key: transport instance, protocol, adapter id, source address,
target, timeout, DNS query name, and **interface pinning** (DNS + InterfaceConstrained → `IP_UNICAST_IF`; added in
6.4-a1 so a pinned consumer joining never changes an unpinned stream's wire behaviour mid-history). The interface
index passed to the transport depends on the key only, never on who has joined.

Network-context changes:
- Classic: `ProbeRunner.ApplyTarget` releases the lease and subscribes a new one when the resolved target changes
  (adapter, source, target, DNS name) — a different key, a new stream or view, a new context. A forced change
  (resume) renews the stream's context first. No history is carried across.
- IP instance: a change of interface, source address or target is a different key — the lease moves to a new stream,
  the view changes and the widget starts a new series (`_pingView` reset). Link down / no address releases the lease.
- Same key, changed route (gateway, metric, VPN): not a new measurement; the route check runs on every send and each
  sample carries the verdict it was sent with. Constrained consumers drop samples whose verdict is not Matched (or
  NotChecked without a verifier) at send time, so a shared Automatic send can never become a constrained sample.
- Interface index changes behind the same adapter GUID (re-enumeration): the verifier resolves GUID → LUID → index
  for every check.
- A context renewal is per stream: all its consumers get the new context together (no mixed histories).

### Pause precedence

1. Global pause (`PauseAll`): no stream sends. `ResumeAll` clears only the global flag.
2. Stream suspension (`SuspendStream(streamId)`): the key is remembered, even across release and re-subscribe.
3. Consumer pause (`PulseLease.Pause`): that consumer is excluded from the cadence; the stream keeps running for the
   others; if no consumer is active the stream stops sending (Waiting).
States reported: stream Active / Waiting / Suspended / Paused / RouteRefused / Faulted; consumer Active / Paused /
Waiting / RouteMismatch / RouteUnavailable / Released; core health Idle / Healthy / Degraded / Faulted / Stopped.

### Snapshot contract (for the 6.4.1 manager)

`PulseCore.GetSnapshot()` returns immutable records (`PulseCoreSnapshot` → `PulseStreamSnapshot` →
`PulseConsumerSnapshot`); `Changed` is raised on structural changes (subscribe, release, pause, suspend). The manager
will read these and call the pause / suspend methods; no new UI in 6.4.

## Phase 6.4.1 — Probe Launcher & Probe Manager

```
PulseCore ──GetSnapshot() (immutable)──► ProbeMonitorViewModel (one, Presentation/Probes)
   │  Dispatched event / stream Dispatches            ├─ Rows (one per actual stream, first-seen order, stable objects)
   │                                                  │    └─ ProbeStreamRow.Consumers (ProbeConsumerRow per lease)
   │◄── PauseAll / ResumeAll / SuspendStream /        ├─ CompactRows (≤ 6) + MoreText      → ProbeLauncherView
   │    ResumeStream / PauseConsumer / ResumeConsumer ├─ FilteredRows (search, filters)    → ProbeManagerWindow
   │                                                  └─ summary, EngineKind, ToolTip      → Pulse Dock satellite tile
MainViewModel.Tick (10 Hz): Refresh(rowsToo: false) — summary only
ProbeRefreshPump (App): one DispatcherTimer, 8 Hz, only while a view is attached → Refresh()
```

- **Read-only side.** The monitor never subscribes, never sends, never changes network configuration; the commands
  are the existing Pulse Core runtime API. A test asserts that every view lifecycle leaves streams, consumers and
  dispatches unchanged.
- **Dispatch contract.** `PulseStream` increments `Dispatches` and stamps `LastDispatchAt` (engine monotonic time) in
  `ExecuteAttemptAsync` immediately before `IProbe.ExecuteAsync` — after route, pause, suspension, cap and in-flight
  checks, which all return before that point. `PulseCore.Dispatched` is raised there (one event per shared send;
  handler exceptions swallowed). A dispatch is an attempted probe operation, not a packet: the OS may reject it
  (local error) and a DNS query may fall back to TCP; the UI says "dispatches", never "packets".
- **Glow.** `Refresh` compares each stream's `Dispatches` with the value seen at the previous refresh: increased →
  `ProbeStreamRow.Emissions++` (one per refresh, however many dispatches: coalesced). The first attach re-baselines
  every counter (no replay), and a row seen for the first time never glows. `EmissionHalo` (App) starts a 160 ms
  opacity pulse on each increase after it is loaded (one frozen radial brush, no effect); animations off / software
  rendering → static cue from `IsRecentlyActive` (dispatched within 1.5 s while active).
- **Pause precedence (unchanged)**: global > stream > consumer. Resume-all clears only the global flag; stream resume
  only that suspension; consumer resume only its own pause. The UI shows each level separately (stream state,
  consumer state text) and asks only for shared-scope actions.
- **Probe Launcher hosting.** `ProbeLauncherViewModel : HostedModule` with `SupportsDocking = false` (new virtual):
  Show always presents it in its window, Dock / Move to are not offered (`CanDock`, `DockCommand`), `ToggleDock` is a
  no-op. It is one of `MainViewModel.OpenModules` while open, so the existing `ModuleWindowHost` gives it one
  `FloatingModuleWindow` (hidden, not destroyed, when hidden). Close removes it from the open modules (presentation
  only). Bounds and pin are saved in the `probeLauncher` section; the open state never is (hidden at launch).
- **Event-log route transitions.** `PulseStream.TrySend` raises `RouteChanged` when the verdict differs from the
  previous check (not per send); `ProbeRunner` turns it into `MonitoringEventKind.RouteChanged` for its current view;
  `EventLogService` warns once per problem (dedup key: probe kind) until recovery or a new context.

## Phase 6.5 — Pulsator (milestone 1: live widget)

```
MainViewModel.Pulsators (ObservableCollection<PulsatorViewModel>, "pulsators" settings section)
  PulsatorViewModel : HostedModule (window-only in m1)  — interface, Play / Pause / Stop, Tick (UI tick)
    ├─ background IPv4 read of the interface every 2 s (IIpv4ConfigurationReader: passive OS read, never a probe)
    └─ PulsatorSlotViewModel × 3 (Gateway, Upstream, Internet)
         config: PulsatorSlotConfig (label, IPv4 target or automatic, ICMP | DNS check, query, timeout, cadence)
         lease: PulseCore.Subscribe(ConsumerId "pulsator:<id>:<kind>", Route = InterfaceConstrained, CadencePolicy default)
         reads: view.GetSamplesAfter → ChartSeries; view.GetStatistics → readings
```

- Lease lifecycle = run state: Stopped → no lease; Running → subscribed / updated (a changed target, source, interface
  or protocol is a new key: new stream, new view, new chart segment); Paused → `PulseLease.Pause` (consumer pause, no
  attribution); no address / no target → released (Waiting / Unavailable), never a loss.
- Automatic targets: gateway = interface gateway (DNS check: its first IPv4 DNS server); Internet = 1.1.1.1; upstream =
  none until route discovery (m2).
- Transports: ICMP = the shared instance ICMP (same reference as Classic / IP → sharing); DNS = the DNS probe.
- No new scheduler, cap or transport: everything goes through Pulse Core.

## Phase 6.5-r2 — InterfaceContext, ModuleShell and the window contract

```
MainViewModel.Interfaces : InterfaceContext            (shared, passive; Presentation/Interfaces)
  ├─ Current : InterfaceSnapshot (generation, read time, default list, full list when needed) — immutable
  ├─ Tick()  : publishes the finished background read, starts the next one when due (5 s; Invalidate → sooner)
  └─ CreateSelection(adapterId) → InterfaceSelection   (one per module instance; Dispose on close)
        AdapterId / Select(id)  — this instance only (no global module selection)
        Poll()                  — the newer read, once per instance
        ReadNow()               — synchronous passive read (opening, list-view change)

HostedModule.WindowState / ApplyWindowState(ModuleWindowState)   (Presentation/Workspace)
  ModuleWindowState(Floating, Recalled, Hidden, Minimized, Pinned, Bounds)
    WriteTo / ReadFrom: the existing keys (floating, pinned, bounds; recalled, hidden, minimized when set)
    Normalized(supportsDocking): recalled only in a window, minimised only when shown, window-only → detached
  ModuleStateVersion ("stateVersion", current 1) on Pulsator entries and the Probe Launcher section

App/Views/ModuleShellHeader (DataContext = HostedModule)
  grip | Icon | Heading ........ ModuleHeaderActions (More, Minimize, Pin, Close)
  More = ModuleMenu (module entries) + common window section (Dock / Detach, Move to zone; CanDock only)
```

- Threading: the context is used on the UI thread; only the list read runs in the background, and its result is
  published whole by the next tick. Several instances may tick it in one UI tick; only the first can start a read.
- No probe: the context never sends anything and never selects an interface for anyone. The Classic monitoring
  selection, IP write safety and the Pulse Core route constraint are unchanged.
- Window lifetime is unchanged (`ModuleWindowHost`: one window per windowed module, hidden ≠ closed, minimised kept,
  taskbar button in both shell modes, work-area clamp). r2 only gives every module the same state record.
- Persistence: the Access Point and IP placements stay in the `workspace` section (format 2, unchanged); the Pulsator
  and Probe Launcher sections use the contract plus `stateVersion`. A newer `stateVersion` → backup copy before the
  first rewrite; backup failure → those sections are not written this session.
- Not yet: the module registry and generic Dock / Workspace hosting (r3), the coordinator split, sample module and
  Module Kit guide (r4). Modules are trusted in-process code: these contracts are conventions, not a sandbox.

## Phase 6.5-r3 — Module registry and generic hosting

```
ModuleRegistry (Presentation/Modules; MainViewModel.CreateRegistry, once at composition)
  ModuleDescriptor: TypeId (stable, ≠ instance id) · DisplayName · IconKey · Single | Multiple · Capabilities
                    (Dock, InterfaceSelection, PulseConsumer, ClosedAtLaunch) · StateVersion · DefaultZone · InstanceId(guid)

WorkspaceLayout ("workspace" section, format 2)
  Access Point keys + IP entries (unchanged storage)  ┐
  HostedModules : HostedModuleList                    ├─ Placements → HostedModuleLayout(type, instance, zone, open, window)
    "modules": [{ "id": <type>, "instance", "zone",   ┘   PlacementOf(id) / WithPlacement(p) write to each storage
                  "open", window keys, "stateVersion", …unmanaged keys kept }]

WorkspaceViewModel
  OpenHosted(module, placement) / CloseHosted(id, forget) / SaveWindow(module) / Move(id, zone)
  Place(): one loop over Placements (stack order) → zones; hosted modules follow their placement (layout → module)
  OnHostedChanged: user actions (dock, detach, hide, minimise, pin) → placement (module → layout)
App: Themes/ModuleTemplates.xaml — one DataTemplate per module type for every host (zone, window)
```

- Adding a module type: a descriptor, a `HostedModule` view model, one template. Dock, Workspace, window host, drag and
  drop and the More menu need no change. Creation and the module's own settings stay with its owner (composition).
- Unknown types: entries with a type id and an instance id are kept as placements, never hosted, written back with
  their unmanaged keys. Entries without an instance id are ignored, as before. Duplicate instance ids: the first wins.
- Open state: Access Point → `visible`; IP → presence in the list; hosted → `open`. A replacement (configuration
  restore, reset) never drops or closes a module that is still open.
- Restoration activates nothing and sends nothing: placements only decide presentation; Pulsators are restored stopped,
  the Probe Launcher closed.
- Still type-specific (r4): Pulse Dock tiles and the launcher catalogue, module creation in `MainViewModel`, the IP
  adapter / ping-target fields of its layout entries, and Access Point options.

## Phase 6.5-r4 — Module Kit

See **docs/MODULE_KIT.md** (developer guide, lifecycle, limits, storage boundary).

```
MainViewModel (composition / binding facade)
  ├─ ModuleRegistry  (descriptors: identity, instancing, capabilities, default placement, summary, factory)
  ├─ ModuleStateStore (module settings sections; newer-state backup rule)
  ├─ ModuleCoordinator(registry, workspace, ModuleServices, store, mode, activate, wire, changed)
  │     Open(type) · RestoreAtLaunch() · Close · SetMode · Tick · Catalogue (Pulse Dock "Modules" menu)
  │     "moduleState" section: { "<instance id>": { …module settings…, "stateVersion": n } }
  └─ WorkspaceViewModel (generic hosting, r3) · ModuleWindowHost (windows)
```

- Factory-created modules use the generic path end to end. The built-in modules keep their typed owners (domain
  configuration) and share hosting, header, window and placement contracts.
- Not extracted in r4 (remaining debt): Classic monitoring and Pulse supervision are still inside `MainViewModel`
  (Classic start / stop / settings, diagnostics, public IP, Pulse Dock summaries).

## Phase 6.5-r5.1 — Interface Stability

- **Shell Z-order:** `IsShellTopmost = LauncherPinned && compact`. The expanded Workspace is an ordinary window.
- **Interfaces:** `InterfaceContext(…, notifier)` invalidates on every Windows notification. `Refresh(includeAll)` is
  the bounded manual read (`ManualRefreshFloor` 500 ms). The Classic selector owns an `InterfaceSelection`.
- **Workspace geometry:** `_layout.Topology` = the user's base (saved, edited). `Topology` = what is shown:
  `AdaptedTopology ?? base`, recomputed by `SyncGeometry` (layout, metrics or viewport change), suspended while editing
  or dragging. Adaptation, per occupied zone in base order: wanted height (stacked sum, `ZoneWantedHeightDips`) above
  the zone's height → one horizontal separator with exactly this zone on one side and one **empty** zone of the same
  column on the other, not in an aligned junction, is moved by the missing height (donor keeps `EmptyZoneDips`); the
  move is kept only if every other zone rectangle and separator segment is identical. Hard minimums
  (`ZoneMinimumDips`, divider limits): widest `MinWidth`; tallest `MinHeight` (measured, current state) + chrome.
  The view applies only the width minimum to the area; zones scroll locally (bar shown when needed).
- **Module windows:** `HostedModule.Sizing` (`ModuleSizing(StretchHeight, MaxContentWidth)`); `FloatingModuleWindow`
  re-enables `SizeToContent=Height` after a manual resize for content-fit modules (deferred, loop-free), caps the width,
  and restores the height of stretch modules.

## Phase 6.5-r5.2 — Module Experience (Simple / Advanced)

- **Golden rule:** Simple = observe and understand. Advanced = analyse and configure. Theme = change the atmosphere
  without changing behaviour.
- **Contract:** `HostedModule.SupportsPresentationModes` (default false) gates `PresentationMode`, `IsSimple` /
  `IsAdvanced` and `TogglePresentationModeCommand` (cannot execute when unsupported; setting the mode is then ignored and
  nothing is recorded). The toggle lives in the shared `ModuleHeaderActions`; no new per-type hosting path.
- **One live view model:** a module's two views are two templates over the same instance (drafts, adapter selection,
  leases, histories, monitoring). A mode change raises property notifications only. Content-fit floating windows refit
  on a mode change; the Workspace adapts locally (r5.1) and never saves the adapted geometry.
- **State:** `ModuleWindowState.Mode` (nullable), written as `"mode"`. `SavedBeforeModes()` is applied where a saved
  instance is restored (IP entries, Pulsator, Probe Launcher, hosted placements; the Access Point via
  `WorkspaceLayout.AccessPointMode`): an absent mode means a pre-r5.2 instance → Advanced. New instances record Simple
  from their first save. Parsing stays a pure round trip.
- **Data availability (IP Simple):** `SimpleFreshness` = not available yet / current / last known (interface absent or
  link down); no value is presented as current when it is not.
- **Tokens:** `Themes/Tokens.xaml` (merged before `Theme.xaml`): `Deck.*`, `Status.*`, `Instrument.*`, `Radius.*`,
  `Spacing.*`, `Motion.Intensity`, and `Simple.*` styles. Controls: `ArcDial` (rendered arc, no animation), `OrbitPanel`
  (layout only).
- **Roadmap only (not implemented):** r5.3 Theme Engine — swap token dictionaries at run time; themes may change
  resources only, never behaviour, layout contracts or data. r5.4 Space Shipyard — a theme editor producing token sets.

## Phase 6.5-r5.2.1 — Module Polish & Interaction Fixes

- **AP source:** `AccessPointModuleViewModel.ResolveSource(adapters, chosenId, currentId)` (pure). `ApplyAdapters` runs on
  every shared adapter read (MainViewModel's Classic read path, notifications, poll, ↻); `SourceChanged` → the
  `WifiReadChannel` rebinds (generation counter: an in-flight read of the previous adapter is dropped) and AP tracking is
  reset (`ResetTracking`: not a roam). `ApSharesClassicRead` (AP source = Classic Wi-Fi adapter) → the Classic read feeds
  the AP; otherwise the channel reads at `WifiInterval`. Disassociation keeps its existing meaning (a `NotConnected` read
  → disconnected; the next association is tracked as before); an adapter change never counts as a roam.
  `WorkspaceLayout.AccessPointAdapterId` ↔ `"wifiAdapterId"`.
- **IP Simple editing:** `IpInstanceViewModel.SimpleEdit.cs` — `SimpleEditing` (one field; DNS = both DNS fields),
  `BeginSimpleEditCommand` / `EndSimpleEditCommand` / `DiscardSimpleDraftCommand`, `SimpleDraftChanged` (reference =
  `CurrentValues()` else the draft when editing began), per-row `Simple*Draft`, `SimpleDraftNotice`. Apply is the
  existing `ApplyCommand` (review / confirmation). No new writer path.
- **Constellation:** `OrbitPanel.Rotates` animates `Angle` (one `DoubleAnimation`, `DesiredFrameRate` 20, frozen) and
  positions children on an ellipse that fits them (no clipping, no child rotation); `SlotWidth` bounds labels.
- **Version:** `Directory.Build.props` reads `release.json` → `InformationalVersion`; `MainViewModel.VersionText`.

## Phase 6.5-r5.3 — Theme Engine & Theme Gallery

- **Presentation/Themes:** `ThemeColor` (sRGB, WCAG contrast), `ThemePalette` / `ThemeAppearance` / `ThemeDefinition`
  (immutable), `ThemeFile` (schema 1 parse / serialize / derive / validate; data only), `OfficialThemes` (JSON through
  the same parser), `ThemeResourceMap` (every theme resource key → palette colour; legacy keys as aliases),
  `ThemeService` (collections, active theme, import / export / duplicate / remove, "themes" settings section; applies
  through `IThemeApplier`; a failure keeps the previous theme), `ThemeGalleryViewModel` (generic-path single module;
  `ModuleServices.Themes` / `ThemeFiles`), `IThemeFiles` (dialogs).
- **App/Themes:** `ThemeResources.Build` (dictionary from the map, checked complete), `WpfThemeApplier` (build, then
  replace the marked merged dictionary; `Palette.Set`; `ThemeRefresh` re-evaluates bindings and invalidates visuals of
  every open window), `WpfThemeFiles` (bounded UTF-8 read, temp-file + replace write, standard overwrite prompt).
  `App.OnStartup` inserts Upper Deck before any view, then `Themes.Attach` applies the saved theme.
- **Code-drawn visuals** read `Palette` (theme-aware) and redraw on `Palette.Changed` (chart pens, halo brush, orbit
  pace, native border). `OrbitPanel` also reads `Motion.Intensity` (0 = still).
- **Global mode:** `MainViewModel.ModeModules` (open modules with `SupportsPresentationModes`), `GlobalMode`
  (None / Simple / Advanced / Mixed, recomputed on the UI tick), `SetAllModes`. Each module saves its own mode as before.
- **Dock:** `DockTile.IsShown` attached property drives icon colour and glow; `LauncherItem.IsShown`,
  `IsAnyPulsatorVisible`, `IsProbeLauncherVisible`, `IsThemeGalleryVisible`.
- **Not in r5.3:** the Space Shipyard theme editor (r5.4) — it will use the same `ThemeService` / `ThemeFile` API;
  typography in themes; themed context menus (they keep the Windows look).
- **Roadmap names only:** Network Radar (Network Explorer), Ping Sentinel (Pulse Monitor), Network Atlas (Site
  Manager), Pulse Black Box (Session Manager), Pulse Link, Pulse Lab, Space Shipyard.

## Phase 6.5-r5.4 — Space Shipyard (theme editor)

- **Builder:** `ThemeFile.Build(id, name, author, statedColors, appearance)` is the one validation path (files call it
  after parsing; the editor calls it on every change). `ThemeDefinition.ExplicitColors` records the stated keys;
  `ThemeFile.StatedColors` / `Serialize` keep them; `ThemeFields` lists the editable keys (tested equal to the schema).
- **Editor:** `ThemeEditorViewModel` (generic-path single module, `IModuleTick` for the coalesced Workspace test,
  `TryPrepareClose` asks for a changed draft and ends the test). The view (`ThemeEditorView`) scopes the draft's
  dictionary (`ThemeResources.Build`) to `PreviewHost` and rebuilds it 120 ms after the last change.
- **Theme service:** `Save(draft, replaceId)` (new or explicit personal update; unique names; rollback on a failed
  write; the updated active theme is re-applied), `BeginPreview` / `EndPreview` / `IsPreviewing` / `Shown` (one
  temporary session through the applier; `Apply` ends it first, so an explicit choice is never reverted),
  `RequestEdit` → `MainViewModel` opens the editor. `MainViewModel.IsThemeTestRunning` / `StopThemeTestCommand` (Dock).
- **Geometry during a test:** a theme changes resources only (colours, radii, inner spacing, stroke, glow, motion);
  module sizes, zone minimums and the saved layout are not theme values, so a test leaves no layout drift.
- **Development tools stay separate:** `tools/dev/Update-EvaPulse.*` and the Dock Ship Update button (shown only when
  the script is next to the exe) are for the team's local workflow and are excluded from any public distribution; a
  public build would need GitHub Releases and its own updater decision.

## Phase 6.5-r5.4 addendum — bounded Workspace

- **Root cause (r5.4 investigation):** `WorkspaceView.UpdateMinimumSize` set `Area.MinWidth` to
  `RequiredAreaSize.Width` = max over zones of (widest module minimum width + chrome) ÷ zone width share (r5.1 kept the
  width rule, dropped the height one), and `AreaScroll` allowed global scrolling. A module wider than its zone grew the
  canvas beyond the viewport; `Limits()` then computed minimum shares against the grown `AreaWidth`, so separators
  could not restore the bounded layout. Nothing in the theme engine was involved.
- **Contract:** `AreaScroll` scrolling is disabled and `Area` has no minimum: `ShareCanvas` arranges zones by shares of
  the viewport only. `WorkspaceZone.ContentMinWidth` (widest module minimum) is the minimum width of the zone's content;
  the zone's own `ScrollViewer` scrolls on both axes when the zone is smaller. `ComputeAdaptation` borrows on both axes
  (`Borrow(…, SeparatorAxis)`), with the r5.1 locality checks. `ConstrainedZones` lists zones still below their minimum
  after adaptation. `RequiredAreaSize` / `IsOverflowing` remain as information (the note), never as a canvas size.
- **Unchanged:** base topology, ids, saved shares, hard limits of separator edits (relaxed to the baseline), no automatic
  detachment, no mode switch, no merge, no reset. Themes change no geometry token that affects zone minimums.

## Phase 6.5-r5.4.1 — Window & Shipyard polish (checkpoint)

- **Chassis root causes and fix:** see CHANGELOG r5.4.1. `FloatingModuleWindow`: `WindowStyle=None` + WindowChrome
  (caption 32, resize band 5 inside the visible window), DWM corner preference (small) + DWM border colour (theme
  border, updated on `Palette.Changed`) with a WPF `Edge` fallback, `Module.Frame*` = 0 in the window, `ContentFrameWidth`
  2 (the WPF edge). `WindowProc`: content-fit modules answer `WM_NCHITTEST` top / bottom bands with caption / client
  (corners → left / right) and hold top / bottom in `WM_SIZING`. Widths capped to the monitor work area; wide modules
  (preferred width > 900) open at their preferred size. Docked modules: unchanged (frame from `Module.Frame*` = 1 / 8;
  zone minimums from the view's measured content, never from a window).
- **Real transparency — finding (not implemented in this checkpoint):** schema-1 `surfaceOpacity` composites panels
  over the theme background inside the window. Seeing the desktop behind a detached window needs per-pixel alpha at the
  HWND level. Options in WPF: (a) `AllowsTransparency=True` (layered window): genuine alpha with crisp opaque content,
  but it must be decided before the window is shown (a change at run time means re-hosting the window — the view model
  stays, the HWND is recreated), loses the DWM border, rounded corners and shadow (a WPF edge replaces them) and has a
  composition cost on large windows; (b) DWM frame extension into the client area with a transparent composition
  background: no re-hosting, but its look without a system backdrop (Mica / Acrylic = blur, not required) is not
  reliable across Windows builds. Proposal: (a) for detached windows only, opt-in per theme (opaque by default), new
  schema-2 keys `windowOpacity` (0.6–1) and `borderOpacity` (0–1) beside `surfaceOpacity` (unchanged meaning), schema-1
  files read unchanged (defaults 1), re-hosting on change, Dock and Workspace untouched; validated first with a Windows
  prototype measured by Kura. Waiting for that decision rather than shipping a slider whose result cannot be checked
  here.
- **Roadmap only (not implemented):** IP Navigator Apply vs Check & Apply (ARP / ICMP, optional authorized TCP checks,
  conflict-safe rollback), driver-dependent 802.1Q VLAN, read-only IP Checker, WiFi Comms client TX retry counters
  (driver support), per-instrument visual polish — starting with Pulsator.

## Phase 6.5-r5.4.2 — Window fit (checkpoint)

- **Stretch modules in a detached window:** `FloatingModuleWindow` keeps its vertical `ScrollViewer` (content larger
  than the window must stay reachable), and for `Sizing.StretchHeight` binds the content's `MinHeight` to the
  scroller's `ViewportHeight`: the module is measured at least as tall as the window and lays out its own stretch part
  (Pulsator: chart as last child of a `DockPanel`; Space Shipyard: its panes). A module's stretch part must have a
  finite minimum (the chart: 170) so the window can still scroll it when lower. Docked modules never get this binding.
- **Width and restore rules** live in `Presentation/Workspace/DetachedWindowFit` (pure, tested): minimum width =
  max(chassis floor, metrics.MinWidth + frame) capped at the work area; restored width clamped to [min, max]; restored
  height only for stretch modules, clamped to [min, work area]. The window keeps the r5.4.1 `WindowProc` rules.
- **Selector identity:** a selector bound to a rebuilt list binds `SelectedItem` to a model property that returns the
  list's own instance (not `SelectedValue` + `SelectedValuePath`), raised after each rebuild, null ignored.
- **Workspace bar:** help / constrained-zones signs (`HasConstrainedZones`), themed toggle template; no permanent text.
- **C — transparency prototype (developer only):** `DevTransparency.Parse` (pure, tested) reads
  `EVA_PULSE_DEV_WINDOW_OPACITY` once; `FloatingModuleWindow.ApplyDevTransparency` runs in the constructor (WPF refuses
  `AllowsTransparency` after the first show) and only for `IpInstanceViewModel`: transparent window background, a
  window-scoped `PanelBrush` with the reduced alpha (theme-following), WPF edge forced (layered windows have no DWM
  border). This is the r5.4.1 option (a) measured in isolation; a product version would still need: per-theme opt-in
  keys (schema 2), re-hosting on change, and a decision on which modules may use it given the composition cost.

## Phase 6.5-r5.4.4 — Configuration Overlay

- **Presentation / `IpConfig/ConfigurationOverlay.cs`**: `ConfigurationOverlayViewModel` (kind, base snapshot, target,
  validation through `Ipv4Validator`, notices, changed rows, optional check state, Apply / Force Apply, stale / error /
  success), `AddressAvailabilityChecker` (precheck with `ConflictRules.BeforeProbe` — no traffic — then ARP, ICMP and
  TCP with bounded timeouts, progressive rows on the caller's context, cancellation), `OverlayPlacement` (pure).
- **Core / `Ipv4/AddressAvailability.cs`**: row / status / summary types, classification rules, `ITcpReachabilityProbe`.
  `AddressCheckOutcome.Ambiguous` added; `ConflictRules.AfterProbe` treats it as *unable to verify* (old editor path).
- **Platform**: `TcpReachabilityProbe` (bound to the source address, `IP_UNICAST_IF`, linger 0, no data);
  `ArpAddressConflictProbe` reads the IPv4 neighbour table (`GetIpNetTable`, read-only) before `SendARP` to qualify
  cached and gateway-MAC (proxy) answers.
- **App**: `ConfigurationOverlayWindow` + `ConfigurationOverlayHost` (one active overlay, owned window, placement from
  the anchor's screen rect and the monitor work area in the anchor's DIPs, follow / hide / re-anchor / orphan close).
  `IpInstanceView` answers `OverlayRequested` only when visible (`Handled`), and re-anchors on visibility / load.
- **Write path unchanged**: `IpInstanceViewModel.ApplyChangeAsync` (gate, instance-adapter match, reconfiguration
  pause, previous configuration, log) and the elevated helper (fingerprint, allowlisted netsh, rollback, read-back).
  The overlay re-reads the interface before writing and refuses on a changed fingerprint or a missing interface.
- **Limits**: placement uses the anchor's DPI (a window spanning two monitors of different DPI may be off by the scale
  difference until the next move); SendARP may still answer from a neighbour entry created between the table read and
  the request; TCP "unreachable" on-link means the address did not resolve; port numbers do not identify services.

## Phase 6.5-m2 — Pulsator Intelligence

```
PulsatorViewModel.Tick → SyncSlots
  PulsatorTargets (one per Pulsator)              Presentation/Pulsator/PulsatorTargets.cs
    Resolve(Internet) → manual IPv4 | host name (IHostResolver, bound) | 1.1.1.1
    Resolve(Gateway)  → IRouteVerifier.Check(adapter, source, internet).NextHop | only gateway | Unavailable
    Resolve(Upstream) → UpstreamDiscovery.RunAsync(IHopProbe, IRouteVerifier, …) keyed by (adapter, source, gateway, internet)
  PulsatorSlotViewModel.Sync(target) → Pulse Core lease (InterfaceConstrained) | released (Unavailable / Discovering)
    Read → ChartSeries, StatisticsSnapshot, PulsatorAlertTracker.Observe(sample) → AlertChanged
Core: UpstreamDiscovery, HopRequest/HopReply/IHopProbe, IHostResolver, ProbeTargetText, RouteCheck.NextHop,
      DnsMessage.ReadIPv4Answers, PulseCore.NotifySystemSuspending / NotifySystemResumed
Platform: IcmpProbe : IHopProbe (IP_OPTION_INFORMATION.Ttl, reply address), WindowsRouteVerifier (next hop at
      MIB_IPFORWARD_ROW2 offset 44), DnsHostResolver (UDP bound + IP_UNICAST_IF)
```

- **Traffic rules.** Discovery and name resolution happen only while the Pulsator runs (not paused): on Play, after a
  context change (adapter, source, gateway, Internet target) with a 2 s debounce, or on Rediscover. No periodic
  rediscovery; a NotFound result stays until the context changes or Rediscover. Stop / Reset / dispose cancel
  (`CancellationTokenSource`) and forget results; a run whose key is no longer current is cancelled and dropped.
- **Bounds.** `UpstreamDiscoveryOptions`: FirstTtl 2, MaxTtl 8, AttemptsPerHop 2, AttemptTimeout 1 s →
  ≤ 14 requests, ≤ ~14 s per run, one destination. Host resolution: one A query, 2 s.
- **Constraint.** Discovery requires `RouteVerdict.Matched` for (adapter, source, destination) before sending; the
  echoes are sourced from the interface address (strong host model). This is a route prediction at check time, not
  proof of egress (same limit as the Pulse Core route check). No verifier → Unsupported (nothing sent).
- **Measurement integrity.** Hop replies never enter a stream, a statistic or a series. An upstream hop identical to
  another probe's target is a key Pulse Core already deduplicates. Alerts see only consumer samples.
- **Sleep.** `NotifySystemSuspending` cancels in-flight and blocks dispatch (consumer state Waiting);
  `NotifySystemResumed` renews every stream's context (schedule from now). Classic's own resume handling still renews
  its contexts too (one extra empty context boundary at most, no sample effect).
- **Classic strict mode.** `ProbeRunner(explicitAdapter)` → `InterfaceConstrained` when `SelectedAdapterId` is set.
- **Limits.** ICMP TTL handling, rate limiting and real route behaviour (VPN, weak host, multiple NICs) are not provable
  in CI; DNS resolution of a name uses the interface's first IPv4 DNS server only; names are resolved once per
  run/context (no TTL-based refresh in m2); alert notifications are deferred to m3.

## Phase 6.5-m3 — Pulsator visual refit & timeline

```
PulsatorViewModel (one live instance; Simple / Advanced = presentation)
  Sizing  : Simple → ModuleSizing(content-fit, MaxContentWidth 280, MinWindowWidth 232); Advanced → stretch, min 420
  Metrics : declared per mode; a mode change ResetMetrics() (zone minimums) and raises Sizing (window re-applies)
  Viewport: ChartViewport (presets, Live / Freeze, Previous / Next, zoom, Retained / RetentionNote — 15 min RAM)
  Metric  : ChartMetric (Latency | Jitter | Loss) → ChartMetrics.Derive(points, metric, maxGap)
  Events  : ChartEventLog (bounded 256) ← user actions, context key changes, PulseCore.SystemPowerChanged, slot
            measured failure / recovery transitions (ConcurrentQueue → flushed on the UI tick)
  Slots   : Health (measured), HealthText, ShortTarget, CurrentText, Jitter, LossPercent, IsDetailsOpen, alerts
App: PulsatorView (Simple / Advanced templates), HealthLight + BreathingClock (one DispatcherTimer, 20 fps, only
     while a breathing light is visible, none under reduced motion), LatencyChart (RangeStart/End, Metric, Events,
     Lifeline, redraw key), PulsatorNotifier (sound, FlashWindowEx tray, 30 s quiet), FloatingModuleWindow.ReapplySizing
```

- **Time:** series keep the monotonic send time (ordering and intervals immune to wall-clock jumps); local times are
  displayed through the core's `TimeProvider` (`LocalTime`). This deviates from "UTC internally" on purpose: a UTC
  axis would misplace samples after a clock change; the displayed times are the computer's local time.
- **Retention:** the RAM ring keeps ≤ 9 200 points per probe; the viewport never claims beyond 15 min (`Retained`,
  `RetentionNote`); a frozen range that ages out says so. No disk history (m4).
- **Health vs alerts:** `PulsatorSlotViewModel.Health` uses only measured samples and the user's own threshold;
  alert level / acknowledgement / notifications stay the m2 policy (`PulsatorAlertTracker`) and the m3 notifier.
- **Limits:** no roam marker (no reliable event in the shared context); event ticks are drawn without per-tick
  tooltips (the text is in the log, not yet hit-testable); one shared breathing phase (lights breathe in sync);
  WPF rendering, DPI, reduced motion, sounds and taskbar flash are Windows checks (§49).

## Phase 6.5-m3.1 — Pulsator readability & incident timeline

```
Pulsator read (existing ReadInterval task): Ipv4Reader.Read(id) + IWirelessInformationService.GetWifiInfo(id) (Wi-Fi
  adapter, monitoring only; a failed WLAN read = no observation) + adapter listed (ApplyAdapters)
  → InterfaceObservation → InterfaceObserver.Diff(before, after) → ChartEvent(kind, text, probe, detail, evidence,
    interface, protocol, count) → ChartEventLog
Slots: measured failure / recovery (probe, protocol, outcome, failed-attempt count), ProbeUnavailable (neutral)
IncidentBuilder.Build(events, probes) → NetworkIncident(start, end, events, affected, observed, interpretation)
Chart: ChartDecimator markers (X, kind, count) · ChartScalePolicy.RobustCeiling + ScaleSmoother (Auto) | Full
       LatencyChart hit list (marks, overflow ▲, grouped events) → one ToolTip, local time via TimeFormatter
```

- **Polling, stated:** interface events are differences between two passive reads, so their time is the detection
  time (≤ one read interval after the occurrence) and every event says so. No OS notification subscription was
  added (no shared platform change); a link flap shorter than the read interval can be missed — the probes' measured
  failures still show it.
- **Kept distinct:** a probe that cannot run (route refused, no target, discovery unavailable) is a neutral event and
  never a loss; pause, stop and sleep are neutral; DNS failures come only from a real DNS transaction.
- **Interpretation:** pure rules over the observed pattern (`IncidentBuilder.Interpret`); every sentence is qualified
  ("possible", "not proven", "correlated, not necessarily the cause") and falls back to "Cause unknown".
- **Limits:** Wi-Fi disconnection reasons and adapter removed vs. disabled are not exposed by the reads used (stated
  as unknown); marks are hover-only (keyboard access is the incident list); one tooltip for the whole chart.

## Phase 6.5-m3.2 — observed outages and the signature instrument

```
Pulsator read (1 s, existing) → InterfaceObservation → OutageLog.Classify(obs, listedBefore) → (Known, Down?)
  Running only (not paused / asleep / stopped) → OutageLog.Observe(down, at, interface, transitionObserved, evidence)
  Pause / Stop / sleep (flushed Sleep event) / interface switch → OutageLog.EndObservation(at, reason)
  read lost the interface → RefreshAdapters() (passive list re-read) → AdapterUnavailable without the 5 s list delay
PulsatorViewModel: Outages, CurrentOutage, HasOutage, OutageText, OutageToolTip, LatencyCaption
PulsatorSlotViewModel: LightHealth (Failed while an outage is open; Health unchanged), LightText
LatencyChart: Outages DP → DrawOutageBands (behind the series) + DrawLane (rail dots, failure diamonds; bounded by width)
FloatingModuleWindow: ModuleSizing.OpenAtPreferredSize → Advanced Pulsator opens at its preferred size (no saved bounds)
```

- **Separation:** spans never touch `ChartSeries`, statistics, the loss denominator, alerts or dispatch. The light colour
  is presentation (`LightHealth`); `Health` stays measured.
- **Evidence:** polling — the start / end are detection times (≤ one read interval late, ≤ 1 s plus the list re-read);
  "unknown" (no IPv4 read) neither opens nor closes a span; not listed counts only after the adapter was listed in this
  observation. Removed vs. disabled is not distinguished (no Windows evidence in these reads).
- **Bounded:** 64 spans per Pulsator; rail dots every 10 px (6 px lifeline) and failure diamonds per 5 px bucket.

## Phase 6.5-m4 — explicit recording and the shared storage foundation

```
PulsatorViewModel ── Recorder (one per instance; Record / Stop; never persisted, never starts monitoring)
   slot.Read() samples ──┐   FlushEvents() events ──┐   OutageLog changes ──┐
                         ▼                          ▼                       ▼
            RecordedMeasurement            RecordedEvent             RecordedOutage      (UTC from the Pulse clocks)
                         └──────────── IRecordingStore.Enqueue (non-blocking, bounded) ───┘
Core.Recording.RecordingWriter — one per app: queue (20 000 data items; Begin / End never refused), one LongRunning
  thread, batches ≤ 500 in one transaction, gaps for refused items, retry-once / counted loss / fatal = disabled,
  retention after Begin / End, ShutdownAsync(3 s)
EvaPulse.Storage.SqliteRecordingSink — lazy file, user_version migrations (+ backup), Interrupted recovery, dedup
  (context, sequence) + session / consumer attribution, outage upsert, retention (active / protected kept)
App: one writer, %LOCALAPPDATA%\Clearcomputing\EVA Pulse\Recordings\EvaPulse.recordings.db; QuitAsync → ShutdownAsync
```

- **Isolation:** views never touch storage; the Pulsator only enqueues; the writer is the only thread on the file.
  A storage failure never reaches Pulse Core, probes or the UI thread.
- **Honesty:** physical identity is the stream's (context, sequence) — never a timestamp; RTT only on success; outage
  spans are interface states (never samples); refused items become a gap with their time range; interrupted sessions
  are told apart from finalized ones.
- **Time base (m4.1):** a session reads the wall clock once at Record; every timestamp of the session is that anchor
  plus a monotonic offset, so one instant always maps to the same UTC. A logical outage's storage identity is the UTC
  start of its first write (cached by the recorder per span), reused by every update; `outage` keeps
  PK (session, start_utc). Finalization closes Open rows as ObservationEnded; Interrupted sessions keep them Open.
- **Boundary (m4.1):** a session holds what was sent / observed from Record on; earlier data only via pre-roll.
- **Limits:** no offline review UI, export or session management (m5). Pre-roll covers the current measurement context
  only. A wall-clock correction during a session is not reflected in its timestamps (they follow the monotonic clock).
  Protected sessions exist in the schema; there is no UI to protect one yet. Rows written by m4 are not rewritten.

## Phase 6.5-m5 — Session Manager and historical review

`EvaPulse.App` → `SessionManagerWindow` → `SessionManagerViewModel` (Presentation) → `IRecordingArchive` (read) and
`IRecordingMaintenance` (write, through the `RecordingWriter` queue). The review (`SessionReviewViewModel`) rebuilds
the Pulsator chart inputs — `ChartSeries` per probe and context run, `ChartEventLog`, `OutageLog` — from the stored
rows and reuses `LatencyChart`, `IncidentBuilder` and the statistics definitions; it never touches live monitoring.
The portable format and CSV writers live in Core (`PortableSessionFile`, `RecordingCsv`), with no WPF or SQLite
dependency.

- **Read path:** `SqliteRecordingArchive` — file-exists check first (nothing created), one deferred read transaction
  per query (consistent snapshot while the writer appends in WAL), bounded pages and loads, cancellation. Never
  migrates; schema upgrades stay with the recorder.
- **Write path:** rename / protect / delete / import go through the recording writer queue (same thread, order kept).
- **Schema 2:** origin, source_session_id, source_app, imported_utc; index on start_utc; retention of an imported
  session counts from its import time.
- **Limits:** PDF deferred; PNG only of the visible window; a review loads up to 600 000 measurements — a larger
  session is shown truncated and cannot be exported to `.evapulse` (it would be partial).

## Phase 6.5-m5.1 — long sessions (event endurance)

- **Read by time window.** Schema 3 adds `ix_measurement_sent`; a window is read with the index as the outer loop and the
  session attribution as a covering lookup (`measurement INDEXED BY ix_measurement_sent CROSS JOIN session_measurement`),
  so its cost follows the window, not the session (a 3 min window at the end of 72 h is milliseconds). The overview
  proves the true first / last times with an exact count over the index range (fallback: a session scan).
- **Reduction** (`RecordingWindowBuilder`): ≤ 60 000 rows raw, otherwise 1 600 buckets; per probe and bucket segment the
  real min / max latency, jitter and trailing 10 s loss (at their times), failures / local errors counted, explicit
  breaks at holes (> 2.5 × the observed cadence + 50 ms) and context changes. Statistics are accumulated over every row
  in the same pass (p95 exact from the answers kept for the pass: 8 bytes each, released after).
- **Streaming exports** read the same snapshot row by row into a visitor (single CSV, CSV ZIP, session file); a session
  file is checked against its limits before and while writing and is never cut.
- **Review** caches the whole-session window (read once) and loads other windows on demand with cancellation; live RAM
  buffers and monitoring are untouched.
- **Benchmark** (`LongSessionBenchmark`, CI step "Long-session benchmark", report `TestResults/LongSessionBenchmark.log`):
  8 h (225 200 attempts) and 72 h (2 068 400) at 8 attempts/s through the real sink, measuring write throughput, file
  sizes, overview / window / export times, allocations and cancellation.
- **Retention audit (decision needed, not changed):** the budget (512 MB / 90 days / 500 sessions) is applied by the
  writer at each Begin / End, with the sessions still recording excluded. Observed: 8 h ≈ 93 MB, so a single recording
  over about 44 h exceeds 512 MB and is removed **at its own stop** (72 h benchmark: removed, after 86 s of deletion
  work on the writer thread); a shorter one that brings the file over the budget removes older unprotected sessions.
  Proposed: never remove the session that has just ended (nor any session ended within the last 24 h); when the
  budget cannot be met without it, keep it and show a visible "over budget" warning; run deletions in bounded steps.

## Requirements traceability

| # | Requirement | Where |
|---|---|---|
| 1 | Out-of-order responses | `StatisticsEngine` ordering buffer — Phase 1 ✔ |
| 2 | Session stats independent of RingBuffer | `LatencyAccumulator` session totals — Phase 1 ✔ |
| 3 | Decimation never hides spikes/loss | `ChartDecimator`: min/max per pixel column, loss/local-error markers — Phase 6 ✔ (tests) |
| 4 | DNS responsiveness vs resolution | `IsTargetResponse`, `TargetResponses`, `NoResponse` — Phase 1 ✔ (probe: Phase 4) |
| 5 | Truncated DNS + TCP fallback | `DnsProbe` TCP retry, `DnsTruncatedTcpFailed` — Phase 4 ✔ |
| 6 | No mixing of contexts | `MonitoringContext.Id` + rejection — Phase 1 ✔ |
| 7 | Minimum samples before "degraded" | `DegradedMinimumSamples` (20) applied by `ProbeAssessor` — Phase 3 ✔ |
| 8 | Routing not guaranteed indication | Source binding, idle instead of fallback, public IP note — Phase 4 ✔; probe card warning — Phase 6 ✔ |
| 9 | Read-only network operations | No configuration API used anywhere; enforced by review — all phases |
| 10 | No simulated/estimated value shown as measured | `Reading<T>`, `SampleOrigin`, `ContainsSimulatedSamples` — Phase 1 ✔; "estimated" badges, grey unavailable values — Phase 6 ✔ |
