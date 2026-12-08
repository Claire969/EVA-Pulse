# EVA Pulse — Roadmap

## V0.1 — Network Pulse (in progress)

| Phase | Scope | Status |
|---|---|---|
| 1 | Core models, RingBuffer, StatisticsEngine, tests | Validated on Windows |
| 2 | MonitoringEngine: scheduler, bounded concurrency, timeouts, cancellation, simulated probes | Validated on Windows |
| 3 | DiagnosticEngine (unified truth table, threshold, degraded rule) and EventLogService | Validated on Windows |
| 4 | Windows services: adapters, IP configuration, ICMP, DNS (UDP + TCP fallback), WLAN, public IP, power events, CLI smoke test | Conditionally accepted (Ethernet / dual-adapter deferred) |
| 5 | Settings persistence (JSON, portable mode) | Validated on Windows (357/357) |
| 6 | WPF interface, latency chart, settings window, logo, system tray Quick View (26/11), "Collecting data" state kept visible | Automated validation accepted (447/447); manual GUI checks pending |
| 6.1 | Modular workspace (Left / Right / Bottom zones) and Module 01 — Access Point | 531/531 automated; refinement reported built and tested by the owner (553 expected, TRX not supplied); final refinements (launcher, first-run vendor database, Edit layout, gauge, History readability) delivered for review — 612 tests expected |
| 6.2 | Module 02 — IP Configuration (revision 2: multi-instance, floating, live refresh, IPv4 editing through an elevated helper, profiles) | Delivered for owner validation — 766 tests expected, not run by the developer |
| 7 | Portable packaging (postponed until the modular UI is satisfactory), documentation, publishing, manual validation checklist, final report | — |

## Ideas noted for later (not scheduled)

- Separate latency / jitter quality indicator, configurable, without changing outage semantics (Phase 4 field review).

## Later versions (not implemented in V0.1)

- **V0.2 — Roaming Intelligence:** BSSID change detection, roaming history, interruption
  measurements, AP name dictionary, VLAN identification through configured subnet mappings.
- **V0.3 — Performance Analyzer:** Internet speed tests, local iPerf3, advanced wireless diagnostics.
- **V0.4 — Event Reporting:** SQLite session storage, CSV exports, event markers, PDF reports.
- **V0.5 — External analysis integration:** optional manual export of a diagnostic summary to an external analysis tool (API to be defined).
- **V1.0 — Production Release:** polishing, packaging, comprehensive testing, documentation.
