# Changelog

All notable changes to EVA Pulse are documented here.
Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased] — 0.1.0 "Network Pulse"

### Changed — Phase 6.5-m5.1: Session Manager · event endurance & presentation
- **Long sessions are read by time window, never loaded whole** (the m5 limit — first 600 000 measurements, then
  truncated — is gone). Opening a session reads its true first and last times, counts, outage rows and gaps; the
  visible window is then read from SQLite through a new time index (schema 3, forward-only, backup before the upgrade)
  in one read snapshot, off the UI thread, cancelled when you pan or zoom again. Up to 60 000 measurements a window is
  drawn raw (every attempt); a wider window is drawn as 1 600 time buckets that keep, per probe, the real lowest and
  highest latency, jitter and 10 s loss at their real times, every measured failure (counted), local errors, context
  changes and holes as breaks — never a line across an outage, pause, writer gap or context change. Zoom in to reach
  single attempts; **Last hour** jumps to the end.
- **Figures are exact** for the visible window or the whole session: computed over every stored measurement of the
  scope, never from the drawn points (p95 nearest rank; reported "n/a" rather than estimated beyond 4 million answers
  per probe in one scope).
- **CSV…** now writes **one** file: the measurements (visible window or whole session). **Complete CSV archive…** writes
  one ZIP with four CSV files (measurements, events, outages, gaps — header-only when empty). Both, and **Export
  .evapulse…**, stream from one snapshot of the database (bounded memory, progress, Cancel; nothing is written when
  cancelled or refused). A session too large for a session file (128 MB, about 16 h at the default rate) is refused
  before anything is written, with the reason and the CSV archive as the complete alternative.
- **Readability:** session and incident rows follow the theme (they were near-black on dark themes), figures are an
  aligned table (no truncated "Loss"), sort names are readable, the reason why an action is disabled is shown, an empty
  incident list says so.
- **Time axis of recordings:** real local clock times (with the date across midnight and multi-day events) instead of
  the live chart's "−5 min … now" labels; the live Pulsator axis is unchanged.
- **PNG:** composed off-screen at a fixed layout size (title, time range, what is shown, legend, the chart with its full
  axes, footer) and rendered at the screen's scale — no clipped labels at 100 / 150 / 200 %.
- **Validation without waiting 72 h:** `EvaPulse.exe --recordings "<test folder>"` uses a separate recordings database;
  adding `--synthetic-session <hours>` (1–168) writes one protected synthetic session there and exits (refused for the
  normal recordings folder).
- **Known — retention and long recordings (reported, unchanged):** the 512 MB budget is applied when a recording starts
  or stops. A finished recording larger than the budget by itself (about 44 h at the default rate) is then removed at
  its own stop, and any recording that brings the file over the budget removes older unprotected sessions. See
  `docs/ARCHITECTURE.md` (m5.1) for the measurements and the proposed change, awaiting a decision.

### Added — Phase 6.5-m5: Pulsator Session Manager and historical review
- **Recorded sessions…** (Pulsator menu and main menu) opens the Session Manager. Opening it sends nothing, starts no
  monitoring or recording and never creates the recordings database ("No recordings yet" until the first ● Rec).
- **List:** name, local start / end (UTC kept in the file), duration, interface, state (Recording, Finalized,
  Interrupted, degraded or lost data), imported or local, counts. Newest first; search (name, interface, context),
  filters (state, origin), sort (newest, oldest, name, longest), pages of 100 with **Load more**. Reads use a
  consistent snapshot while a recording continues and never block the window.
- **Actions:** rename, protect / unprotect, delete after confirmation. A session that is still recording is
  read-only; a protected session cannot be deleted; a measurement shared with another session stays for it.
- **Offline review** on the Pulsator timeline: the whole recorded duration (beyond the 15 min of live memory) with
  zoom, pan, whole session, metric, scale and per-probe toggles. Per probe, for the visible window: sent, answered,
  failed, local errors, loss, min / avg / max latency and jitter, with their definitions. Outages, pauses, stops,
  writer gaps and local errors are never counted as loss; a missing RTT stays missing (never 0); nothing is
  interpolated and a context change starts a new curve. Incidents list the recorded outage rows, the incidents
  rebuilt from the recorded events and the writer gaps.
- **Sessions written by m4** are shown exactly as stored. An outage row still Open in a finalized session is flagged
  *legacy m4 row, end not recorded*; rows starting within 2 ms of each other are flagged *possible legacy duplicate*.
  Nothing is merged, closed or rewritten. An Open row in an **Interrupted** session is shown as *end not observed*.
- **Portable sessions** (`.evapulse`, format version 1): export of a completed session to a place you choose
  (atomic write, asks before replacing); import with full validation and limits — a refused file adds nothing. An
  imported session gets a new id and its own measurement namespace, keeps its provenance (original id, source
  application, import time) and is marked *imported*.
- **CSV** export: four files (measurements, events, outages, gaps), RFC 4180, UTF-8, invariant numbers and ISO 8601
  UTC times, formula-injection protection; the whole session or the visible window. **PNG** of the visible timeline
  (axes, legend, real data). PDF is deferred.
- Recording database **schema 2** (forward-only, backup `EvaPulse.recordings.db.v1.bak` before the upgrade): session
  origin and provenance columns, an index on the start time. The upgrade runs only when the recorder opens the
  database; the Session Manager reads schema 1 as it is.

### Fixed — Phase 6.5-m4.1: Black Box Windows acceptance hotfix
- **One observed outage is one stored row.** Kura's Windows test database showed one 26 s interruption stored as three
  `outage` rows (starts 37 µs and 463 µs apart; one Restored, two left Open). Cause: m4 converted each monotonic time
  to UTC by reading the wall clock again for every item, so each upsert of the same outage computed a slightly
  different `start_utc` — the row's key — and created a new row (also when its kind changed from Link down to Adapter
  unavailable). Now each recording session has **one time base** (wall clock read once at Record + monotonic offsets)
  and each logical outage keeps the UTC start of its first write as its identity for every later update. Timestamps
  of a session no longer move with a wall-clock change made during it; order and durations stay exact.
- **Terminal states:** stopping a recording while the interface is still down writes the outage as
  *ObservationEnded* at the stop ("recording stopped while the interface was still down") — never *Restored*; the
  live outage stays open in the Pulsator. Finalizing a session also closes any row still Open the same way, so a
  cleanly finalized session has no Open outage. An **Interrupted** session (crash, kill) keeps its Open rows: the end
  was not observed.
- **Session boundary:** a session holds attempts **sent** from Record on and events observed from Record on. An attempt
  already in flight when Record was pressed (seen in the test database ~14.5 ms before the start) is no longer added;
  earlier data only through the explicit pre-roll.
- **Rec starts at once** (Kura): automatic name "Pulsator <interface> — <date time>", pre-roll off. **Record
  options…** (module menu) opens a small overlay anchored to the Rec control — name, pre-roll, Start; Enter starts,
  Escape or a click outside closes. The inline setup panel is removed; the state is one compact line (red
  "● REC mm:ss", or the error), shown only while recording or after a problem. Same in Simple / Advanced, docked /
  detached.
- **Existing recordings are kept as they are.** No schema change, no migration, nothing rewritten: rows written by m4
  (including duplicated outage rows) stay untouched; see `docs/WINDOWS_VALIDATION.md` §53 for how to recognise them
  and the proposed, not implemented, repair.
- CI now prints a dependency report: resolved Microsoft.Data.Sqlite 11.0.1 (managed asset `lib/net10.0`),
  SQLitePCLRaw 3.0.5, native SQLite package 3.53.4, and `dotnet list package --vulnerable` for every project
  (none). A test checks that the loaded native SQLite is ≥ 3.50.2 (CVE-2025-6965).

### Added — Phase 6.5-m4: Pulsator Black Box / Recording
- **Explicit recording.** Pulsator gets **● Rec** (Advanced toolbar, Simple top-right, module menu). It opens a small
  panel: editable name (default "Pulsator <interface> — <local date time>"), optional **pre-roll** (default off),
  **Start recording**. While recording: red **● REC mm:ss** state, the button becomes **■ Stop recording**, which
  finalizes the session. One recorder per Pulsator instance, shared by Simple / Advanced and docked / detached.
