# EVA Pulse Module Kit (6.5-r4)

This guide explains how a **trusted, built-in** module is added to EVA Pulse. It describes the internal extension
contract of this version. It is not a frozen public SDK. Modules are ordinary C# code compiled into the application. Nothing is loaded from external DLLs, and the contracts below are conventions, **not a sandbox**: in-process code can bypass them.

The working example is **`ModuleKitSampleViewModel`** (`src/EvaPulse.Presentation/Modules`) with
**`ModuleKitSampleView`** (`src/EvaPulse.App/Views`). It is a small "interface note" module that reads interface names
only and sends nothing. Open it from Pulse Dock → main menu → **Modules → Module Kit sample**.

## What you write (and what you don't)

| You write | The shell provides |
|---|---|
| A view model deriving from `HostedModule` | Header, grip, More / Minimize / Pin / Close, Dock / Detach, Move to zone (`ModuleShellHeader`) |
| A `ModuleDescriptor` with a `Factory` | Identity, opening, restoring at launch, closing (`ModuleCoordinator`) |
| One view (`UserControl`) using `ModuleShellHeader` | Workspace zones, module windows, taskbar, drag and drop, zone minimums (`WorkspaceViewModel`, `ModuleWindowHost`) |
| One `DataTemplate` in `App/Themes/ModuleTemplates.xaml` | Placement persistence: zone, docked / window, hidden, minimised, pin, bounds (`HostedModuleLayout`) |
| One `registry.Register(...)` line in `MainViewModel.CreateRegistry` | The Pulse Dock **Modules** menu entry (from the registry) |

You do **not** edit `WorkspaceViewModel`, `ModuleWindowHost`, `FloatingModuleWindow`, `WorkspaceView`, Pulse Dock or
the settings format.

## Step by step

1. **Type id.** Choose a stable id: lower camel case letters and digits, 2–40 characters (`moduleKitSample`). Never
   reuse or rename it, because saved placements and settings refer to it.
2. **Descriptor.**
   ```csharp
   public static ModuleDescriptor Descriptor { get; } = new()
   {
       TypeId = "moduleKitSample",
       DisplayName = "Module Kit sample",
       Instancing = ModuleInstancing.Multiple,          // or Single: one instance, id = type id
       Capabilities = ModuleCapabilities.Dock | ModuleCapabilities.InterfaceSelection,
       DefaultWindow = ModuleWindowState.Window,        // first opening: its own window (or Docked)
       DefaultZone = DockZone.Right,
       Summary = "One line for menus and tooltips.",
       Factory = creation => new ModuleKitSampleViewModel(creation),
   };
   ```
   The factory **constructs only**. It must not send anything, subscribe a Pulse Core lease, start a timer that does
   work, or activate a window.
3. **Identity.** Report `Id = creation.InstanceId` and the type id as `TypeId`. The coordinator refuses a module whose
   identity does not match its descriptor.
4. **Shared services** (`ModuleServices`, intentionally small):
   - `Interfaces`: the shared, passive `InterfaceContext`. Take **your own** selection with `CreateSelection(id)`.
     Read the list with `ReadNow()` when the module opens, and with `Poll()` on each tick. Dispose the selection when
     the module closes. There is no global selection.
   - `Clock`, `Log`, `Confirm`.
   - Network measurements go through Pulse Core leases via `PulseProbeConsumer` (see the IP and Pulsator modules).
     Never use a transport directly.
5. **Your own settings** (optional): implement `IModuleState`. `SaveState()` returns a small `JsonObject` that holds
   your settings only, never the window state. Raise `StateChanged` whenever they change. The coordinator stores them
   per instance in the `moduleState` section, stamped with `stateVersion`, and passes them back as `creation.State`.
   Read them defensively, because missing or invalid values must fall back to defaults.
6. **Tick** (optional): implement `IModuleTick` to receive the UI tick (about 10 Hz). Keep it cheap and non-blocking,
   and run any OS read in the background.
