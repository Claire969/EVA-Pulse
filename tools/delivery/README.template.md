# {{NAME}}

Build of commit `{{COMMIT}}` ({{BUILT_AT}} UTC). Everything in this folder comes from that one commit.

## Start EVA Pulse

1. EVA Pulse needs the **.NET 10 Desktop Runtime (x64)**. If it is not installed yet:
   `winget install Microsoft.DotNet.DesktopRuntime.10`, or download it from https://dotnet.microsoft.com/download/dotnet/10.0.
2. Open the `Application` folder and run **`EvaPulse.exe`**. Keep the folder together: `EvaPulse.NetConfig.exe` is the
   helper that applies IPv4 changes (it asks for administrator rights only when you apply one).

Settings are kept in `EvaPulse.settings.json` next to `EvaPulse.exe` (or in `%APPDATA%\Clearcomputing\EVA Pulse` when
that folder is read-only). To keep the settings of a previous EVA Pulse folder, copy its `EvaPulse.settings.json` into
`Application` before the first start. The IEEE manufacturer listings are not included: the app offers to download them.

## Contents

| Folder / file | What it is |
|---|---|
| `Application/` | The portable application (framework-dependent, .NET 10 Desktop Runtime required) |
| `Source/` | The complete corresponding source of this build (solution, projects, build script, documentation) |
| `TestResults/` | One TRX file per test suite and the plain build / test logs of this build |
| `BUILD-MANIFEST.json` | Name, version, exact commit, run, SDK, test totals and checksums of the main binaries |
| `CHANGELOG.md`, `LICENSE`, `THIRD-PARTY-NOTICES.md` | Changes, licence (GPL-3.0-or-later) and third-party notices |

## Build from source

Install the .NET SDK named in `Source/global.json`, then run `Source\Build-EVA-Pulse.bat` (restore, build, tests).
`dotnet publish Source/src/EvaPulse.App/EvaPulse.App.csproj -c Release -o out` produces the same `Application` layout.
