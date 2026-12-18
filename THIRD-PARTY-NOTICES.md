# Third-party notices and asset provenance

EVA Pulse is licensed under the GNU General Public License v3.0 or later (see `LICENSE`).

## Software dependencies
| Component | Used by | Licence |
|---|---|---|
| .NET 10 runtime and WPF | the application | MIT (Microsoft, not redistributed in this repository) |
| Microsoft.NET.Test.Sdk | tests only | MIT |
| xunit | tests only | Apache-2.0 |
| xunit.runner.visualstudio | tests only | Apache-2.0 |
| Microsoft.Data.Sqlite 11.0.1 (6.5-m4) | recording storage (`EvaPulse.Storage`) | MIT (Microsoft / .NET Foundation) |
| SQLitePCLRaw 3.x (bundle_e_sqlite3, core, provider, native package) — brought by Microsoft.Data.Sqlite | recording storage | Apache-2.0 (SourceGear / Eric Sink) |
| SQLite native library (`e_sqlite3`, SQLite ≥ 3.50.2) — shipped in `runtimes/<rid>/native` | recording storage | Public domain (sqlite.org) |

Since 6.5-m4 the application has one runtime NuGet dependency, for the explicit recording feature only (no database is
created until the user records). Apache-2.0, MIT and public-domain components are compatible with GPL-3.0.

## Data
- **IEEE Registration Authority listings** (MA-L, MA-M, MA-S, IAB) used to name access points by manufacturer are
  **not included**. The application downloads them from `https://standards-oui.ieee.org/` only when the user asks,
  and stores them locally. Check the IEEE terms of use before bundling them in any redistributed package.

## Artwork
- Application icons (`src/EvaPulse.App/Assets/Icons`) and splash (`src/EvaPulse.App/Assets/Splash`) are original
  artwork generated for this project with an AI image tool, distributed with the project under its licence,
  subject to any third-party rights.
- Interface icons are vector geometries defined in the XAML resources of this repository.

## Fonts
- Segoe UI, Cascadia Mono and Consolas are Windows system fonts referenced by name; no font file is distributed.