- **What Record does and does not do:** nothing is recorded because a widget opens, monitoring starts, the view, theme
  or layout changes. Record **never starts monitoring** and never sends anything: with monitoring stopped or paused the
  session stays open and holds no measurement for that time (the state says "monitoring stopped: nothing measured
  until Play"; pause / resume / stop are recorded as events). Monitoring actions never stop or start a recording.
  Recording is not saved in the layout: it **never resumes after a restart**.
- **What is recorded:** the real finalized samples of the three probes (stream context + sequence identity, UTC send
  time, target, protocol, outcome; round-trip time **only** on an answer — never 0, never for a failure), the timeline
  events with their evidence (failures / recoveries with counts, link / adapter / Wi-Fi / configuration changes,
  user actions, sleep), observed outage spans (start, end or "end not observed", kind, evidence — updated, never
  turned into samples), and honest gaps when items could not be written. Session header: unique ID, name, UTC start /
  end, interface, probe context (targets, protocols, intervals), schema version, end reason.
- **Pre-roll** (explicit, default off): copies only what the Pulsator still holds in memory — samples of the current
  measurement context and events of the last **60 s** — marked as pre-roll. Nothing is synthesized or backfilled.
- **Shared storage foundation** (Module Kit boundary): `Core.Recording.RecordingWriter` — one per application, one
  background thread, bounded queue (20 000 data items), batched transactions (≤ 500), FIFO per session; callers never
  wait or touch the disk. Queue full → refused items counted and written as a **gap** with their real time range
  (state "Degraded"). Transient storage error (locked, disk full) → one bounded retry, then a counted loss; fatal
  (newer schema, damaged file, read-only, no permission) → recording disabled with a visible message; **monitoring
  always continues**. New project **`EvaPulse.Storage`**: `SqliteRecordingSink` (Microsoft.Data.Sqlite 11.0.1,
  SQLitePCLRaw 3.x, SQLite ≥ 3.50.2).
- **Database:** `%LOCALAPPDATA%\Clearcomputing\EVA Pulse\Recordings\EvaPulse.recordings.db`, created by the
  **first Record only** (no file, no folder before). Schema v1 (`PRAGMA user_version`): `session`, `measurement`
  (unique per context + sequence), `session_measurement` (attribution per session / consumer — two Pulsators sharing
  a stream store each physical sample once), `event`, `outage` (one row per span, updated), `gap`. Forward-only
  migrations in one transaction after a backup copy (`.v<n>.bak`); a newer or damaged database is **left untouched**.
  WAL journal, busy timeout 2 s. Sessions still open at start-up (crash, power loss) are marked **Interrupted** with the
  time of their last item; cleanly stopped ones are **Finalized**.
- **Retention (defaults):** at most **512 MB**, **90 days** and **500 sessions**, applied when a recording starts or
  stops: the oldest finalized / interrupted sessions are removed first; an open or protected session is never removed;
  only rows of the recording database are deleted, never any other file. Free space is returned (incremental vacuum).
- **Finalization:** Stop recording (user) → "stopped by the user"; closing the Pulsator → "Pulsator closed"; quitting
  EVA Pulse → "application closed", flushed within **3 s** (never an indefinite wait); anything unwritten stays open
  and becomes Interrupted at the next start.
- **Privacy:** recordings stay on this computer (no upload, no telemetry). They contain interface names, addresses,
  targets and timings of the monitored network. To remove all recordings, quit EVA Pulse and delete the `Recordings`
  folder above.
- Delivery: `EvaPulse.Storage.dll`, `Microsoft.Data.Sqlite.dll` and the native `e_sqlite3` (win-x64) are checked in
  the portable application. `Build-EVA-Pulse.bat` runs the new `EvaPulse.Storage.Tests` suite.

### Changed — Phase 6.5-m3.2: Pulsator signature instrument & outage visibility
- **Fix (Kura's Windows test): no graph in the workspace.** Docked, the workspace sizes a module to its content, so
  the Advanced timeline got its 60 DIP minimum — below the chart's drawing threshold once the m3.2 status lane was
  added (30 DIP on top) — and drew nothing. Docked it now has a fixed 270 DIP (the tile grows to it); detached it stays
  the stretch child and never goes below 120 DIP. The timeline sits in a rounded framed panel.
- **Observed outages are unmissable.** While monitoring runs (Play), an interface the Pulsator's own reads show down is
  an **outage span**: *Link down* (operational status down), *Wi-Fi disconnected* (no association) or *Adapter
  unavailable* (listed earlier in this observation, now absent — removed, disabled or driver reset, not
  distinguished). On the timeline: a red **dotted rail** in a status lane above the plot for the whole downtime
  (extending to now while open — the dots are a duration pattern, not one ping each), a red tinted band, a dashed red
  start line, a dashed green line when the interface is back (grey dotted when the observation ended), and the title
  with the duration ("LINK DOWN · 20 s · ongoing") when there is room. The RTT lines keep their gap. Hover: local
  start / end or ongoing, interface, evidence (detection by the read), "All three probes unavailable — no measurement
  (not counted as loss)", and when the probes answered again (link restored ≠ reachability restored).
- **Measured failed attempts** are red **diamonds** in the same lane, at their own times, aggregated per few pixels with
  the probe(s) and count on hover, whatever the series filter. A single failed ping is visible without marking the
  interface down; a 20 s outage is red even with zero measured failures (nothing could be sent).
- **Lights and state:** during an observed outage the three lights turn red ("Gateway: Link down — probe unavailable,
  no measurement"); the probes' own health, samples and statistics stay "unavailable", never a measured failure. The
  outage state is shown in red under the Simple latency ("LINK DOWN · 20 s") and as a badge in Advanced; the Internet
  RTT stays "—". Pause, Stop, sleep and an interface switch end the observation ("end not observed"), never a
  recovery, and never open a span; a link already down at Play shows "earlier start not observed"; a saved adapter
  missing from the start is not an outage (no evidence). When the IPv4 read loses the interface, the adapter list is
  re-read at once (passive) to tell a vanished adapter from a down link.
- **Simple — signature instrument:** three larger breathing lights across the top (GW · UP · NET, fine linking line),
  the Internet RTT centred below in a large numeral with a discreet "ms" between two fine decorative arcs (theme
  accent, faded ends — not a gauge), and a 46 DIP lifeline with the outage / failure lane. ≈ 320 × 210 DIP
  (content-fit; width 290–360).
- **Advanced — the graph gets the room:** without saved geometry the detached window opens (and switches to Advanced)
  at ≈ 660 × 460 DIP (`ModuleSizing.OpenAtPreferredSize`); the timeline is the stretch child on both axes. Saved sizes
  are kept (no reset). Themed compact check boxes (row filters, Full range) and Incidents toggle in every theme.

### Changed — Phase 6.5-m3.1: Pulsator readability & incident timeline
- **Readable scale:** latency / jitter use a robust **Auto** ceiling of the *visible* series (95th percentile of the
  per-column maxima, ×1.25 headroom, minimum 5 ms) with hysteresis (grows at once, shrinks after the lower level held
  3 s). A rare spike no longer flattens normal variation: it is clipped, marked **▲** in the series colour with its
  real peak on hover, and the chart says "▲ N ms clipped". Sustained elevation (> 5 % of columns) makes the scale
  follow. **Full range** checkbox holds the highest value. Loss stays 0–100 %. Data are never altered. The Simple
  lifeline uses the same robust scale and overflow marks.
- **Series filter (Advanced):** a checkbox at the left of each probe row shows / hides that probe's curve on the
  timeline — keyboard accessible, with tooltip, independent of the row's details disclosure, all shown by default,
  saved per Pulsator (`"plotted"` in its state; absent = all shown). Presentation only: leases, samples, statistics,
  health, alerts, events and dispatches are unchanged. With all three hidden the chart says so; events stay.
- **No main scroll bar:** the timeline shrinks first (min 60 DIP); a probe's details and the incident list scroll
  locally (max ≈ 220 / 160 DIP) with a themed thin scroll bar.
- **Range text:** the retention prose became a discreet **ⓘ** with its tooltip — "Data from 2 min only: monitoring
  started later." vs. the 15 min memory note (decided from the first sample ever kept, not the oldest kept).
- **Network black box:** every measured failed attempt is marked at its time; several in one pixel column are one
  wider mark with "×N" on hover (local time, probe, kind). Overlapping event ticks are grouped (larger dot, all listed
  on hover). Failure events carry probe, target, outcome, protocol (ICMP / DNS) and evidence ("measured ICMP echo" /
  "measured DNS query"); recoveries carry the number of failed attempts.
- **Interface events (passive, from the reads already made — no new timer or probe):** Ethernet / Wi-Fi link down /
  up (operational status), adapter no longer listed / listed again (removed, disabled or driver reset — not
  distinguished), Wi-Fi disconnected (last observed RSSI, "reason not reported") / connected, access point changed
  (roam, same SSID), Wi-Fi network changed, channel changed; addressing mode, IPv4 address / prefix, default gateway
  and DNS server changes; "DHCP lease renewed" only when Windows' recorded lease time changes for the same address.
  Each says *detected by a ~N s read (occurred up to that long before)*. A probe that can no longer run (route
  refused, no target) is a neutral "cannot run" event — never a loss. Pause, sleep and user actions stay neutral.
  The m3 generic "interface context changed" event is replaced by these typed events (user interface switch kept).
- **Incidents:** problem events (failure, link down, adapter gone, Wi-Fi disconnected) open an incident; it closes when
  every failed probe answers again and the link / Wi-Fi / adapter is back (Stop leaves it "end not observed").
  Changes up to 15 s before are listed as *correlated, not necessarily the cause*. Each incident: local start – end,
  duration, affected probes, **Observed** facts, **Possibly** a qualified reading from fixed rules (Wi-Fi reason
  unknown; Ethernet link loss not necessarily a cable; all three failed with link up → local path / gateway
  possible; gateway OK but upstream + Internet failing → upstream path possible, not a provider outage; only upstream
  → the hop may filter pings; only Internet → that target / path; DNS transaction failure → DNS possible; one attempt
  → transient) or *Cause unknown from the available evidence*. **Incidents (N)** toggle in the toolbar opens a
  keyboard list (no permanent table).
- **Simple polish:** three evenly spaced lights, a fine baseline above the lifeline.

### Changed — Phase 6.5-m3: Pulsator visual refit & timeline
- **Simple (small and light):** ≈ 232–280 DIP wide, content-fit height (≈ 125–165 DIP with the header). A compact
  Play / Pause control (its tooltip says Running / Paused / Stopped), three small health lights (GW · UP · NET) linked
  by a fine line, the **Internet** probe's current RTT (labelled; never an average of the three paths; "—" when
  stopped, stale or unavailable, "lost" when the latest attempt failed) and a thin 60 s **lifeline** of the three
  measured series (no axes, gaps and failure marks kept, no invented samples, no extra traffic). Interface choice,
  Play / Pause / Stop and Rediscover in the header menu.
- **Advanced (diagnostic instrument):** compact controls (interface, refresh, ▶ ❚❚ ■, state), the three lights, then
  exactly **three compact rows** — destination, current (ms), jitter (ms), loss (%) — with the series accent
  (Gateway green, Upstream amber, Internet cyan, from the theme). A row opens its **details & settings** disclosure
  (target, auto / manual, IP / host name, ICMP / DNS resolver and query, cadence, timeout, min / avg / max, counts,
  route evidence, alert and notification settings — editable even when the target is unavailable). The alarm line
  with Acknowledge stays on the row. The **timeline** below takes the remaining height: metric Latency / Jitter /
  Loss (definitions in the tooltip), periods 1m / 5m / 10m / 1h, ◀ ▶ (half a period, freezes), − + (zoom through the
  presets), **Freeze / Live**, the range in local time, an honest note when the range reaches beyond the 15 min kept
  in memory, and event ticks. Stretch on both axes; Simple and Advanced keep separate window sizes policies.
- **Health lights (measured, separate from alerts):** healthy = latest attempt answered and no measured failure in
  the last 60 s; degraded = answering, but measured failures in the last 60 s or above the user's own latency
  threshold; failed = latest measured attempt failed; inactive = stopped / paused / unavailable / discovering /
  waiting / no recent sample (text and tooltip say which). A slow breathing halo (≈ 3.2 s) around a stable dot, one
  shared clock for the whole app, idle when no light is visible, static under reduced motion. No fake activity pulse.
- **Timeline semantics:** jitter = |RTT(n) − RTT(n−1)| of consecutive answers of one context (none across a failure,
  gap or context change); loss = failed measured attempts ÷ measured attempts of the preceding 10 s, per context
  (local errors, cancelled, skipped, refused, unavailable are not attempts). Derived from the timestamped points, not
  from today's aggregate; min / max kept per pixel column (peaks survive), work bounded by the pixel width; a frozen
  unchanged range is not redrawn; hidden charts do no work. Lines never cross contexts, gaps, pause or sleep.
- **Events (real observations only):** amber — interface context changed while monitoring (address / gateway /
  adapter, from reads already made); gray — started / paused / resumed / stopped by the user, computer slept /
  resumed (Pulse Core's real power signal); red / green — a probe's first measured failure after an answer and its
  first answer after a failure. Bounded log (256). **Wi-Fi roaming is not marked**: no reliable roam event exists in
  the shared context yet (documented limitation, nothing guessed).
- **Notifications (m2 deferred, now done, opt-in per probe):** with alerts on — system sound (exclamation; asterisk for
  recovery), taskbar flash (3×, tray only: no activation, no focus stealing), restrained lights shake (≈ 0.4 s, 4 DIP;
  none under reduced motion, visible view only), recovery too. Default off; at most one notification per probe and
  kind every 30 s; Acknowledge silences the alarm line without stopping probes or faking recovery. Settings persist
  with the probe (`alerts.sound|flash|shake|recovery`, absent → off). No downloaded media, no new storage.
- Tests changed (authorized): Pulsator sizing is now per mode (Simple content-fit, Advanced stretch) in
  `WindowChassisTests` and `AdaptiveWorkspaceTests`; `WindowFitTests` accepts the Simple lifeline's thin fixed height
  and checks the Advanced timeline fills. CI now also builds PRs whose base is a milestone branch (`m[0-9]/**`).

### Added — Phase 6.5-m2: Pulsator Intelligence
- **Gateway from Windows' route.** The automatic Gateway probe uses the next hop of Windows' own route from the selected
  interface's address towards the Internet target (`GetBestRoute2`, read-only), so several gateways / metrics follow
  Windows' choice; without a route answer the interface's only gateway is used; several gateways and no route answer
  → *Unavailable* (never an arbitrary first entry). No gateway → unavailable, not failed.
- **Upstream discovery (bounded, interface-constrained).** While monitoring runs, the automatic Upstream probe sends
  TTL-limited ICMP echoes from the interface's own address towards the Internet target: TTL 2…8, 2 attempts each,
  1 s per answer — at most 14 requests and ~14 s per run. The first usable "time exceeded" sender after the gateway is
  the *observed upstream hop* (labelled: not proof of the provider or of a physical neighbour). Ignored: this computer,
  the gateway, the destination, loopback / link-local / multicast / broadcast / unspecified. Hidden hops are retried
  then skipped; the destination answering first, a router's "unreachable" or the bounds → *Unavailable* (no hop, no
  loss). The route towards the target is checked first: another interface / no route → nothing sent (Unsupported),
  manual target still possible. Runs start only on Play, on a context change while running (debounced 2 s), or with
  **Rediscover upstream hop** (More menu); never from opening, viewing, pausing or idle polling; Stop / context change /
  close cancel a run and a late result never replaces the current target. "Time exceeded" answers are discovery
  evidence only: no RTT, no loss, no history.
- **Host-name targets** (all three probes; IPv4 only): resolved with one A query through the interface's own DNS
  server (socket bound to the interface address, `IP_UNICAST_IF`), when monitoring starts or the context changes —
  never the system resolver. Unresolved → *Unavailable*, never loss. DNS checks keep a genuine DNS transaction; the
  resolver (target) and the query name stay distinct.
- **Measured statistics.** *Current* = latest sample only when recent (≤ 3 cadences, at least 5 s, + timeout) and the
  probe runs; "lost" when that attempt failed; "—" otherwise. *received / sent* for the last 60 s and since Play
  (local errors apart). Jitter = mean |RTT(n) − RTT(n−1)| over consecutive answered samples of the last 60 s, in ms,
  shown from 2 pairs (3 answers), "—" before. Min / avg / max and loss with denominator unchanged. 15-minute RAM
  history and context segments unchanged; no new disk persistence.
- **Alerts (opt-in per probe).** Off by default; settings: latency threshold (ms, optional), measured failures in a
  row (default 3), slow answers in a row (3). States: *Degraded* (latency) and *Failing* (failures) distinct;
  **Acknowledge**; *Recovered* after a healthy answer. Only measured samples of a running probe count: local errors,
  cancelled attempts, stopped / paused / unavailable / discovering / route-refused states and sleep never alert and
  end an alarm without a recovery claim. Notifications (sound, taskbar flash, toast, shake) are **deferred to m3**:
  m2 delivers the state, the policy and an `AlertChanged` event, nothing inert in the UI.
- **Sleep through Pulse Core.** The real suspend / resume signal now reaches Pulse Core for every consumer (Pulsator,
  IP instances, Classic): nothing is sent while asleep (in-flight cancelled, never loss), every stream starts a new
  context on resume, schedules restart from now (no catch-up burst). Pauses still apply.
- **Classic: strict explicit adapter.** A Classic adapter chosen by the user is `InterfaceConstrained` (that interface
  or nothing); automatic selection stays automatic.
- **m3 data, no m3 layout:** per-probe `Health` (inactive / healthy / degraded / failed) and `InternetLatencyText` (the
  Internet probe's current RTT, the single latency of the future Simple view). Minimal settings UI: target (address or
  host name), alert fields, Acknowledge, Current and counts rows (Advanced).
- Validation: `ProbeTargetText`, `PulsatorAlertSettings`; saved Pulsators migrate (no alerts key → off; manual targets
  kept). Test expectation changed (authorized): `"abc"` is now a valid host-name target.

### Changed — Phase 6.5-r5.4.4: IP Navigator Configuration Overlay (Eva / Kura directive)
- **Compact overlay instead of the review dialog** for the normal apply paths: DHCP switch (freeze / return), Simple and
  Advanced Apply, Return to DHCP, Restore previous. It shows the transition (e.g. `DHCP → Static`), a one-line target,
  only the changed values (old → new), short notices with their explanation in a tooltip, the former detailed review
  on demand (Details), and Cancel (× / Escape). It writes through the same typed request, validator, elevated helper,
  per-interface gate, fingerprint revalidation, rollback and read-back. The old dialog remains for the full editor
  (Edit IP…, profiles, entering an address when there is no usable lease).
- **DHCP → Static** stages exactly the current lease: address, prefix, gateway, DNS list (all of them, up to the
  existing limit of 8, in order; automatic gateway metric). 169.254 / missing / last-known values are never frozen
  (the editor asks for an address instead). Amber notice: freezing does not reserve the address on the DHCP server.
  Availability checks of the adapter's own address are reported *not applicable*, never as a success.
- **Static → DHCP**: no target-address check; the result shows what the read-back saw ("DHCP on · no lease yet" until
  a lease is actually read).
- **Optional Check** (one click, one address): ARP (qualified: an answer with the gateway's MAC — proxy ARP — or an
  address already in Windows' neighbour cache is reported *ambiguous*, not proof), one ICMP echo, TCP connects to 22,
  80, 443, 445, 3389 (connect and close; a refusal / reset counts as a host answering). All bound to the adapter's own
  address and index, on its own subnet only; off-link, disconnected, own or local-duplicate addresses are reported
  skipped / not applicable without sending anything. Bounded timeouts, cancellable, results invalidated when the
  draft, adapter or configuration changes. "No conflict detected" needs ARP and ping both silent and is never called
  a guarantee.
- **Apply / Force Apply**: Apply appears only after a clear check (or when no address check is meaningful); otherwise
  **Force Apply** is available at once (also during a check, which it cancels; no probe is sent). Validation errors, a
  local duplicate, a changed or missing interface, and the helper's own checks cannot be forced. Success collapses the
  overlay and the module shows a brief ✔ line; failure / rollback keeps it open with the truthful outcome.
- **Anchored overlay host (Module Kit)**: an owned, opaque, themed window (no taskbar button, never globally topmost),
  placed right, then left, then below the IP Navigator, otherwise over it, inside the monitor's work area with internal
  scroll; it follows moves / resizes / DPI, re-anchors after dock / detach, hides with its owner, closes without
  writing if it cannot re-attach. One active overlay at a time; other instances keep their drafts. Takes no layout
  space. The DHCP switch keeps showing the actual mode and is outlined while a DHCP change is pending.
- **Overlay grows instead of scrolling (Kura's test).** It was capped at its opening height, so the Check rows got a
  scroll bar; it now grows downward in place and moves up only at the bottom of the screen (scrolls only if taller
  than the screen). Second fix after Kura's re-test: the shown window did not follow its content with SizeToContent
  alone; it is now re-sized explicitly from the content's desired size whenever the content changes size. The scroll bar
  is now off unless the content is taller than the screen (a click could still make one appear after rounding).

### Added — Phase 6.5-r5.4.3: DHCP switch (IP Navigator, Kura's request)
- **One-click DHCP on / off at the top right of IP Navigator** (beside the monitoring status). The switch shows the
  interface's real mode (green = DHCP). DHCP → off opens the review of a fixed IP that keeps exactly what DHCP gave
  (address, mask, gateway, DNS — the existing "Use current DHCP configuration" rule: a self-assigned 169.254 address
  is never copied, the editor then asks for one). Off → on opens the review of "Return to DHCP". As every IPv4 change,
  nothing is written before the review is confirmed (conflict check, rollback and previous configuration unchanged).

### Added — Phase 6.5-r5.4.2-C: developer-only transparency prototype (separate checkpoint)
- **Opt-in, developer only, IP Navigator only.** Set the environment variable `EVA_PULSE_DEV_WINDOW_OPACITY` to a value
  between 0.5 and 0.99 (e.g. `0.85`) before starting EVA Pulse: a detached IP Navigator window is then created as a
  layered window (`AllowsTransparency`, decided in the constructor before the first show) whose panel surface is drawn
  at that opacity; text, fields, tiles and the edge stay opaque (window-scoped `PanelBrush`, rebuilt on theme change).
  Unset / invalid → every window opaque, exactly as before. No theme key, no schema 2, no Shipyard control, no
  `Window.Opacity`; the Dock, the Workspace and every other module are untouched. Trade-offs found: no DWM border /
  rounded corners / shadow on a layered window (the 1 px WPF edge is drawn instead), software-composited window (cost
  grows with size — fine for IP Navigator, not for Shipyard / Pulsator), and the choice cannot change while the window
  is open (re-hosting needed). For Kura and Eva to judge on real hardware before any product decision.

### Fixed — Phase 6.5-r5.4.2: Window fit (checkpoint A + B)
- **Detached Pulsator / Probe Launcher did not fill their window (Kura's tall Pulsator).** Causes, read from the code
  (to be confirmed on Windows): (1) the window hosts the module in a vertical `ScrollViewer`, which measures its content
  with an infinite height, so a stretch module always kept its natural height — the window background (pale in Crystal
  Blue) showed below it; (2) Pulsator's chart had a fixed 170-DIP height inside a `StackPanel`, so even with room it
  could not grow; (3) the window's minimum width (320) was below the module's useful minimum (Pulsator 360, its
  controls row ~400) while the host never scrolls sideways, so the header and controls were cut on the right; (4) saved
  bounds were restored without normalizing a too-tall or too-narrow size. Fixes, in the shared host: for stretch modules
  the content's minimum height follows the viewport (it fills the window, and scrolls inside only when the window is
  lower than the content); the window's minimum width comes from the module's metrics (within the work area); restored
  sizes are normalized by one tested rule (`DetachedWindowFit`). Pulsator: header, controls and probes keep their
  natural size and the chart takes the remaining height (min 170); the adapter / play controls wrap to a second line
  when narrow; the chart caption wraps. Content-fit modules (IP Navigator, WiFi Comms, Gallery), Space Shipyard and
  docked modules: unchanged rules; the r5.4.1 hit-test / sizing blocks are untouched.
- **Pulsator interface selector blank.** The box selected by value (`SelectedValuePath="Id"` + `SelectedValue`): a list
  rebuild clears the items (the control pushes null back, which the model ignores without the box re-reading it) and
  the value lookup could miss. The box now binds `SelectedItem` to `SelectedAdapterChoice`, which always returns the
  listed instance of the selected adapter (case-insensitive id), is raised after every list rebuild, ignores the null
  the control sends while its list is cleared, and selects through the same path as before. Not reproduced here
  (no Windows): to confirm on Kura's machine; nothing is selected that the model does not hold.
- **Workspace compact chrome.** The two permanent lines (instructions, "some modules have less room…") are gone: a
  small themed `?` (tooltip after ~1.5 s, focusable, help text for screen readers) holds the instructions; a `!` sign
  appears only when zones are really constrained after local borrowing, with the details in its tooltip (click: Edit
  layout). Edit layout is a themed toggle (it was the default white Windows toggle); the edit-mode guidance stays
  visible while editing. Bounded Workspace and local borrowing unchanged.

### Changed — Phase 6.5-r5.4.1: Window & Shipyard polish (checkpoint)
- **Detached module windows (chassis), the Pulse Dock as reference.** Causes of the thick side bands and the phantom
  resize areas: (1) the module windows used a standard window style with WindowChrome and `SizeToContent`, so WPF added
  a frame that does not exist to the window size (empty bands, resize areas outside the visible module); (2) a capped
  module (IP Navigator, 420 DIPs) got a window 24 DIPs wider than its content (`ContentFrameWidth`), shown as two side
  bands; (3) the module's docked frame (1 px, rounded) was drawn inside a square window, giving a second edge. Now:
  `WindowStyle=None` like the Dock; the window is exactly as wide as the content may be; Windows 11 draws one thin border
  (theme border colour) with small rounded corners, as for the Dock (a 1 px WPF edge elsewhere); the module's own frame
  is not drawn in a window (`Module.FrameThickness` / `Module.FrameRadius` resources; docked modules keep it).
- **Resize only on the module's axes.** Content-fit modules (IP Navigator, WiFi Comms, Theme Gallery, the sample) can no
  longer be resized vertically: the top and bottom resize bands answer caption / client (side corners stay horizontal)
  and a vertical sizing that still starts (system menu, keyboard) keeps the height. Probe Launcher is now resizable on
  both axes, like Pulsator and Space Shipyard. A window is never wider than its monitor's work area.
- **Space Shipyard studio:** Colours | Appearance | Live preview side by side (opens at 1120 × 660 when the monitor
  allows; two columns from 640 DIPs, one below; each pane scrolls inside). Compact project bar (source, name, author)
  with state chips (Official · read-only, Draft · not saved, Applied, Testing on Workspace); the eight main colours
  always visible, the derived / overridden ones in collapsible groups; compact rows (swatch, label + state, hex, derive
  again, revert; ⚠ with the reason in its tooltip); appearance sliders with their value (range and default in the
  tooltip); problems summarised ("2 problems") with the details on demand; one persistent action bar.
- **Not in this checkpoint:** real desktop transparency of detached windows (window / panel / border opacity) — see
  ARCHITECTURE r5.4.1 for the technical findings and the proposed path; nothing is faked meanwhile.

### Fixed — Phase 6.5-r5.4 addendum: bounded Workspace
- **The Workspace is a finite space.** Before, the zones area took a minimum width = for every zone, its widest
  module's minimum width ÷ the zone's share (r5.1 kept this width rule). A module wider than its zone (for example a
  window dropped into a narrow zone) therefore made the whole canvas wider than the window, with a global horizontal
  scroll bar; separators were then limited against that enlarged canvas, so the layout could not be brought back. Now
  the zones always fill exactly the visible area (no global scroll bars, the canvas never grows on either axis):
  - a zone narrower than its widest module first **borrows width from a directly adjacent empty zone of the same row**
    (the r5.1 local rule, now on both axes: one local separator, never welded or shared, every other zone and separator
    unchanged, the donor keeps its small minimum; temporary, never saved);
  - otherwise the zone's content keeps its useful width and **scrolls inside the zone** (headers and actions reachable);
    a note says "Some modules have less room than they need: they scroll inside their zone";
  - resizes, monitor / DPI changes and restored layouts are projected from the saved shares (no drift; temporary
    adaptation never saved); a previously oversized saved layout loads bounded and its separators move again — no reset.

### Added — Phase 6.5-r5.4: Space Shipyard (theme editor)
- **Space Shipyard** (new single module, Module Kit path; wrench icon; "Theme Editor — Create and customize EVA Pulse
  themes"): opened from the Theme Gallery (Space Shipyard… button, Edit in Space Shipyard on any card, module menu) and
  the Modules menu; no new Dock tile. Opens as a resizable window (two columns from ~720 DIPs: settings left, previews
  right; one column with local scrolling below, also when docked).
- **Draft of a theme:** source (official or personal), name, author. Official themes are never written: saving an
  official source creates a new personal theme; "Save" updates a personal source in place (same id). Save, Save as new,
  Save & apply (saving is not applying), Export (the draft, not saved), Reset to source and Discard (ask first when
  changed). The state line says source, draft, applied theme and test in words.
- **Colours:** the 25 schema-1 keys in groups (surfaces, lines, text, accent, status, series) with swatch, hex box,
  Required / Override / Derived, "derive again" for an override and "revert to source"; an HSL picker for the selected
  colour. Changing a required colour recomputes every colour that is not overridden. **Appearance:** the six schema-1
  values with their ranges, units and defaults. Every value is validated by the same builder as files
  (`ThemeFile.Build`); problems (contrast pairs, ranges, name) are listed; an invalid draft cannot be saved or tested
  and the previews keep the last valid draft. Typography and per-module settings are not part of schema 1 and are not
  offered.
- **Live previews** (illustrative data, documentation addresses 192.0.2.x): Dock icons (shown with glow, hidden, activity
  dot), WiFi Comms dial, IP Navigator rows, Probe Launcher orbit with satellites (decorative rotation; still with
  animations off), Pulsator chart series, buttons, text box and tooltip. They use the draft's resources scoped to the
  preview (the application's theme is untouched), rebuilt after a short pause while a slider moves.
- **Test on Workspace:** applies the valid draft to every window temporarily through the theme service (one session;
  never saved; follows the draft after slider drags pause). Stop from the editor, the Gallery banner or the Dock's TEST
  button (shown only during a test). A Gallery choice ends the test and wins; closing the editor, Discard or quitting
  ends it; a restart shows the saved theme.
- **Files:** a theme file now keeps the colours the theme states (required + overrides) — derived ones are derived again
  by the reader, so the palette and the overrides read back identically.
- **Polish:** Probe Launcher orbit tracks use the theme's `muted` colour (contrast-checked, adjustable) instead of a
  faint border. Pulsator adapter selector: it showed an empty box when the saved id differed in spelling (case) from the
  adapter's id, or after a list refresh; the selector now uses the adapter's own id and is re-synchronised after every
  read (a missing selected adapter stays listed as last known).

### Added — Development tool: Ship Update (6.5-r5.3-ship1, Kura's request; not for the published release)
- `tools/dev/Update-EvaPulse.ps1` (+ `.cmd` launcher): installs the newest green GitHub build of EVA-Pulse over the local
  copy and restarts it with the same settings. Uses the GitHub CLI signed in with your own account (no token stored);
  on a computer without it, installs gh with winget and opens the GitHub sign-in (skipped when already there). Backs the
  folder up, copies the new Application files over it without deleting anything (portable `EvaPulse.settings.json`,
  profiles and other files stay), restores the backup if copying fails.
- Dock **Ship Update** button, shown only when `Update-EvaPulse.ps1` is next to `EvaPulse.exe`: asks first (refused
  while an IPv4 change runs), starts the script in a console, quits normally; the script waits for EVA Pulse to close
  and always reopens it, updated or not.

### Added — Phase 6.5-r5.3: Theme Engine & Theme Gallery
- **Theme engine:** one theme service (`ThemeService`), validated immutable themes (`ThemeDefinition`), one list of
  theme resources (`ThemeResourceMap`: semantic tokens plus the pre-r5.3 keys as aliases) and one application path:
  the theme dictionary is built completely, then swapped in one step on the UI thread; views use `DynamicResource`, and
  bindings whose converters pick colours and controls that draw in code (charts, gauges, halo, orbit, IPv4 boxes, the
  Windows 11 border) are refreshed. No view model is recreated; nothing is sent, applied, reset or re-selected.
  Hard-coded colours were removed from every view (a test keeps it so).
- **Official themes:** Upper Deck (default; the r5.2 palette), Clear Lab (light neutral), Crystal Blue (light glacier
  blue with lightly translucent panels — composited opacity, no blur). Read-only; exportable and duplicable. Same file
  format and validator as personal themes.
- **Theme Gallery** (new single module, Module Kit path: dockable, detachable, shared header): Official and My
  collection cards with a miniature instrument preview in the theme's own colours (simulated values), swatches and an
  active mark (check + words); one click applies globally (the Gallery included); Import…, Export (card), Duplicate and
  Remove (right-click), Restore default. Shows the real outcome of each action. Palette icon beside the Probe Launcher.
- **Portable theme files** `.evatheme` (UTF-8 JSON, schema 1): strict size, depth, keys, types, ranges, `#RRGGBB`
  colours and contrast checks; refused files change nothing. Data only. See `docs/THEME_FORMAT.md` and
  `docs/themes/`.
- **Global Simple / Advanced:** a sliders command in the Dock for every open module that offers both views (shown,
  docked, in a window, minimised or hidden): S / A / M letter and words in the tooltip; click = Simple → all Advanced,
  Advanced or Mixed → all Simple; right-click = Set all Simple / Set all Advanced. Header toggles and per-instance
  persistence are unchanged; closed modules are not opened.
- **Names:** Access Point → **WiFi Comms**, IP Configuration → **IP Navigator** (adapter suffix kept: "IP Navigator —
  Ethernet"); Pulsator, Probe Launcher and Workspace unchanged. Type ids, instance ids, settings keys and migrations
  are unchanged. New icons: crosshair (IP Navigator), palette (Theme Gallery).
- **Dock polish:** no tile squares; a module icon is neutral while its module is not shown and takes the accent with a
  subtle static glow when shown (visibility, not monitoring; IP family = any shown). Hover highlight, focus ring,
  delayed themed tooltips (~1.5 s). The status marks are kept; the Probe Launcher dot shows Pulse Core activity in the
  healthy green (it was the accent colour). Accent-filled buttons and badges use a fill adjusted for readable text.

### Changed — Phase 6.5-r5.2.1: Module Polish & Interaction Fixes
- **Access Point — its own Wi-Fi source (fix):** the module no longer follows the Classic monitored adapter. Before, a
  wired Classic adapter (or a change back from Ethernet to Wi-Fi) left it inactive ("not a Wi-Fi adapter") until a
  restart. A selector with ↻ (shown in both views) offers **Auto** — the associated Wi-Fi adapter first, else the one
  already read, else any present Wi-Fi adapter — or one explicit Wi-Fi adapter, which is never replaced by another (shown
  "not present" while missing). The choice is saved (`wifiAdapterId`; absent = Auto). The source follows the shared
  passive adapter read: hot-plug, removal and reappearance rebind while the app stays open. A change of source restarts
  AP tracking (it is not counted as a roam) and a read still running for the previous adapter is dropped, so no
  RSSI / BSSID / SSID from it is shown as current. When the Classic adapter is the same Wi-Fi adapter, one read serves
  both; otherwise the AP has its own passive WLAN read at the same cadence. No network probe is added.
- **Access Point — Simple:** the network name (SSID) is shown apart from the access point name (alias / manufacturer /
  BSSID); "No access point" when none.
- **IP Configuration — Simple:** refined rows (aligned labels, monospaced values, thin separators, shared tokens).
  Double-click a value — or its ✎ button (keyboard) — to edit it inline. This edits the **same** draft as the Advanced
  view: same validators, and **Review & apply…** opens the existing review (adapter and every change shown, confirmation,
  privilege, rollback). Opening a field, Enter, Escape, focus loss or a mode switch never applies anything. Apply and
  Discard appear only for a changed draft; Discard puts the draft back (the active configuration, else the draft as it was
  before) and never changes Windows. Changed values show "→ draft …"; a notice says when a DHCP interface would become
  static, when more than two DNS servers are active, or when the values are last known.
- **Probe Launcher — living constellation:** the satellites turn slowly around the Pulse Core (one animation of the orbit
  panel, 20 fps, decorative; still when hidden, unloaded or with Windows animations off); each carries its own upright
  target label, trimmed to its slot (full text in the tooltip); larger satellites with a restrained glow. The flash is
  still the real-dispatch halo. Bounded to 12 + "+N".
- **Version:** the footer shows the delivery version from `release.json` (build-time informational version); the
  assembly version stays 0.1.0.

### Added — Phase 6.5-r5.2: Module Experience (Simple / Advanced)
- **Mode contract:** an optional Simple / Advanced capability of the shared ModuleShell (`HostedModule.
  SupportsPresentationModes`, `PresentationMode`, `TogglePresentationModeCommand`). Modules that offer it show a sliders
  button in their header (tooltip, accessible name, keyboard); others show nothing. Simple = observe and understand;
  Advanced = analyse and configure. Both views use the same live view model, drafts, adapter, leases, histories and
  monitoring: switching never applies, starts, stops, resets or sends anything, and every command stays reachable
  (a running monitor can be stopped from Simple).
- **Persistence and migration:** the mode is saved per instance with the window state (`"mode": "simple" | "advanced"`).
  New instances start Simple; instances saved before r5.2 (no `mode`) keep their full view (Advanced). An unknown value
  is reported as an invalid setting and treated as absent.
- **IP Configuration — Simple:** large IPv4 with copy, adapter selector with refresh, connected / disconnected,
  DHCP / static, link speed, subnet / gateway / DNS with copy, latency while monitoring. Values say whether they are
  current, last known (interface absent or link down) or not available yet. Advanced keeps the existing view.
- **Access Point — Simple:** a thin arc dial of the RSSI in dBm (−90…−30 dBm), kept distinct from the Windows quality
  percentage; SSID / alias, band / channel, roams. Advanced keeps the existing details.
- **Probe Launcher — Simple:** Pulse Core at the centre with one satellite per actual shared stream (at most 12, the rest
  counted), counts, engine status, global pause / resume. Satellites flash only on a real dispatch (existing emission
  halo, no timer of its own, static with Windows animations off); nothing runs while the view is hidden.
- **Pulsator:** interim — the mode contract is wired; Simple hides the editing and statistics controls (no inert
  control). The full Simple design is milestone m3.
- **Upper Deck tokens:** `Themes/Tokens.xaml` — shared colour, instrument, spacing, radius and motion resource keys
  used by the Simple views, ready for future themes. No theme engine (r5.3) or theme editor (r5.4) in this version.

### Fixed — Phase 6.5-r5.1: Interface Stability
- **BUG-01:** the expanded Workspace no longer stays above other applications. `MainWindow.Topmost` was bound to the
  Pulse Dock pin in both modes; it now follows `IsShellTopmost` (pinned **and** collapsed). The Dock pin is kept.
- **BUG-04 / UX-01:** adapters plugged or removed while EVA Pulse runs reach every selector. The shared
  `InterfaceContext` listens to Windows change notifications for every module; the Classic selector has its own
  selection on it (it was re-read only after an address notification); the Pulsator lists adapters without link (up
  first). A **Refresh** button beside every adapter selector re-reads the list (bounded: clicks within 500 ms reuse the
  last read; passive; never changes a selection; never sends anything).
- **BUG-06 / BUG-03 / UX-03:** opening Access Point details no longer grows the whole Workspace. The view no longer
  derives a global minimum height from content ÷ zone share. A zone's hard minimum is the tallest widget's useful height
  in its current state (stacked widgets scroll inside their zone); dividers use it. A zone that needs more height first
  **borrows from a directly adjacent empty zone** through the one boundary between them — only when that boundary
  borders exactly these two zones and is not aligned or shared; every other zone and separator stays exactly as it was.
  The borrowed space is temporary (the saved layout is the user's base, never written with it) and is given back when no
  longer needed; edits during a drag apply to the base. Without a legal donor the zone shows its own scroll bar.
- **BUG-05 / UX-02:** module windows have a per-axis sizing policy (`ModuleSizing`): content-fit height by default (a
  manual resize snaps back to the content, no empty backdrop), stretch height for the Pulsator chart (its height is
  restored), useful maximum width for IP Configuration (420 DIPs of content).

### Added — Phase 6.5-r4: Module Kit (registry-driven creation, coordinators, example, guide)
- **Registry-driven creation:** `ModuleDescriptor` gained `Factory`, `DefaultWindow`, `Summary` and
  `InLauncherCatalogue`; the former Pulse Dock catalogue record (`InstrumentDescriptor`) is folded into the registry
  (the instrument list reads the descriptors flagged for it). `ModuleServices` (shared interface context, clock, log,
  confirm), `ModuleCreation`, `IModuleState` (own settings, per instance, versioned) and `IModuleTick`.
- **Coordinators extracted from `MainViewModel`:** `ModuleCoordinator` (open / show / restore at launch / close of
  registry-created modules, per-instance settings in the `moduleState` section) and `ModuleStateStore` (module
  settings sections with the newer-state backup rule, formerly inline in `MainViewModel`).
- **Module Kit sample** (`moduleKitSample`): an interface-note example module (own identity, own interface selection,
  own settings, tick, dock / detach, restore, forget on close). Reads interface names only; sends nothing. Pulse Dock
  main menu → **Modules** lists the registry's factory-created types.
- **docs/MODULE_KIT.md:** developer guide, lifecycle guarantees, limits, and the future storage boundary (architecture
  note only: no SQLite dependency, database or storage code).

### Changed — Phase 6.5-r3: module registry and generic Dock / Workspace hosting
- **Module registry** (`Presentation/Modules`): `ModuleDescriptor` (stable type id distinct from instance ids, name, icon,
  single / multiple instancing, capabilities, state version, default zone) and `ModuleRegistry` (registered once at
  composition; duplicate or malformed type ids refused; no DLL loading or discovery). Built-in types: Access Point, IP
  Configuration, Probe Launcher, Pulsator. The former Pulse Dock catalogue record is renamed `InstrumentDescriptor`.
- **Common placement form** (`HostedModuleLayout`: type, instance, zone, open, window state). Access Point and IP keep
  their format-2 storage and are read through the same form (`WorkspaceLayout.Placements`, `PlacementOf`,
  `WithPlacement`); every other module type is stored in the same `modules` array of the `workspace` section, with its
  type id. Topology changes (merge, reset, undo), `Clamped`, session reset and "without placement" apply to all types.
- **Generic hosting** (`WorkspaceViewModel.OpenHosted` / `CloseHosted` / `SaveWindow`): zone placement, stack order,
  zone minimums, Move to, Dock / Detach, hide, pin and window bounds work the same for every module type; the window
  host and `OpenModules` take hosted modules from the Workspace (no per-type list).
- **Probe Launcher and Pulsator can be docked** (authorized behaviour change): More → Dock / Move to zone, grip drag onto
  a zone, Detach back to a window. Defaults unchanged: a new Pulsator opens in its window; the Probe Launcher is closed
  at every launch and reopens where it was (zone or window). A closed Pulsator's placement is forgotten with it.
- **Migration:** 6.5-r2 files are read unchanged (no hosted entry → identical workspace JSON). A Pulsator or Probe
  Launcher without a Workspace placement keeps the window state of its own section, which is then written in the common
  form. Placements of module types this build does not host are kept, never hosted, and written back with any keys this
  build does not manage; duplicate instance ids keep the first entry (with a warning).
- **One view template per module type** (`App/Themes/ModuleTemplates.xaml`), used by Workspace zones and module windows.
- CI also builds dependent PRs stacked on `r<n>/…` branches.

### Changed — Phase 6.5-r2: consolidation step 2 (InterfaceContext, ModuleShell, window contract)
- **`InterfaceContext`** (`Presentation/Interfaces`): one shared, passive read of the adapter lists for every module
  instance (bounded: every 5 s, sooner after a Windows change notification; the full interface list only while an
  instance shows it). Each instance owns an `InterfaceSelection` (its own selected adapter; no global module selection;
  the Classic monitoring selection is unchanged). IP instances and Pulsators use it; disposing an instance releases its
  selection. Only operating-system lists are read: no probe, no packet.
- **Pulsator:** its interface list now follows adapters that appear or go away while it is open (it was only read when
  the Pulsator opened or its interface changed).
- **`ModuleShellHeader`** (`App/Views`): the one header of every module view — grip and drag gestures, type icon,
  heading, More / Minimize / Pin / Close, and the More menu (module entries, then the common window section Dock /
  Detach and Move to zone, shown only for modules that can dock). Access Point, IP Configuration, Probe Launcher and
  Pulsator use it; their copied header XAML, menu-opening and drag code is gone. Visible difference: in the Access Point
  and IP More menus, Dock / Detach and Move to zone are now grouped at the end (every command is kept).
- **`ModuleWindowState`**: the common window and persistence contract (floating, recalled, hidden, minimised, pinned,
  bounds) captured with `HostedModule.WindowState` and restored with `ApplyWindowState` (normalised: a window-only
  module is always a detached window). Same JSON keys as before: existing settings files are read unchanged.
- **Versioned module state:** Pulsator entries and the Probe Launcher section are stamped `stateVersion: 1`; files
  without it (6.5-m1 / r1) are read as before. State written by a newer version is read for the keys this build knows,
  and a backup copy of the settings file (`…before-6.5-r2-module-state-…`) is written once before it is rewritten; if
  that copy fails, those sections are left untouched for the session.
- **Pulsator:** a minimised Pulsator window is restored minimised (as Access Point and IP windows already were).
- **Delivery:** one CI artifact, `Eva Pulse - Module Kit V6.5-r2`, with `Application/`, `Source/`, `TestResults/`, the
  build manifest (exact commit) and the root documents; the name comes from `release.json`.

### Changed — Phase 6.5-r1: consolidation step 1 (shared Pulse consumer) — no visible behaviour change
- **`PulseProbeConsumer`** (`Presentation/Probes`): the one Pulse Core consumer component for modules — subscribe /
  update / pause / resume / release a lease, deliver each attributed sample once (cursor), report a new measurement
  (first read or a different stream) and a new context (renewal), statistics, and the shared state / route texts.
  It never sends anything itself; no scheduler or transport was added.
- **IP instance ping** and **Pulsator probes** now use it (their duplicated lease / cursor / state code is gone). Same
  semantics: interface-constrained, consumer pause (nothing attributed), refusal → released and reported, link loss →
  released, no fabricated loss; IP texts unchanged.
- **Fix:** the Pulsator interface selector showed the raw `NetworkAdapterInfo` record instead of the adapter name
  (explicit item template; the themed ComboBox selection box now also honours `DisplayMemberPath`).

### Added — Phase 6.5-m1: Pulsator (live widget) — milestone 1 of 5
- **Pulsator** (`Presentation/Pulsator`): a heartbeat instrument per interface — several instances (Ethernet, Wi-Fi,
  VPN…). Primary Dock tile (heartbeat vector icon, before Workspace): none open → a new Pulsator on the next interface
  without one; otherwise show / hide them all; menu: New Pulsator. Green mark while any Pulsator monitors.
- **Three editable probes**: Gateway (green; automatic: the interface's gateway, ICMP, 200 ms), Upstream (amber; route
  discovery arrives in m2 — until then *Unavailable, manual target required*, nothing sent, never a loss; 1 s) and
  Internet (cyan; 1.1.1.1 Cloudflare, ICMP, 500 ms). Each: label, IPv4 target (empty = automatic), ICMP ping or a
  genuine **DNS check** (real query to the target as resolver, with its query name — explicitly not a ping to a DNS
  server; default 1 s, never faster than 500 ms), timeout (50 ms – 10 s) and cadence (Pulse Core bounds). Restore
  default. Invalid edits are refused with the reason and change nothing.
- **Explicit Play / Pause / Stop per instance.** Opening, hiding, moving or ticking the widget sends nothing. Play: one
  Pulse Core lease per probe, **InterfaceConstrained** to the selected interface (route mismatch / no route: nothing
  sent, shown as such; no fallback to another adapter). Equivalent requests share streams with Classic, IP instances
  and other Pulsators (one send per slot; slower consumers keep one sample per own interval). Pause: the leases stay
  paused — nothing attributed to this Pulsator while other consumers continue (6.4.1-fix3). Stop releases them. Link /
  address loss releases (Waiting), never fabricated loss.
- **Per-probe readings**: last result, min / avg / max and jitter (last 60 s), loss with denominator and period
  ("lost / attempts (%) · last 60 s" and "since Play"; local errors listed apart, never loss), cadence (and the shared
  stream's faster cadence when relevant), route check text.
- **Live chart** on the existing bounded RAM history (1 / 5 / 15 min; per-series colours and cadences — `LatencyChart`
  gained optional brushes, per-series intervals and an empty-chart text). The full timeline arrives in m3.
- **Persistence**: open Pulsators (interface, probe settings, window bounds, pin, hidden) in the `pulsators` settings
  section; restored **stopped** — monitoring never resumes by itself. Close asks first while monitoring.
- **m1 limits (planned later in 6.5):** window only (Workspace docking: m3); IPv4 targets only (host names: m2);
  upstream discovery, network-change markers, power forwarding, Classic manual-adapter constraint, alerts (m2);
  timeline (m3); Record / SQLite (m4); sessions, import / export (m5).

### Changed / Fixed — Phase 6.4.1-fix4 (Windows testing)
- **Pulse Dock in the taskbar thumbnails.** The shell now keeps its taskbar button in compact mode too (it was removed
  while compact since 6.2.2-a4 / 6.3.2-a1), so hovering the EVA Pulse taskbar icon shows the live Pulse Dock beside
  the Probe Launcher and widget windows — and no stale Workspace thumbnail. Same ITaskbarList path; the window is never
  hidden / re-shown for it.
- **Dock under a top taskbar.** After a collapse (native or managed placement) and when placing the compact Dock at
  start, the Dock is now checked against its monitor's work area and pulled inside if needed (taskbar top / left /
  right / bottom); the corrected position is saved. Saved positions were only checked "on a screen", which a spot under
  the taskbar satisfies.

### Fixed — Phase 6.4.1-fix3: a paused consumer no longer receives shared samples
- Found in Windows testing: pausing the Classic Internet consumer while an IP instance kept the shared 1.1.1.1 stream
  running left isolated points on the Classic chart (one per shared send, at the IP cadence) and kept counting them.
  `PulseConsumerView.OnSent` now excludes every send while the consumer is paused (neither sample nor loss); its
  statistics and chart resume with the next send after Resume. Test: `Pausing_one_consumer_leaves_the_other_running`.
- Probe Manager stream list: rows were dark text on the dark panel (default list item colours) — now light text,
  hover tile, selected row with a cyan border (shape, not only colour).

### Added — Phase 6.4.1: Probe Launcher & Probe Manager (Pulse Core supervision)
- **Dock satellite icon.** A discreet satellite (one shared vector geometry, `Icon.Satellite`) after a thin divider at
  the right of the Pulse Dock palette, with an engine dot — engine state, never target health: idle = neutral ring
  (normal), running = cyan dot, globally paused = amber bars, engine fault = red triangle (shape + colour + words).
  Tooltip: actual streams, consumers, suspended / faulted counts and pause state. Left click shows / hides the Probe
  Launcher (never expands the shell); right click / menu key: Pause / Resume all, Open Probe Manager, Show / hide.
- **Probe Launcher** (compact widget, `ProbeLauncherViewModel`): one instance, standard header (grip, More, Minimize,
  Pin, Close), its own floating window — Workspace docking is not offered for it in this phase. Hidden at every
  launch; bounds and pin remembered (`probeLauncher` settings section). Summary (active streams, streams, consumers,
  suspended, faulted, paused), a bounded live list — one row per actual shared stream (satellite, target, protocol,
  interface, cadence, consumer count, latest result or waiting / paused / unavailable), first 6 rows then "+N more —
  open Probe Manager" — Pause / Resume all and Probe Manager. Row context menu: suspend / resume that stream (label
  states the affected consumer count).
- **Probe Manager** (one reusable non-modal window, no owner): every actual stream (active, waiting, suspended, paused,
  route refused, faulted) with protocol, target (DNS: query @ resolver), interface and source, cadence and timeout,
  state, route verdict and binding level (route check vs socket bound), last result and last dispatch age (explicit
  staleness), dispatch / registered / skipped / route-refused counters, consumers; per consumer: name, id, purpose,
  requested cadence, delivery policy, route requirement, state, samples attributed and last result. Search (target,
  interface, source, consumer) and filters (protocol, interface, state); stable first-seen order and selection;
  virtualized list. Actions: Pause / Resume all, suspend / resume a stream, pause / resume a consumer (it stays
  subscribed). Confirmations only where the scope is shared: global pause while streams run, and suspending a stream
  with several consumers (both name what is affected); resumes never ask and never clear another pause level.
- **The constellation.** Each stream's satellite glows softly (cyan halo, ~160 ms) when Pulse Core really dispatches
  for it: driven by a new engine dispatch counter (`PulseStream.Dispatches`, `PulseCore.Dispatched`, snapshot
  `Dispatches` / `LastDispatchAt`) incremented immediately before the transport is invoked — never for refused,
  skipped, paused, suspended or cancelled-before-dispatch slots, never by a timer of its own. One glow per shared
  dispatch (five consumers: one glow), coalesced to at most one per refresh, no replay when a view opens. With Windows
  animations off or software rendering: a static "recently active" cue. Results stay separate (green dot reply, red
  cross timeout / failure, amber triangle route unavailable / fault, grey bars suspended / paused, ring nothing yet);
  a dispatch is never shown as a success.
- **Bounded UI work.** One shared refresh pump (8 Hz) runs only while the Probe Launcher is shown or the Probe Manager is
  open; it reads immutable in-memory snapshots (no network work, no extra probe). Hiding / closing stops it; halo
  animations stop on unload; the Probe Manager closes at Quit.
- **Engine additions (read-only / existing semantics):** `PulseCore.PauseConsumer` / `ResumeConsumer` by id (same as
  the lease's pause); per-consumer `Samples`, `Excluded`, `LastOutcome`, `LastRoundTrip`; stream `LastRoundTrip`,
  `InterfacePinned`; core `TotalDispatches`.
- **Event log (6.4-a1 design decision).** The routine Classic context-start caveat ("routing … not guaranteed") is now
  Information. A real route problem is a Warning raised on its transition (Mismatch / Unavailable, from the stream's
  `RouteChanged` event), deduplicated until it recovers ("route check matches … again", Information) or the context
  changes. The probe card warning is unchanged.
- **Deferred (design decision):** Classic explicit-adapter selection as InterfaceConstrained with a refused card state, and power
  event forwarding → 6.4.2. Probe Launcher docking into Workspace zones → later.

### Fixed — Phase 6.4-a1: Pulse Core review corrections (design review)
- **No binding claim.** Classic targets no longer report `InterfaceBindingGuaranteed = true` (`NetworkStateMapper`);
  IP instances neither. The Classic probe card now shows the route check: another route → "Windows routes these
  probes through another adapter: results may not reflect the selected adapter"; check failed → "could not be
  verified"; match → no warning. Classic stays Automatic (labelled, never refused).
- **"Verified" → "route check matches".** `RouteVerdict.Verified` is renamed `Matched`; the IP widget says "route check
  matches this interface (not a packet capture)". A failing verifier or route lookup is now **Unavailable** (was
  NotChecked), so a constrained consumer never accepts it; a send with no recorded verdict counts as Unavailable.
- **Sharing key.** DNS streams pinned to an interface (`IP_UNICAST_IF`) and unpinned ones are separate streams; the
  interface index sent to the transport comes from the key, never from which consumers have joined.
- **Cadence default.** `PulseSubscription.CadencePolicy` defaults to `FirstPerInterval` (`AllSamples` = explicit
  opt-in), applied only while the stream is faster than the consumer; equal cadences are never decimated. Visible
  effect: an IP instance sharing Classic's 200 ms Internet stream keeps one sample per second (in 6.4 it counted all
  of them); Classic is unchanged.
- Tests: an Automatic send on a failed route is never a constrained sample; a throwing verifier is Unavailable;
  pinned / unpinned DNS separation; default policy and equal-cadence safety.

### Added / Changed — Phase 6.4: Pulse Core Engine
- **Pulse Core (`EvaPulse.Core.Pulse`).** One application-scoped engine now owns every recurring ICMP and DNS
  measurement: Classic monitoring (Gateway, Internet, DNS) and IP Configuration instances (Play / Stop ping). It is
  independent of WPF and fully testable on a fake clock (`PulseCoreOptions.ManualScheduling`).
- **Leases.** A consumer subscribes with a `PulseSubscription` (consumer id, name, purpose, probe definition, cadence,
  statistics window, cadence policy, route requirement) and receives a `PulseLease` + `PulseConsumerView`. Subscribing
  twice with the same consumer id is idempotent (same lease, definition updated). Invalid requests are refused
  (`ArgumentException`): interval 100 ms – 1 h, timeout 50 ms – 60 s, DNS needs a query name.
- **Shared streams.** The stream key is: transport, protocol, interface (adapter id), source address, target, timeout
  and DNS query name. Equivalent requests from several consumers are sent **once** per slot. The stream runs at the
  fastest consumer's cadence; slower consumers choose a policy: `AllSamples` (they see every shared sample) or
  `FirstPerInterval` (one sample per own interval, the others excluded — nothing fabricated, nothing interpolated).
  Cadence is recomputed when a consumer joins, leaves or changes interval, re-anchored so no burst is produced.
- **History and statistics.** One bounded raw history per stream (≤ 15 min); each consumer keeps its own statistics
  (session totals, rolling window, context, counters) from the moment it joined. Stopping one consumer never stops,
  resets or disturbs another.
- **Scheduling.** One loop over all streams; drift-free slots (`ProbeSchedule`); hard deadline per attempt and
  suspend reclassification (`AttemptTiming`), both ported unchanged from the Phase 1–5 runner. Bounded concurrency:
  256 requests in flight overall, 96 per interface, plus the per-stream ordering cap and the abandoned-call cap. When a
  limit is reached the slot is **skipped and counted**, never queued; after a gap (sleep, stall) the next slot is
  the next future one — no catch-up burst, a `ScheduleGap` event instead.
- **Lifecycle.** The last lease to leave a stream releases it (in-flight requests cancelled — never counted as loss).
  Quit (`DisposeAsync`) stops every stream and the scheduler. A fresh start with no consumer sends nothing.
- **Pause model (runtime only, no UI yet).** Global pause (`PauseAll` / `ResumeAll`), stream suspension
  (`SuspendStream` / `ResumeStream`, remembered for the key even if the stream is released and re-created) and consumer
  pause (`PulseLease.Pause` / `Resume`). Precedence: global > stream > consumer; a global resume never resumes a
  suspended stream or a paused consumer. Paused time is not a loss: nothing is sent, nothing is counted.
- **Read-only snapshot.** `PulseCore.GetSnapshot()` → health, global pause, in-flight totals, and per stream: key,
  effective cadence, state, route verdict, counters, consumers (id, name, purpose, interval, policy, route requirement,
  state). Reading a snapshot never sends anything. Groundwork for the 6.4.1 manager (not built in this phase).
- **Per-interface routing (fixes the 6.2.2-a5 limitation).** `WindowsRouteVerifier` asks Windows
  (`GetBestRoute2`, from the instance's source address) which interface would carry each request. IP instances are
  `InterfaceConstrained`: if the route leaves through another interface (**route mismatch**) or no route exists, Pulse
  Core sends nothing for them and the instance shows an Error with the reason — never a loss, never a result labelled
  as this interface's. **No fallback to another adapter.** Matched routes were labelled "verified" (reworded in 6.4-a1: "route check matches"). DNS sockets are now
  pinned to the interface (`IP_UNICAST_IF` / `IPV6_UNICAST_IF`) when a constrained consumer uses the stream.
- **Classic monitoring** keeps its behaviour and its contract (snapshots, chart samples, events, counters, context
  renewal on resume) — `ProbeRunner` is now a Pulse consumer (`classic:gateway`, `classic:internet`, `classic:dns`,
  route requirement Automatic, as before: labelled, not refused).
- **IP Configuration**: Play / Stop is a lease (`ip:<instance id>`). Hide, minimise, dock, detach, recall and shell
  expand / collapse never touch it. Link down / no address releases the lease (Waiting, no artificial loss). A Pulse
  pause shows Waiting with "Pulse Core is paused".
- **Kept separate (one-shot safety checks, not recurring monitoring):** address-conflict check (ICMP + ARP before
  Apply), DHCP guards, public IP lookup (on demand HTTP), AP passive WLAN readings (semantics unchanged), IP snapshot
  reads.

### Changed / Fixed — Phase 6.3.2-a1: Independent widgets, smooth shell, separator welding
- **Independent external widgets (supersedes the 6.3.2 two-memory model).** The shell is one window whose work area
  expands / collapses; it no longer switches between two sets of desktop windows. Each widget has **one** presentation —
  docked in its zone, its own window, or hidden — and **one** desktop placement. Expanding, collapsing, moving, hiding
  or restoring the shell never closes, re-creates, hides, shows, activates, moves or re-orders an external window (same
  window object, position, size, minimised state, pin, monitor, view model, draft, monitoring). Docked widgets keep their
  zone and order while the work area is collapsed; expanding shows the same arrangement; topology never reset.
- **Recall and redock.** While collapsed, showing a Workspace-assigned widget opens it as a window (first time just
  below Pulse Dock, then at its remembered bounds) and keeps its zone; that window stays where it is on later
  expand / collapse (no duplicate docked view, no placeholder) until an explicit Dock / redock. A hidden
  Workspace-assigned widget shown while expanded returns to its zone; a genuinely detached widget always shows as its
  window until docked. Detach / Dock stay explicit; nothing is inferred from the shell mode.
- **Hide ≠ Close ≠ Minimize.** Hidden widgets keep running (draft, monitoring); a hidden window keeps its window (hidden,
  not destroyed). Close keeps its safeguards and remembers the placement for an explicit reopening only.
- **Pulse Dock toggles in both modes.** AP tile and each IP flyout row: visible → hidden; hidden / minimised / out of
  sight → shown (never expands the shell). **IP tile = family-wide show / hide**: any IP instance visibly presented →
  hide all; none → show all (minimised restored); none open → the flyout. Active count includes hidden instances; a
  separate visible-state cue ("2 shown" / "hidden", hollow ring) and accessible name / tooltip. The family convention
  (`MainViewModel.ToggleFamily`) is reusable for later multi-instance widgets.
- **Smooth expand / collapse — root causes removed:** (1) the window host's close / re-create churn on every switch;
  (2) toggling `ShowInTaskbar` on the visible shell (WPF hides and re-shows the window — blank frame, focus handed to
  another window): now fixed on, the compact Dock's taskbar button removed / restored through ITaskbarList; (3) the work
  area hidden by a binding before the window shrank / shown before it grew; (4) three geometry steps per switch. Now one
  native `SetWindowPlacement` per switch (true maximize with normal bounds kept, or the compact rectangle anchored at the
  header), plus a restrained work-area fade (≈200 ms in / 140 ms out, eased) only when Windows client-area animations
  are on and rendering is hardware-accelerated; otherwise immediate. Rapid toggles cancel a pending fade; no intermediate
  geometry is saved; external widgets are never animated or moved with the shell.
- **Separator alignment, welding and splitting.** Dragging a segment in line with the collinear segment across a
  perpendicular separator snaps (~8 DIPs, released beyond ~14) with a junction ring and the partner segment shown; a
  plain release only aligns (the segments stay independent). **Shift + release** welds them, or the junction marker's
  menu (Edit layout, click / Enter / Space): the two segments become one continuous separator and the perpendicular one
  is split there — the same four zones, ids and widgets; one undoable transaction; the inverse is the same action on the
  new junction. Plain crossings (both separators continuous) can split either one. Refusals (not aligned, vanished,
  over capacity, result not valid) explain why and change nothing. The 6.3.1 parallel merge is unchanged.
- **Persistence / migration.** "workspace" section: optional `recalled`, `hidden`, `minimized` flags per module (written
  only when set). "desktop" section version 3: no `compact` memory. A 6.3.2 file is merged once (backup copy
  `*.before-6.3.2-a1-*` first): the memory of the mode last shown wins (compact last: a widget shown in its compact
  window stays a shown window at those bounds — recalled for a docked widget; one not shown opens nothing), the other
  memory only fills missing bounds; zones, topology and order unchanged. Topology format unchanged (welds use the
  existing anchors).

### Changed — Phase 6.3.2: Dual Mode Experience (superseded in part by 6.3.2-a1 above)
- **One shell, two independent modes.** Pulse Dock (compact launcher) and Pulse Workspace (expanded dashboard) now each
  have their own presentation memory for every widget, over **one** live instance (same view model, monitoring owner,
  draft). Switching modes closes the outgoing mode's windows first (each saves into its own memory), then opens only the
  incoming mode's remembered windows: no closing, recreation, draft reset, probe restart, duplicate host or network
  write. Closed widgets are never reopened by a switch.
- **Compact mode toggles, never implicit expansion** (supersedes the a4 "recall a docked widget expands the shell"):
  AP tile click = show / hide / show its compact window (minimised → restored); IP tile = the last explicitly used open
  instance (none open → the flyout); flyout rows toggle their own instance; "Add new IP…" stays the only creation path.
  Hidden = still open and running, listed as "Hidden"; Minimized and Close stay distinct (Close keeps its safeguards and
  removes the row). Only the Workspace tile, tray / menu "Show Pulse Workspace" or an explicit Dock / redock expands.
- **First compact appearance** just below Pulse Dock (8 DIP gap, natural size), cascaded by 28 DIPs when another compact
  window is already there, above the Dock when below does not fit, inside the Dock monitor's work area. Later: the
  widget's remembered compact bounds (any monitor still present; pulled into a work area otherwise). Widgets do not
  follow the Dock afterwards.
- **Workspace → Dock** keeps the compact shell next to where the Workspace header was (same monitor, clamped in its work
  area once the bar's size is known) and saves that as the Dock position — no jump to an old position on another
  monitor. Dock → Workspace opens on the Dock's monitor with the existing maximize / normal-bounds behaviour.
- **Persistence:** "desktop" section version 2 with a `compact` memory per widget identity (`accessPoint`,
  `ip:<ADAPTER-ID>`): shown, minimised, bounds. The Workspace memory (zones, order, detached windows, topology) is
  unchanged. Upgrade from 6.3.1: derived once — a detached widget stays shown at the same bounds, a docked one is
  hidden; written with the first compact change (starting writes nothing). "Restore previous session" off → compact
  windows start hidden; "Restore saved layout" off → compact positions forgotten. Save / Restore / Reset carry it.
- Header actions follow the current presentation (`IsWindowed`): Minimize and Pin for any window; in compact mode the
  More menu offers "Dock into Pulse Workspace" (explicit); Detach exists in the Workspace only.

### Fixed / Changed — Phase 6.3.1: Smart Workspace
- **Widgets no longer change zone during a separator resize (root cause fixed).** Zone ids were re-matched by overlap
  after every geometry change: when a zone shrank to almost nothing, its neighbour (now covering most of the former
  area) took its id — and its widgets followed the id; the shrunken zone got a new id and an empty, freshly created
  host (disappear / reappear). Each pointer move also rebuilt the zones and reordered their hosts. Now: zone identity is
  structural (the separators / edges under its four sides), a resize is geometry only, zone hosts are never reordered
  or rebuilt, and a drag moves a **ghost** line only — the layout changes once, at the release (Esc / lost capture:
  nothing changes, nothing saved).
- **Constrained resize:** the legal range of a separator is computed once at the start of the drag (all zones on both
  sides, T / cross junctions and attached ends included); the ghost clamps to it and turns amber when blocked. Keyboard
  resize uses the same solver.
- **Content-aware limits:** widgets declare minimum / preferred widths (IP 300 / 420, AP 240 / 300 DIPs) and the view
  measures their content height at those widths when the content changes (expand / collapse, notices) — not from the
  stretched size. Zone minimum = widest widget + chrome; stacked heights + spacing + chrome; empty zone 48 DIPs. An
  already tighter layout stays legal and can only be relieved.
- **Auto Fit:** double-click a separator (or Enter, or its menu) to fit it to the preferred size of the content beside
  it; both sides occupied → nearest candidate, tie → left / top. Nothing happens when no legal improvement exists. One
  undoable edit.
- **Magnetic merge:** drag a separator onto a parallel one (~12 DIPs, released beyond ~20): green ghost on the target,
  the zone(s) between highlighted (amber) and the destination (cyan); release merges in one undoable edit, widgets of
  the removed zone move to the merged zone. Refused with the reason (red ghost; nothing changes) when a separator lies
  or ends between them, when they are not parallel / facing, or when the result is not valid.
- **Capacity:** 16 separators / 32 zones (structural minimum 2 % instead of the blanket 10 %); saved input bounded.
- **Scrolling:** no scroll bar inside zones (wheel / keyboard / focus still scroll); when the window is smaller than
  what the content needs, the whole workspace scrolls with dark thin bars and an explicit note. The zones area no longer
  reserves a phantom 800 × 500 extent. Dividers 2 DIPs visible in an 8 DIP hit area; zones inset 4 DIPs.

### Added — Phase 6.3: Dynamic Workspace, drag & detach / redock, unified main menu
- **Dynamic Workspace.** The fixed Left / Right / Bottom zones become a small editable rectangular layout
  (`DockTopology`): axis-aligned separators drawn by the user, T and cross junctions, asymmetric layouts. Initial
  capacity 4 separators / 5 zones; zones keep at least 10 % of the width and height. Zones have stable ids; the former
  zones keep `left`, `right`, `bottom`.
- **Edit layout** (the existing entry point) shows the tools only while editing: Draw separator (pencil), Remove
  separator (eraser, or Delete on a focused separator), Undo (Ctrl+Z, 20 steps per session), Reset (asks first),
  Done (or Esc). Drawing: press, drag, release; direction from the drag; ends snap to the workspace edge or a separator
  (~16 px); cyan preview when valid, red with the reason when not; Esc cancels; nothing changes before a valid release.
  Each zone also offers Split horizontally / vertically (keyboard alternative). Separators resize by drag or arrow keys
  (Shift = larger steps), also outside Edit layout; attached ends follow.
- Removing a separator merges its zones when the result is rectangular, otherwise says why. Merges, splits, undo and
  reset never close, duplicate or reopen a module: modules keep their zone when it exists, otherwise go to the zone
  covering most of it, in their previous order.
- **Persistence.** Workspace section format 2 (topology + zone ids). Version 1 layouts migrate to the same three zones
  with their shares; corrupt topologies fall back to the default zones with a warning, modules kept. Only committed
  edits are saved; layout edits never restart monitoring, write network settings or open closed modules.
- **Drag & detach / redock.** Drag a docked AP / IP by its grip and release outside the Pulse shell: it opens in its
  own window near the release point (saved size, clamped to that monitor's work area, pin kept). Drag a floating
  widget by its grip over the visible Workspace: the zone under the pointer is highlighted and releasing there docks
  the same instance. Esc cancels; a release on the shell's toolbar or header does nothing; dragging the rest of a
  floating header is a normal move. More > Dock / Detach stays available.
- **Unified main menu (⋯).** One ⋯ button in the shared header of Pulse Dock and Pulse Workspace replaces the
  Settings tile and the monitoring row: Monitoring (status, Start, Stop, Classic view), Configuration (Main settings,
  start-up options, Save / Restore configuration, Reset to defaults), Quit EVA Pulse. Shortcuts and tray commands
  unchanged; the monitoring status stays visible in the Workspace footer.

### Changed — Phase 6.3
- Module menus: "Move to Left / Right / Bottom zone" becomes **Move to zone ▸** listing the current zones.
- Reset layout (Workspace) resets the zones only; it no longer resets the Access Point options nor reopens it
  (main menu > Reset to defaults… does the full reset).
- Once a module is docked, every zone stays shown (an empty zone is an intentional empty area); the former collapse of
  empty zones is superseded.

### Changed — Phase 6.2.2-a5: widget title bar, IP monitoring control, responsive docked IP width
- **Common title bar (AP and IP only).** Left: drag handle, typed icon (Wi-Fi for AP; RJ45 / Wi-Fi / tunnel / virtual /
  generic for IP), readable identity (SSID; "IP — <interface>"). Right: the four universal actions **More (⋯),
  Minimize, Pin, Close**. The former Settings gear became More (same menu anchor, accessible name "More actions").
- **Nothing removed, only moved into More:** Dock / Detach (label follows the state), AP history (the header History
  button is gone), IP Show / Hide details (the former chevron), adapter views, IP profiles, Move to zone, and the
  existing AP settings (signal bar / gauge, Wi-Fi refresh, sound, rename). IP editor rows, per-field buttons, Apply and
  the bottom toolbar are unchanged; AP monitoring controls are not redesigned.
- **IP monitoring control** now sits to the right of the instance's adapter selector: status mark + word + Play / Stop.
  Green filled dot = Running, grey ring = Stopped, amber ring = Waiting (started, no usable IPv4 / link yet or no first
  answer), red square = Error (cannot send: invalid target, ICMP failure / no ICMP service). The state is the
  instance's own monitoring, not link health (unanswered requests stay "Running"; the small result dot and the tooltip
  keep the target's figures). Play / Stop only affects that instance. The selector keeps its icon and shows the full
  name in a tooltip.
- **Interface binding (verified, limitation made explicit).** Requests are source-bound to the interface's IPv4 but
  Windows (weak host model) may route them through another interface; only the interface that carries the default
  route is presented as interface-specific. Others say "the route is not verified, results may reflect another
  interface" in the status tooltip and accessible description. A real per-interface guarantee (route check / binding)
  is an engine change and is proposed separately, not done here.
- An ICMP exception is now a monitoring **Error** instead of being counted as a lost packet.
- **Responsive docked IP width.** Docked IP widgets stretch to the usable width of their own zone (splitters, resize,
  maximize; stacked widgets align); the former 420 px cap and left alignment applied to the docked template are gone.
  Height stays content-driven; no side-by-side placement. The adapter selector takes the extra width; editor field
  columns grow up to 400 px and stay grouped with their row buttons; minimum width 300 px (selector ≥ 140 px).
  Floating IP windows keep the previous 420 px content cap and their own persisted bounds. AP layout unchanged.

### Changed — Phase 6.2.2-a4: one Pulse shell (Pulse Dock / Pulse Workspace), active-only IP list
- **One window, two modes.** The separate Pulse Dock window (`LauncherWindow`) is removed. The main window is now the
  one **Pulse shell**: the Pulse Dock bar (header + tiles, `Views/PulseDockBar`) on top, and in expanded mode the Pulse
  Workspace below it (monitoring status with Start / Stop and Classic view, notices, module zones or Classic view,
  footer). The Workspace tile expands / collapses; there is no second toolbar and no second module palette (the AP and
  IP tiles can be dragged into a zone, as the former palette).
- **Compact mode** = the a2/a3 Pulse Dock (content-sized, no resize, no taskbar button). **Expanded mode** = resizable,
  taskbar button, maximized by default **within the work area of the monitor that holds the Dock** (taskbar visible);
  header Minimize, Maximize / Restore (also double-click on the header) and Hide. No white Windows title bar.
  Collapse returns to the last compact position (clamped if that screen is gone); the expanded normal bounds and the
  maximized state are saved separately (`desktop.expandedBounds`, `desktop.expandedMaximized`).
- Collapse hides docked modules without closing, detaching or recreating them; detached widgets are not moved; drafts,
  pins and monitoring are untouched. Opening a module in compact mode floats it; docking a module or showing a docked
  module expands the shell.
- **X / Alt+F4 hides the shell** (in either mode; it comes back compact). Quit is in Settings ("Quit EVA Pulse") and in
  the tray menu, with the existing network-change safeguard. Global actions (Start / Stop, Classic view, Main settings)
  are in the expanded monitoring row and in the Settings menu.
- **Tray**: double-click shows a hidden shell compact, or brings a visible shell forward in its current mode; Show Pulse
  Dock = compact, Show Pulse Workspace = expanded — always the same window.
- **IP list: open instances only.** A closed IP instance leaves the list at once (minimized and docked ones stay; a
  refused close keeps its row). Remembered placements are reused through Add new IP…; count, mark and last-used follow
  the open instances.

### Changed — Phase 6.2.2-a3: Pulse Dock IP flyout, interface icons, tray always shows Pulse Dock
- **One tile per module type.** The individual IP tiles, the Add IP tile and the "More (n)" tile (a2) are replaced by
  one **IP Config** tile with a count badge of open instances and a chevron. The Dock no longer widens with interfaces.
  - Click: brings back the last explicitly used open IP instance (restored if minimised); with none open, opens the list
    — never a new instance by itself.
  - Chevron, right-click > Interfaces…, F4 or Alt+Down: a list under the tile (kept on screen by WPF, scrolls when long;
    Escape / click outside closes it): open instances first (interface icon, name, Window / Docked / Minimized), then
    remembered closed interfaces (Closed, italic), then **Add new IP…** (the existing add flow: next free interface, no
    duplicate). Right-click an entry > Close keeps the draft / running-change safeguards.
  - Aggregate mark and accessible name describe instance state only ("IP Configuration, 2 open: 1 window, 1 docked").
- **Interface icons** from Windows metadata: RJ45 (Ethernet), Wi-Fi, shield (VPN / tunnel: Windows interface type
  Tunnel or PPP only, never a name), stacked squares (virtual adapter, by the existing virtual-adapter rule), generic
  network fallback. Used in the IP list, the IP adapter selector and each IP widget header. New `AdapterKind.Tunnel`.
- **Tray double-click always shows Pulse Dock** at its last valid position (supersedes the Package 1 / 6.2.2 instrument
  and Workspace routing). It opens no Workspace, restores no widget and changes no pin. Tray menu unchanged
  (Show Pulse Dock, Show Pulse Workspace, Start / Stop, Copy IP address, Quit).

### Fixed / Changed — Phase 6.2.2-a2: Pulse Dock visual polish
- **Black band fixed.** Root cause: Pulse Dock combined `WindowChrome` (caption and frame removed from view) with
  `SizeToContent`; WPF still sized the window for the standard frame and caption, so the hidden non-client height was
  painted black under (and beside) the content and was an invisible hit area. Pulse Dock is now a plain borderless
  window (`WindowStyle=None`, no `WindowChrome`) sized by its content; drag by the header. Windows 11 rounds the corners
  and draws the thin border itself (DWM); Windows 10 keeps square corners and the XAML border. No transparent window.
- **New look** in the approved palette: header with the heartbeat mark and the PULSE DOCK wordmark, drag hint, Pin and
  Hide on the right (Minimize and Close would both only hide Pulse Dock, so there is one Hide button); a thin divider;
  one row of identical 42-DIP tiles with 21-DIP icons and short labels: Access Point, IP instances (interface name),
  Add IP, Workspace, Settings. Hover / pressed / keyboard focus / disabled states.
- **Status marks** instead of words under each tile: green dot = window, cyan square = docked, amber ring = minimized,
  grey ring = closed; Workspace: cyan square = shown, grey ring = hidden. Shape and colour, plus the state in the
  tooltip and the accessible name ("Access Point, Closed").
- **Many IP instances**: Access Point plus up to 3 open IP instances as tiles; further instances and remembered closed
  interfaces go to one "More (n)" tile with a menu — the Dock no longer grows off-screen.
- Settings now lives only in the tile row (no duplicate). Behaviour, start-up policy, lifecycle and configuration are
  unchanged.

### Changed — Phase 6.2.2 addenda (a1): Pulse Dock, lazy modules, start-up policy, configuration snapshot
- **Names.** The compact launcher is **Pulse Dock**; the dashboard is **Pulse Workspace** (UI, tray, tooltips,
  accessible names).
- **Fresh start = Pulse Dock only**: no Workspace, no instrument, no extra probe, no settings file written. The first
  IP instance is opened on demand and still goes to the connected physical adapter (default route first). This
  replaces the former automatic first-start instance.
- **Start-up options** (Pulse Dock > Settings): *Start with Pulse Workspace* (off), *Restore previous session* (off —
  reopens what was open, with placement, minimised and pinned state), *Restore saved layout* (on — zone sizes, zones,
  windows and pins kept for later openings; closed instruments stay closed). Settings written before 6.2.2 keep their
  previous behaviour (Workspace at start, session restored) until changed.
- **Lazy modules.** Instruments are described by a small registry (`ModuleDescriptor`) and created only when opened;
  Close disposes an IP instance (tasks, ping, notifications) and reopening creates a clean instance with its persisted
  configuration. Fixed: the floating-window host kept closed modules subscribed (retained in memory). The
  manufacturer database is read only once the Access Point module is opened.
- **Save configuration… / Restore configuration… / Reset to defaults…** (Pulse Dock > Settings): versioned JSON
  (`EvaPulse.Configuration`, format 1) with monitoring settings, layout, module preferences, instance identities and
  placements, desktop options. Restore: validation with clear errors, preview, confirmation, session reopened only on
  a separate explicit "yes", edited drafts and running network changes protected, backup copy of the current settings,
  one atomic write, then applied. Never applies Windows IP / DNS, never runs a privileged operation, never starts
  monitoring. Access point names, IP profiles and DHCP history are not in the file and are never overwritten.

### Added — Phase 6.2.2: Module Manager & Launcher (common module host, Workspace vs desktop-only use)
- **Common module host.** Access Point and IP Configuration now share one lifecycle (`HostedModule`): Docked ⇄ Window ⇄
  Minimized never recreate the view model, the probes or the draft; only Close releases a module. One floating window
  host (`ModuleWindowHost`) serves every instrument, independent of the Workspace window.
- **Standard header** on both modules, in this order: Settings (the module's own options), Dock / Detach, Minimize,
  Pin, Close — vector icons, English tooltips, accessible names. Minimize and Pin are for detached windows only
  (disabled with an explanation while docked: the dashboard is never minimised for one instrument).
- **Access Point can be detached** (it was docked-only): window, pin and position saved; closed and reopened with its
  last placement. Its ✕ became the standard Close (same behaviour: shared Wi-Fi monitoring continues).
- **Close is safe.** An IP instance refuses Close while a network change runs and asks before discarding an edited
  draft; Alt+F4 on a floating window goes through the same Close. A closed IP instance's placement (window, pin, ping
  target, zone) is remembered per interface and reused only when that interface is opened again explicitly.
- **Launcher**: compact toolbar listing every instrument with its state written out (Docked / Window / Minimized /
  Closed), Add IP instance, Workspace show / hide, pin, hide. Click opens, restores or shows a module — never closes
  it; Close is in the item's context menu. Movable, position / pin / visibility saved; shown at start without focus.
- **Workspace vs desktop-only.** The main Workspace can be hidden (X, Launcher toggle) without closing anything:
  floating instruments stay, docked modules keep their place. Docking from desktop-only use shows the Workspace again.
  Opening an instrument while the Workspace is hidden opens it in its own window.
- **Tray**: menu entries Show Workspace and Show Launcher; double-click follows the Package 2 rules (one detached
  instrument → it alone; several, none open, or a hidden Workspace → Launcher; docked modules with the Workspace in use →
  Workspace). Closed instruments are never reopened by the tray. Quit asks first while a network change is running.
- Settings saved in a new "desktop" section (Launcher, Workspace visibility) and new workspace fields (Access Point
  window, closed IP placements). Older files load unchanged (everything docked, Launcher shown).

### Fixed — Phase 6.2.1 package 1: floating IP window activation and tray recall
- Detach: the floating window now comes to the foreground, ready for input, instead of staying behind the dashboard.
  Activation is deferred to ApplicationIdle (the clicked Detach button belongs to the docked view being removed, and
  WPF handed focus back to the dashboard after an immediate activation). Topmost / Pin is never changed.
- Tray double-click: with exactly one detached module, that window is shown, restored if minimised, kept at its last
  valid position (centred on the primary work area if that position is no longer on any screen) and activated; the
  dashboard is left as it is. With no detached module, the dashboard opens as before. With several detached modules,
  the existing behaviour is kept (dashboard), and no module window is changed. The "Open EVA Pulse" menu item is unchanged.
- Background events (reads, polls, notifications, layout restore, Pin, expand) never request the foreground.

### Changed — Phase 6.2 UI refinement follow-up: automatic IPv4 draft and per-row actions
- The draft is filled from the configuration Windows reports as active (static **or** DHCP) as soon as the first read
  arrives; a static interface no longer waits for DHCP data. While nothing usable is active (link down, waiting,
  self-assigned), an empty draft offers this adapter's last DHCP lease, labelled "history, not active now"; otherwise
  the draft stays empty with the reason. A clean draft keeps following the current configuration.
- Edited, cleared (Clear all), profile-loaded and explicitly "Load DHCP" drafts are never overwritten by reads,
  renewals, detach / dock or view recreation. Switching adapter with such a draft asks first; drafts never move to
  another interface.
- Rows: Load current value, Clear this row, Copy (right-click Copy: restore from the last DHCP lease). Disabled when the
  source has no value. Global: Load current, Load DHCP, Clear all, Renew, Save / Load profile, Apply.
- "Required" is shown only after the user edits the draft and leaves an empty IPv4 / mask row; never while waiting for
  the first read, after Clear all or after clearing a row.

### Changed — Phase 6.2 UI refinement (IP Configuration module; no new module, not Phase 7)
- IPv4 draft rows are a reusable four-octet control (`Ipv4Box`): fixed dots, monospaced digits, one Tab stop per row,
  arrows / "." / Backspace move between octets, auto-advance after three digits, whole-address paste and copy.
  Nothing is clamped or corrected; a pasted `/24` in the mask row becomes `255.255.255.0` (the only conversion).
- Validation timing: a field's error appears when the field is left or once its four parts are typed, never on an
  empty draft or after Reset; red octets plus a "!" marker and an error line (not colour only). The Core validator
  stays authoritative; Apply is disabled while the draft is incomplete or invalid. Editing never writes.
- Per-row Copy and "Restore from last DHCP data" (draft only; disabled when this adapter has no DHCP data).
- Bundled vector icons (WPF Path geometries in Theme.xaml) replace Segoe MDL2 glyphs: no dependency on installed fonts.
- Floating window is the module itself: custom chrome (WindowChrome), the module header is the drag region, edges
  resizable, height fitted to the content on expand / collapse and capped to the monitor's work area (scrolls),
  maximise refused, Alt+F4 = the module's Close.

### Fixed — Phase 6.2 UI refinement
- "Notification → display" latency could show an absolute clock value (e.g. 264285 ms). It is now measured once per
  Windows notification burst with the monotonic clock (from the first notification to the display of the first read
  started after it); without a notification it reads "Not measured yet"; polls never overwrite it.
- After a static Apply the old DHCP lease line looked current. The current line now says "Current static address …";
  the last DHCP lease is shown separately, in grey italics, as history.

### Added — Phase 6.2 revision 2: Module 02 — IP Configuration (field technician workspace)
- Multiple IP Configuration instances (one per interface GUID), docked or floating (Dock / Pin / Close, positions saved,
  restored only on a visible screen). An instance's adapter never changes the global AP / dashboard selection.
- Live state from Windows notifications (NotifyIpInterfaceChange + NetworkChange) with coalescing (150 ms) and fallback
  polling (300 ms after changes / while waiting, 1 s stable); no overlapping reads; stale results dropped after a rebind;
  notification → display latency shown. Truthful coarse states (link down, waiting for IPv4, self-assigned, DHCP,
  static); previous address marked historical on disconnect; reconnections counted.
- Five-field draft (IPv4, mask, gateway, DNS 1, DNS 2): auto-filled from the last DHCP data of the same adapter while
  clean, never overwritten when edited; Reset / Load DHCP; DHCP cache per adapter GUID (persisted, stale flag).
- Apply: review (diff, warnings, confirmations), pre-write check (local duplicates; on-link ICMP bound to the interface's
  address + ARP; off-link / disconnected = "unable to verify" with confirmation; positive conflict blocks).
- Elevated helper `EvaPulse.NetConfig.exe` (UAC per operation, hash-checked request, netsh allowlist, revalidation by
  fingerprint, snapshot, read-back, automatic rollback, Restore previous configuration). Renew / Release & Renew
  (IpRenewAddress / IpReleaseAddress; unelevated first, helper on "access denied"); Flush DNS (machine-wide, confirmed,
  shared result). One write per interface at a time.
- Independent Play / Stop ping per instance (default 1.1.1.1, configurable, source-bound, binding note, dot colours).
- Local profiles (save / load into draft / rename / bind / delete; never applied automatically).
- Details: mode, DHCP server, lease obtained / expiry / remaining, MAC, link speed, IPv6 (never changed), extra IPs / DNS,
  driver, driver-configured VLAN ID (labelled; never inferred), reconnections, update latency, GUID.

### Added — Phase 6.1 final refinements (launcher, first-run manufacturer database, Edit layout)
- `Launch-EVA-Pulse.bat` at the solution root: starts the existing Release build
  (`src\EvaPulse.App\bin\Release\net10.0-windows\EvaPulse.exe`) with paths relative to the batch file;
  clear instruction to run `Build-EVA-Pulse.bat` when no build exists. No build, tests or elevation.
  Development convenience only (not the Phase 7 portable package).
- First-run MAC vendor database: Core `MacVendorStore` (`IMacVendorStore`) checks the IEEE listings in
  `MacVendors` next to `EvaPulse.exe` (fallback `%LOCALAPPDATA%\Clearcomputing\EVA Pulse\MacVendors`),
  validates header / registry column / minimum rows, and on request downloads the four official files with
  native async HTTPS (`HttpVendorFileDownloader`, Platform.Windows; no PowerShell, no admin rights, GET only,
  size-limited). Temporary `*.download` files, all-or-nothing replacement, `SOURCE.txt` with SHA-256;
  existing valid data is never replaced by a failed or invalid download. Non-blocking banner
  (`VendorDataViewModel`): Download / Not now, Retry after a failure, reachable again from the AP module
  menu. Nothing is downloaded automatically and nothing is downloaded again once installed.
- Workspace **Edit layout** mode: Left / Right / Bottom zones and both splitters stay visible and resizable
  even with a single module, each zone showing its usable size; normal mode collapses empty zones again.
  Session state only; zone shares are saved as before.
- Band badges (2.4 GHz slate, 5 GHz cyan, 6 GHz purple — identification only) in the AP module and AP History.
- Details > *Signal changed*: time the reported % and the RSSI last changed, with the source of each.

### Changed — Phase 6.1 final refinements
- Gauge / bar movement: clock-driven `SignalTween` (Presentation, tested) replaces the WPF DoubleAnimation.
  Identical samples never restart it, it always ends exactly on the latest sample, and it continues from the
  shown position on rapid updates. The % drawn in the gauge is now the sample itself (previously the animated
  value, which could lag behind the % text and the bar). Shown again after a style switch: drawn directly on
  the latest sample. No RSSI-to-quality conversion: the needle follows the quality reported by Windows.
- AP History: fixed, resizable and reorderable columns with a horizontal scroll bar (no more squeezed
  "Ruckus 01 conver…"), full text in tooltips, Name column frozen, Band / channel column with the band badge.
- `AccessPointDirectory.UseVendors` also re-resolves records still "Unknown" (e.g. seen with an incomplete
  database); manual aliases are never changed.

### Changed — Phase 6.1 refinement (module toolbar, compact AP module, AP history)
- Module palette in the application bar: Access Point tile (click or drag into a zone), greyed while the
  module is shown; ✕ on the module hides it (monitoring continues) and frees the tile. Hidden / visible state
  persisted (`workspace.modules[].visible`).
- Empty zones collapse in normal use and reappear as drop targets while a module is dragged; a zone alone in
  its row / column takes the space; modules keep their natural height, aligned top, zones scroll if needed.
- Header reorganized so the title trims before controls overflow on small screens.
- Access Point module compact: SSID first, prominent editable alias, % and dBm side by side, band / channel
  and AP-change count on one line, details on demand (manufacturer, BSSID with Copy, automatic name, RSSI
  provenance, last change, Wi-Fi read time). Manufacturer shown next to the name only for an alias.
- Bar and gauge with fixed red / amber / green segments (< 40 / 40–69 / ≥ 70 %); gauge at most 200 px, %
  and dBm inside without overlap; bar 12 px.
- Wi-Fi read every 1, 2 (default), 5 or 10 s (`refreshSeconds`), set from the module menu; never restarts
  probes. Thin strip at the top of the module fills toward the next read: cyan waiting, amber reading,
  red failed read (values kept from the last successful read), grey stale.
- AP-change notice shows time and change number. AP History window: connected BSSIDs of the session
  (`AccessPointSessionHistory`, bounded to 200, cleared on adapter change), visits, strongest and arithmetic
  mean RSSI with measured / estimated / missing counts, rename.

### Fixed — Phase 6.1 refinement
- `tools/Update-MacVendors.ps1` without arguments failed under Windows PowerShell 5.1 (`$PSScriptRoot`
  empty in the `param()` default). The default destination is now resolved after the `param` block;
  `-Destination` still overrides it.
- A failing Wi-Fi read (exception) was silently dropped; it is now reported as an error state.

### Added — Phase 6.1 (modular workspace, Module 01 — Access Point)
- Core `AccessPoints`: `MacAddress` (parsing, locally administered / multicast bits), `MacVendorDatabase`
  (IEEE MA-L / MA-M / MA-S / IAB listings, longest prefix, offline), `VendorNames` (short brand names),
  `AccessPointDirectory` (stable automatic names "Ruckus AP 01", aliases keyed by BSSID, bounded, JSON),
  `RoamingTracker` (initial association, roaming, disconnection, reconnection to the same / another AP).
- `SettingsService.ReadSection` / `SaveSection`: extra top-level sections ("workspace", "accessPoints") saved
  with unchanged monitoring settings — layout and names never restart probes; protected-file rules unchanged.
- Presentation `Workspace`: `WorkspaceLayout` (zone shares, module zone, signal style, sound; clamped; JSON),
  `WorkspaceViewModel` (move, resize, reset), `AccessPointModuleViewModel` (identity, signal levels,
  AP-change notification for 5 s, counter, rename).
- App: workspace view with three zones, splitters (mouse and arrow keys), drag and drop and "Move to" menu,
  "Reset layout"; Access Point module with signal bar or speedometer gauge (animated), compact mode;
  "Classic view" toggle keeps the Phase 6 dashboard available; manufacturer listings loaded in the background
  from `MacVendors\`; optional sound (off by default).
- `tools/Update-MacVendors.ps1`: downloads the IEEE listings with SHA-256 record (`SOURCE.txt`).
- Tests: MAC parsing, vendor lookup and names, directory naming / persistence / bounds, roaming tracker,
  settings sections, layout, workspace and module view models, persistence through the main view model.

### Fixed — Phase 6.1 first Windows test run (530/531)
- "Reset layout" kept the notification sound on: resetting the module style re-saved the layout with the
  old sound value before the sound itself was reset. Module options are now reset first and the default
  layout applied last. `WorkspaceLayout.ToString` now shows the sound setting (the test message showed two
  identical-looking layouts).

### Added — Phase 6 (graphical interface)
- `EvaPulse.Presentation` (no WPF): `MainViewModel` (10 Hz tick, background refresh of adapters, IP,
  Wi-Fi, opt-in public IP), `SettingsViewModel`, MVVM base, pure mappers for probe cards, diagnosis banner,
  details with provenance, event log, tray state and Quick View.
- Chart model: `ChartSeries` (bounded, incremental by context and sequence), `ChartDecimator`
  (min/max per pixel, breaks on loss / local error / context / gap, markers), `ChartScale`.
- Core: `MonitoringEngine.GetSamplesAfter`, `MonitoringEngine.Now`, `SampleBatch`,
  `IAdapterNetworkStateSource` (implemented by `WindowsNetworkStateSource`).
- `EvaPulse.App` (WPF, EvaPulse.exe): main window sections A–H, dark theme, vector heartbeat logo,
  `LatencyChart` (DrawingVisual), Settings dialog with validation and protected-file confirmation,
  notification-area icon (state colours, Quick View tooltip, Open / Start-Stop / Copy IP / Quit),
  hide-on-close, single instance, PerMonitorV2 DPI, keyboard shortcuts.
- `tests/EvaPulse.Presentation.Tests`; `Build-EVA-Pulse.bat` runs it and writes a third TRX report.
- docs: Phase 6 architecture, GUI and tray manual checklist.

### Changed — Phase 6 (approved branding, branding approval 26/11)
- Product subtitle "Network Monitoring Tools" replaces "Event Network Monitor" (window, build banner, README).
- Project icon assets (generated artwork): application / window icon `EvaPulse.ico`, tray icons Active / Degraded / Error /
  Stopped (drawn icons kept only as a fallback), native WPF splash screen without artificial delay.
- Footer version read from the assembly instead of a hard-coded string.

### Fixed — Phase 6 first Windows build
- WFO0003 (WinForms analyzer asks for `SetHighDpiMode` instead of manifest DPI settings): suppressed in
  `EvaPulse.App` only — WPF needs the Per-Monitor V2 manifest; WinForms is used only for `NotifyIcon`.
- `MainViewModel`: "last refresh" times started at `TimeSpan.MinValue`, so `now - last` overflowed on the first
  tick (10 view-model tests failed with OverflowException; the app would have failed on every tick). Now
  nullable ("never refreshed"). The UI error box can no longer stack when the same error repeats.

### Added — Phase 5 (settings and persistence)
- `SettingsJson`: versioned, human-readable JSON (schema 1), field-by-field validation with defaults and
  warnings, migration pipeline (v0 → v1), unknown fields preserved, comments/trailing commas tolerated.
- `SettingsService`: atomic save (temp + flush + replace, `.bak`), corrupt files set aside (never destroyed),
  newer-version and unreadable files protected, clear messages, never throws on save.
- `SettingsLocator`: portable next to EvaPulse.exe when writable, documented AppData fallback, read-only handling.
- `AdapterSelection`: stable adapter identity (GUID), explicit message when the saved adapter is missing.
- `SettingsChanges`: change impact (display, diagnostics, restart, adapter) and controlled application;
  `MonitoringEngine.RestartAsync` and `CurrentSettings`.
- `MonitoringSettings.SelectedAdapterName` (display hint).
- Smoke test: shows the settings file and status, uses saved settings, `--write-settings`, `--all`.
- Tests: JSON format, persistence (real files and simulated failures), locator, adapter selection,
  change impact, controlled restart, adapter filter.

### Fixed — Phase 4 follow-ups
- Distinct TRX files: `EvaPulse.Core.Tests.trx` and `EvaPulse.Platform.Windows.Tests.trx` (no overwrite).
- Adapter list: non-IP pseudo-interfaces (NDIS filters) hidden by default; `GetAllAdapters` / `--all` for the full list.
- Smoke test: final statistics labelled "current context only" with context count; grouped log lines show
  their last occurrence ("×2, last 11:27:19").

### Added — Phase 4 (Windows integration)
- `EvaPulse.Platform.Windows`: adapter discovery, IP configuration (IPv4/IPv6, gateway, DNS, DHCP),
  network change detection, native suspend/resume notifications, ICMP probe (`IcmpSendEcho2Ex`,
  `Icmp6SendEcho2`), DNS probe (bound UDP, TCP fallback, response validation), WLAN information,
  optional public IP (HTTPS, bound, cached, rate-limited).
- Core: `DnsMessage` codec, `NetworkStateMapper`, `WifiFacts`, adapter / IP / Wi-Fi models,
  `IPowerEventSource`, `SystemSuspending` / `SystemResumed` events, IPv6 source selection.
- `EvaPulse.SmokeTest` command-line utility.
- `EvaPulse.Platform.Windows.Tests` (loopback ICMP, fake DNS server, WLAN parsers, fake HTTP).
- `docs/WINDOWS_VALIDATION.md` manual checklist.

### Fixed — Phase 4 Windows build
- NETSDK1135: removed `SupportedOSPlatformVersion` 10.0.19041.0 from the three Windows projects
  (`net10.0-windows` targets platform version 7.0 by default). No API used depends on a specific
  Windows version; the Windows 10/11 requirement stays documented in BUILD_ENVIRONMENT.md.

### Changed — Phase 4
- Public IP lookup disabled by default.
- Probe targets and overrides must be IP addresses (no hidden DNS lookups).
- Schedule gaps logged neutrally ("Monitoring was paused … (scheduling gap)"); "System resume" only
  from the native Windows notification (design review). The corresponding Phase 3 test was updated.
- Diagnostic wording: a gateway silent to ping is not proof of a healthy gateway; SERVFAIL alone is
  not proof of an Internet outage (design review).

### Validated — Phase 3
- Windows: 206/206 tests passed (validation report, 26/11/2026).

### Added — Phase 3 (diagnostics and event log)
- `ProbeAssessor`: measured status per probe (responding, degraded, not responding, DNS resolution
  failing, local probe error, idle, disabled, stopped, waiting for data).
- `DiagnosticEngine`: unified truth table (15 ordered rules), facts vs hints, hints always worded as possibilities.
- `EventLogService`: timestamped, thread-safe, bounded log of transitions with coalescing and grouping.
- `ScheduleGap` engine event (system resume / long pauses).
- `AttemptTiming`: pure timing rules (late reply, hard deadline, suspend detection, reportable gap).
- Statistics: `LocalErrors`, `NetworkAttempts`, `NetworkFailurePercent`, `ConsecutiveLocalErrors`, `RecordSkippedSlot`.
- Probe snapshots: `StatisticsStale`, `StatisticsEndedAtUtc`, `AbandonedStillRunning`, `SendingSuspended`, `SuspendedAttempts`.
- `RingBuffer.ReplaceAt`; `ProbeSchedule.LastLateness`; `Severity`.
- 85 new deterministic tests (truth table, assessor, event log, timing) plus 3 engine tests.

### Fixed — Phase 3 Windows validation
- CS1573: missing `<param>` documentation on the private `Slot` record (`EventLogService`).
- Test `TwoFailuresInARow_AreNotYetAnOutage` used data above the 5 % degraded threshold (2 / 32 = 6.25 %);
  data corrected to 2 / 62. The original data is kept as a new test asserting `Degraded`. No production code changed.

### Changed — Phase 3 (design review of Phase 2)
- Abandoned probe calls are capped: a probe ignoring cancellation can no longer accumulate tasks.
- Failures of attempts that spanned a system suspend are recorded as cancelled, not as loss.
- Local errors are separated from network failures for the "degraded" rule.

### Validated — Phases 1 and 2
- Windows, SDK 10.0.404: Release build OK, 120/120 tests passed (validation report, 26/11/2026).

### Added — Phase 2 (MonitoringEngine)
- `IProbe`, `ProbeRequest`, `ProbeResponse`, `INetworkStateSource`, `NetworkState`.
- `ProbeSchedule`: anchor-based, drift-free monotonic schedule; late slots skipped and counted.
- `ProbeTargetResolver`: targets from adapter state and settings (overrides, missing gateway/DNS, disconnected).
- `MonitoringEngine` / `ProbeRunner`: three independent asynchronous probe loops, bounded in-flight
  requests, timeout + hard deadline, late replies counted as timeouts, graceful cancellation,
  single-session Start/Stop lifecycle, disconnection/reconnection handling, per-context statistics,
  engine events, snapshots.
- `TimeProviderMonotonicClock`.
- Tests: schedule, target resolution, responses, and engine behaviour with simulated probes.

### Changed — Phase 2
- `Build-EVA-Pulse.bat`: cyan EVA Pulse branding, green success / red failure banners.

### Fixed — Phase 1 build feedback
- Test project did not compile: missing `using EvaPulse.Core.Statistics;` in
  `StatisticsCalculationTests.cs` (CS0103 `RecordStatus`).

### Added — Phase 1 build feedback
- `Build-EVA-Pulse.bat`: one-click restore, build and test (shipped with every release).

### Added — Phase 1
- Solution structure, .NET 10 SDK pin, central package management.
- Core models: `ProbeKind`, `ProbeOutcome`, `ProbeResult`, `MonitoringContext`,
  `Reading<T>`, `SampleOrigin`, `MonitoringSettings`, `IMonotonicClock`.
- Bounded `RingBuffer<T>`.
- `StatisticsEngine`: send-order application of out-of-order results, cumulative session
  statistics, rolling-window statistics, jitter, failure and no-response rates, bounded
  in-flight requests, context isolation, cancellation without loss.
- xUnit test suite for Phase 1.
- Windows build environment validation script and documentation.