7. **Close**: implement `IDisposable` and release selections and leases. Override `TryPrepareClose()` to ask before
   discarding running work. A closed **multiple** instance is forgotten (placement and settings). A closed **single**
   module keeps both for its next opening.
8. **View.** Use `ModuleShellHeader`. Give it an `Icon`, a `Heading` and your own `ModuleMenu` entries. The common
   window section (Dock / Detach, Move to zone) is appended automatically. Call `WidgetMetricsProbe.Attach(this)` so
   docked zones get content-aware minimum sizes, and declare `DeclaredMetrics` widths in the view model.
9. **Template.** Add one `DataTemplate` for your view model type in `Themes/ModuleTemplates.xaml`.
10. **Register** your descriptor in `MainViewModel.CreateRegistry()`.
11. **Tests.** Copy `ModuleKitTests`: open, independent identity, dock / detach, restore with settings, close and
    forget, and no traffic (`Pulse.GetSnapshot()` unchanged).

## Lifecycle guarantees

- **Restoring at launch** re-creates the open instances where they were (zone or window, pin, bounds), with their
  settings, without activating anything. Modules flagged `ClosedAtLaunch` keep their placement but stay closed.
- **Unknown or unavailable types:** placements of unregistered types, of types without a factory, or with a malformed
  instance id are kept unchanged in the file and never hosted.
- **Newer saved state** (`stateVersion` above the build's): read for the known keys. A backup copy of the settings
  file is written once before the first rewrite (`ModuleStateStore`).
- **Hidden, minimised and closed are distinct.** Hide keeps the module running, presented nowhere. Minimise keeps the
  window on the taskbar. Close releases the instance.

## Built-in modules

Access Point, IP Configuration, Probe Launcher and Pulsator are registered too. They keep their **typed** owners,
because they carry domain configuration of their own (Wi-Fi options, IP drafts and profiles, Pulsator probe
configuration, the single Launcher closed at launch). They still use the same hosting, header, window and placement
contracts, and they have no factory.

## Simple / Advanced (optional)

A module may offer two views of the **same** view model: override `SupportsPresentationModes => true` and bind the two
parts of its view to `IsSimple` / `IsAdvanced`. The shared header then shows the mode button; the mode is persisted with
the window state and new instances start Simple. Rules:

- Simple observes, Advanced configures. Never put a command only in a hidden view if the user may need it to stop
  something (a running monitor must be stoppable from Simple).
- A mode change must not apply configuration, start, stop, reset or send anything; keep drafts in the view model.
- Show only real data, and say when a value is not current. Animations must be driven by real events, stop when the
  view is hidden and respect Windows reduced motion.
- Use the shared resource keys of `Themes/Tokens.xaml` (`Deck.*`, `Status.*`, `Instrument.*`, `Simple.*`) rather than
  literal colours, so future themes apply.

Modules that do not override it have no toggle and record no mode (the sample module is an example).

Editing from Simple (r5.2.1, IP Configuration): edit the same draft as Advanced, and only through the existing apply path
(review and confirmation). Opening or closing a field, Enter, focus loss and a mode switch never apply anything; show
Apply / Discard only for a changed draft; Discard changes the draft, never the system.

Decorative motion (r5.2.1, Probe Launcher): one animation per view (never per item), stopped when hidden and with Windows
animations off, and clearly separate from data cues (a dispatch flash, a health state).

Themes (r5.3): use the theme's resource keys through `DynamicResource` (`Deck.*`, `Status.*`, `Series.*`, `Instrument.*`,
`Radius.*`, `Spacing.*`; see `ThemeResourceMap`), never literal colours — a test refuses hex colours in views. Code
that draws reads `Palette` and redraws on `Palette.Changed` while loaded. A module that needs the theme service gets it
from `ModuleServices.Themes`.

Theme editing (r5.4): edit themes only through `ThemeFile.Build` and `ThemeService` (`Save`, `BeginPreview` /
`EndPreview`); never write an official theme, never apply globally without an explicit user action, and scope preview
resources to the preview element.

