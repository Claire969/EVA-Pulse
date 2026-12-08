# EVA Pulse — Build environment

## Requirements

| Component | Requirement |
|---|---|
| OS | Windows 11 x64 (recommended) or Windows 10 22H2 x64 |
| SDK | .NET 10 SDK (10.0.100 or later feature band, see `global.json`) |
| Runtime | Microsoft.WindowsDesktop.App 10.x (installed with the SDK) |
| Network | Access to `api.nuget.org` for package restore |
| IDE (optional) | Visual Studio 2026, JetBrains Rider or VS Code + C# Dev Kit |
| Admin rights | Not needed to build or run EVA Pulse |

Windows 10 note: Windows 10 22H2 left mainstream support in October 2025.
Check Microsoft's ".NET 10 supported OS" page before promising Windows 10
support to a client. EVA Pulse will document what it has actually been
validated on.

## 1. Install the .NET 10 SDK

```powershell
winget install Microsoft.DotNet.SDK.10
```

Or download it from <https://dotnet.microsoft.com/download/dotnet/10.0>.
Open a new terminal afterwards so `PATH` is refreshed.

## 2. Validate the machine

From the repository root:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\Test-BuildEnvironment.ps1 -BuildSmokeTest -RunSolutionTests
```

The script only reads: OS version, installed SDKs and runtimes, Git, IDE,
the WLAN service state, location privacy settings, NuGet reachability, and one
ICMP echo to 1.1.1.1. It never changes system, network or privacy settings.
`-BuildSmokeTest` builds a throw-away WPF project under `%TEMP%` and deletes it.

Expected end of output: `READY - n warning(s).` (exit code 0).

| Result | Meaning |
|---|---|
| PASS | OK |
| INFO | Informational, nothing to do |
| WARN | Works, but something can limit a feature (for example Wi-Fi SSID hidden by location privacy) |
| FAIL | Must be fixed before building |

## 3. Build and test manually

```powershell
dotnet restore EvaPulse.sln
dotnet build EvaPulse.sln -c Release
dotnet test EvaPulse.sln -c Release
```

## Location access (Wi-Fi details)

On Windows 11 24H2 and later, desktop apps need location access to read the
SSID and BSSID through the WLAN API. To allow it:
Settings > Privacy & security > Location > "Location services" on, and
"Let desktop apps access your location" on.
EVA Pulse never changes this setting itself; it shows an explanation when
access is denied.