Frames (r5.4.1): a module view's outer border uses `Module.FrameThickness` / `Module.FrameRadius` (1 / 8 docked; 0 in a
detached window, whose edge is the window's). Declare the window policy with `Sizing`: content-fit height (default;
vertical resize refused by the window) or `StretchHeight: true`; `MaxContentWidth` caps the width.

Detached sizing (r5.4.2): a module with `Sizing.StretchHeight` is laid out at least as tall as its window — put its
natural-size parts first and let one part fill (a `DockPanel` with the filling element last, or a star row), with a
finite `MinHeight` on that part; do not give it a fixed height. The window's minimum width is the module's
`DeclaredMetrics.MinWidth` (+ frame): rows that would be wider than that should wrap (`WrapPanel`) rather than clip. A
selector over a list that the model rebuilds binds `SelectedItem` to the listed instance, not `SelectedValue`.

## Extension points and limits (this version)

- Pulse Dock tiles for AP, IP, Probe Launcher and Pulsator remain dedicated. New modules appear in the **Modules** menu.
- There is no plug-in loading, discovery, isolation or permission model. A public plug-in model would need its own
  security design.
- The settings format is JSON (`EvaPulse.settings.json`). Keep module settings small.

## Storage boundary (implemented in m4)

m4 implements the boundary below for the Pulsator: `IRecordingStore` / `RecordingWriter` (Core), `SqliteRecordingSink`
(`EvaPulse.Storage`). A module records with one time base per session (wall clock read once, then monotonic offsets — m4.1) and keeps a
stable identity for anything it updates (an upserted span keeps its first key). It enqueues `RecordingItem`s for its own session (`RecordingBegin` /
`RecordingEnd` through `Begin` / `End`); it never opens the database, never waits for it and never writes another
module's data. One file holds every module's sessions (topology decided in m4); per-module tables arrive with the next
recording module. The r4 rules still apply:

- **One storage service per application** owns the connection and transaction lifecycle, migrations (versioned,
  forward-only, with a backup before upgrade) and one **bounded background writer** (queue with a limit, batching,
  back-pressure and visible failure). No write ever runs on the UI thread or in the Pulse Core dispatch path.
- **Module-scoped repositories:** each module gets a narrow repository contract for its own schema and semantics,
  declared with its descriptor. A module never reads or writes another module's tables.
- **Failure isolation:** a storage failure (disk full, locked or corrupt file) disables recording for the affected
  module with a visible message. Monitoring continues, and nothing blocks.
- **Explicit opt-in:** no probe history is written by default. Recording is an explicit, per-module action with
  retention limits. Shared sample de-duplication and attribution, and UTC range queries, follow the m4 specification.
- **Topology** (one file or several) is chosen when real consumers exist. JSON settings and layouts stay JSON, and
  nothing is migrated to SQLite.
- The provider and native dependency, their licences and the portable-runtime check are part of m4. r4 adds no
  dependency, no database and no generic CRUD layer.

## Recorded sessions (m5)

Reading and maintenance are separate contracts in `EvaPulse.Core.Recording`:
- `IRecordingArchive` (`SqliteRecordingArchive`) only reads: `ListAsync(RecordingQuery)` returns a bounded
  `RecordingPage`; `LoadAsync(id, maxMeasurements)` returns a `RecordedSessionData` snapshot (one deferred read
  transaction, `Truncated` when the bound is reached). It never creates the database file and never migrates; a
  schema newer than the build is refused.
- `IRecordingMaintenance` (implemented by `RecordingWriter`) queues rename / protect / delete / import **in order with
  the recording writes**, on the same writer thread. A session still recording refuses destructive changes; delete
  keeps measurements shared with another session; import is one transaction under a new id and a namespaced context
  (`SHA-256(new id, original context)`), so it never merges with live samples. Only an import may create the store.
- Portable format `.evapulse` v1 (`PortableSessionFile`): line 1 is a manifest (format, version, counts, data size,
  SHA-256 of the data line); line 2 the data. Limits: 128 MB, 2 000 000 measurements, 200 000 events, 50 000 outages
  and gaps, 4096 characters per text. Outcomes are names; an RTT only on a success, finite and ≤ 600 000 ms; UTC times
  only; no duplicated (consumer, context, sequence); no control characters. A session still recording is never
  exported.

## Long sessions (m5.1)

- `IRecordingArchive.OverviewAsync` (session, true first / last time proven by exact counts, counts, outage rows and
  gaps up to 50 000 each), `WindowAsync(RecordingWindowRequest)` (one window: raw up to `RawLimit`, otherwise
  `RecordedReducedPoint`s per bucket; events bounded by `MaxEvents` with their total; exact `RecordedProbeStats`) and
  `ReadAsync(range, IRecordedSessionVisitor, progress)` (streams measurements, events, outage rows, gaps — in that order —
  from one snapshot). With a range: measurements and events inside it, outage rows and gaps that meet it, whole.
- `RecordingWindowBuilder` (Core, pure) is the reduction and statistics; `PortableSessionFile.StreamingWriter`,
  `RecordingCsvWriter` and `RecordingCsvArchiveWriter` are visitors. Charts take reduced points as pre-derived
  `ChartPoint`s (`Weight` = attempts a mark stands for, `BreakBefore` = no line across).
- Schema 3 adds `ix_measurement_sent`. The archive never creates or migrates: a database not yet upgraded is read by a
  session scan (same results, slower), until the recorder opens it.

## Anchored overlays (r5.4.4)

`ConfigurationOverlayHost` (App) shows one contextual overlay at a time, anchored to a module view: an owned, opaque,
themed window (Theme Engine resources, thin accent edge, short deployment animation skipped under reduced motion),
placed right → left → below → over the module inside the monitor work area, with internal scroll. It takes no layout
space, follows the module (move, resize, DPI, dock / detach re-anchor), hides with it and closes without side effects
when it cannot re-attach. A module raises a request event with `Handled`; only its visible view answers. IP Navigator
is the only user so far (`ConfigurationOverlayViewModel`).

## Pulsator m2 data contract (for m3)

`PulsatorSlotViewModel`: `Health` (Inactive / Healthy / Degraded / Failed — always paired with `StateText`),
`CurrentText`, `CountsText`, `Jitter`, `MinAvgMax`, `RollingLoss`, `SessionLoss`, `TargetText` (with how the target was
obtained), `AlertLevel` / `AlertText` / `AcknowledgeCommand`. `PulsatorViewModel`: `InternetLatencyText` (the single
latency of the Simple view), `RediscoverCommand`, `AlertChanged`. The same instance serves Simple and Advanced: no
state is reset by switching. New probe transports go through Pulse Core leases; discovery-style traffic stays out of
streams and histories.

## Evidence events and incidents (m3.1)

A module that observes the network records `ChartEvent`s with their evidence (`Evidence`: what measured or read it,
and whether the time is the occurrence or the detection). Interface differences come from `InterfaceObserver.Diff`
over reads the module already makes — never a new timer or probe. `IncidentBuilder` groups them; interpretations stay
qualified. Presentation filters (e.g. Pulsator `IsPlotted`) never touch leases, statistics, alerts or dispatch.

## Observed outages (m3.2)

`OutageLog` turns a module's own interface reads into spans (`Observe` / `EndObservation`); `LatencyChart.Outages`
draws them. They are interface states, never measurements: never write samples, failures or losses for them.
`ModuleSizing.OpenAtPreferredSize` lets a stretch module open at its preferred size when no geometry is saved.

## Per-mode sizing and shared animation (m3)

A module may return a different `Sizing` per presentation mode (e.g. Pulsator: Simple content-fit with
`MinWindowWidth`, Advanced stretch); it raises `nameof(Sizing)` and calls `ResetMetrics()` when the mode changes, and
the detached window re-applies the policy (`FloatingModuleWindow.ReapplySizing`). `ModuleSizing.MinWindowWidth` lets a
compact module go below the chassis default (320). Animated indicators use the shared `BreathingClock` (one timer,
visible subscribers only, reduced motion static) — never a timer per element.

