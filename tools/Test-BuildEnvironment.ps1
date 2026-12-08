<#
.SYNOPSIS
    Validates a Windows machine for building and testing EVA Pulse.

.DESCRIPTION
    Read-only checks. This script never changes system, network,
    privacy or .NET configuration. The only things it writes are
    a temporary folder under %TEMP% when -BuildSmokeTest is used,
    and it deletes that folder afterwards.

    Compatible with Windows PowerShell 5.1 and PowerShell 7+.

.PARAMETER SkipNetwork
    Skip the NuGet reachability check and the ICMP check.

.PARAMETER BuildSmokeTest
    Create a throw-away WPF project in %TEMP%, build it, then delete it.
    Proves that the WPF (Microsoft.WindowsDesktop.App) targeting pack works.

.PARAMETER RepositoryRoot
    EVA Pulse repository root. When given, also restores, builds and tests
    the solution. Defaults to the parent folder of this script.

.PARAMETER RunSolutionTests
    Restore, build and run the automated tests of the solution.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\tools\Test-BuildEnvironment.ps1 -BuildSmokeTest -RunSolutionTests
#>
[CmdletBinding()]
param(
    [switch] $SkipNetwork,
    [switch] $BuildSmokeTest,
    [switch] $RunSolutionTests,
    [string] $RepositoryRoot = (Split-Path -Parent $PSScriptRoot)
)

$ErrorActionPreference = 'Stop'
$RequiredSdkMajor = 10
$results = New-Object System.Collections.Generic.List[object]

function Add-Result {
    param([string] $Check, [ValidateSet('PASS', 'WARN', 'FAIL', 'INFO')] [string] $Status, [string] $Detail)
    $results.Add([pscustomobject]@{ Check = $Check; Status = $Status; Detail = $Detail })
    $color = switch ($Status) { 'PASS' { 'Green' } 'WARN' { 'Yellow' } 'FAIL' { 'Red' } default { 'Cyan' } }
    Write-Host ('[{0}] {1} - {2}' -f $Status, $Check, $Detail) -ForegroundColor $color
}

Write-Host ''
Write-Host 'EVA PULSE - Build environment validation' -ForegroundColor Cyan
Write-Host 'Every network has a heartbeat.' -ForegroundColor DarkCyan
Write-Host ''

# --- Operating system --------------------------------------------------------
try {
    $os = Get-CimInstance -ClassName Win32_OperatingSystem
    $build = [int]$os.BuildNumber
    $is64 = [Environment]::Is64BitOperatingSystem
    $displayVersion = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction SilentlyContinue).DisplayVersion
    $detail = '{0} (build {1}, {2}) {3}' -f $os.Caption, $build, $displayVersion, $(if ($is64) { 'x64' } else { 'x86' })

    if (-not $is64) {
        Add-Result 'Operating system' 'FAIL' "$detail - EVA Pulse targets x64 only."
    }
    elseif ($build -ge 22000) {
        Add-Result 'Operating system' 'PASS' $detail
        if ($build -ge 26100) {
            Add-Result 'Wi-Fi location rule' 'INFO' 'Windows 11 24H2+: SSID/BSSID need location access for desktop apps.'
        }
    }
    elseif ($build -ge 19045) {
        Add-Result 'Operating system' 'WARN' "$detail - Windows 10 22H2 is out of mainstream support. Check the .NET 10 supported OS list."
    }
    else {
        Add-Result 'Operating system' 'FAIL' "$detail - Windows 10 22H2 (19045) or later required."
    }
}
catch {
    Add-Result 'Operating system' 'FAIL' $_.Exception.Message
}

# --- .NET SDK -------------------------------------------------------------------
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) {
    Add-Result '.NET SDK' 'FAIL' 'dotnet not found on PATH. Install: winget install Microsoft.DotNet.SDK.10'
}
else {
    $sdks = @(& dotnet --list-sdks 2>$null)
    $sdk10 = @($sdks | Where-Object { $_ -match "^$RequiredSdkMajor\.\d+\.\d+" })
    if ($sdk10.Count -gt 0) {
        Add-Result '.NET SDK' 'PASS' ("Found: " + (($sdk10 | ForEach-Object { ($_ -split ' ')[0] }) -join ', '))
    }
    else {
        Add-Result '.NET SDK' 'FAIL' ("No .NET $RequiredSdkMajor SDK. Installed: " + ($(if ($sdks.Count) { ($sdks | ForEach-Object { ($_ -split ' ')[0] }) -join ', ' } else { 'none' })))
    }

    $runtimes = @(& dotnet --list-runtimes 2>$null)
    $desktop = @($runtimes | Where-Object { $_ -match "^Microsoft\.WindowsDesktop\.App $RequiredSdkMajor\." })
    if ($desktop.Count -gt 0) {
        Add-Result 'Windows Desktop runtime' 'PASS' (($desktop | ForEach-Object { ($_ -split ' ')[1] }) -join ', ')
    }
    else {
        Add-Result 'Windows Desktop runtime' 'FAIL' "Microsoft.WindowsDesktop.App $RequiredSdkMajor.x missing (normally installed with the SDK)."
    }

    if (Test-Path (Join-Path $RepositoryRoot 'global.json')) {
        Push-Location $RepositoryRoot
        try {
            $resolved = (& dotnet --version 2>&1) | Select-Object -First 1
            if ($LASTEXITCODE -eq 0) {
                Add-Result 'global.json SDK resolution' 'PASS' "Repository resolves SDK $resolved"
            }
            else {
                Add-Result 'global.json SDK resolution' 'FAIL' "$resolved"
            }
        }
        finally { Pop-Location }
    }
}

# --- Optional tooling ------------------------------------------------------------
if (Get-Command git -ErrorAction SilentlyContinue) {
    Add-Result 'Git' 'PASS' ((& git --version) -join ' ')
}
else {
    Add-Result 'Git' 'WARN' 'Git not found (optional, recommended).'
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (Test-Path $vswhere) {
    $vs = & $vswhere -latest -prerelease -property displayName 2>$null
    if ($vs) { Add-Result 'IDE' 'INFO' "Visual Studio: $vs" } else { Add-Result 'IDE' 'INFO' 'No Visual Studio instance (optional: VS, Rider or VS Code).' }
}
else {
    Add-Result 'IDE' 'INFO' 'Visual Studio Installer not found (optional: VS, Rider or VS Code).'
}

# --- Runtime prerequisites for EVA Pulse (read-only) ---------------------------------
try {
    $wlan = Get-Service -Name WlanSvc -ErrorAction Stop
    $status = if ($wlan.Status -eq 'Running') { 'PASS' } else { 'WARN' }
    Add-Result 'WLAN AutoConfig service' $status "Status: $($wlan.Status) (needed for Wi-Fi information only)"
}
catch {
    Add-Result 'WLAN AutoConfig service' 'WARN' 'WlanSvc not present (no Wi-Fi stack; Ethernet-only machine?).'
}

$consentRoot = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location'
$machineLocation = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location' -ErrorAction SilentlyContinue).Value
$userLocation = (Get-ItemProperty $consentRoot -ErrorAction SilentlyContinue).Value
$desktopApps = (Get-ItemProperty (Join-Path $consentRoot 'NonPackaged') -ErrorAction SilentlyContinue).Value
$locDetail = 'Device: {0}; user: {1}; desktop apps: {2}' -f $(if ($machineLocation) { $machineLocation } else { 'unknown' }), $(if ($userLocation) { $userLocation } else { 'unknown' }), $(if ($desktopApps) { $desktopApps } else { 'unknown' })
if ($machineLocation -eq 'Deny' -or $userLocation -eq 'Deny' -or $desktopApps -eq 'Deny') {
    Add-Result 'Location access' 'WARN' "$locDetail - SSID/BSSID may be hidden. Settings > Privacy & security > Location."
}
else {
    Add-Result 'Location access' 'INFO' $locDetail
}

# --- Network reachability (read-only) ----------------------------------------------------
if (-not $SkipNetwork) {
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        $r = Invoke-WebRequest -Uri 'https://api.nuget.org/v3/index.json' -UseBasicParsing -Method Head -TimeoutSec 15
        Add-Result 'NuGet reachability' 'PASS' "api.nuget.org HTTP $($r.StatusCode)"
    }
    catch {
        Add-Result 'NuGet reachability' 'FAIL' "api.nuget.org unreachable: $($_.Exception.Message)"
    }

    try {
        $ping = New-Object System.Net.NetworkInformation.Ping
        $reply = $ping.Send('1.1.1.1', 1000)
        if ($reply.Status -eq 'Success') {
            Add-Result 'ICMP to 1.1.1.1' 'PASS' "$($reply.RoundtripTime) ms (no admin rights used)"
        }
        else {
            Add-Result 'ICMP to 1.1.1.1' 'WARN' "Status: $($reply.Status) (ICMP may be filtered on this network)"
        }
        $ping.Dispose()
    }
    catch {
        Add-Result 'ICMP to 1.1.1.1' 'WARN' $_.Exception.Message
    }
}

# --- WPF build smoke test ---------------------------------------------------------------------
if ($BuildSmokeTest -and $dotnet) {
    $tmp = Join-Path $env:TEMP ('evapulse-smoke-' + [guid]::NewGuid().ToString('N'))
    try {
        New-Item -ItemType Directory -Path $tmp | Out-Null
        Push-Location $tmp
        & dotnet new wpf -n Smoke -o . --force 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'dotnet new wpf failed.' }
        $out = & dotnet build -c Release 2>&1
        if ($LASTEXITCODE -eq 0) { Add-Result 'WPF build smoke test' 'PASS' 'Temporary WPF project built.' }
        else { Add-Result 'WPF build smoke test' 'FAIL' (($out | Select-Object -Last 5) -join ' | ') }
    }
    catch {
        Add-Result 'WPF build smoke test' 'FAIL' $_.Exception.Message
    }
    finally {
        Pop-Location -ErrorAction SilentlyContinue
        Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
    }
}

# --- Solution build and tests ------------------------------------------------------------------
if ($RunSolutionTests -and $dotnet) {
    $sln = Join-Path $RepositoryRoot 'EvaPulse.sln'
    if (-not (Test-Path $sln)) {
        Add-Result 'Solution tests' 'FAIL' "EvaPulse.sln not found in $RepositoryRoot"
    }
    else {
        $testOut = & dotnet test $sln -c Release --logger 'console;verbosity=normal' 2>&1
        $summary = $testOut | Where-Object { $_ -match '(Passed!|Failed!|Total tests|error)' } | Select-Object -Last 4
        if ($LASTEXITCODE -eq 0) { Add-Result 'Solution tests' 'PASS' ($summary -join ' | ') }
        else { Add-Result 'Solution tests' 'FAIL' ($summary -join ' | ') }
    }
}

# --- Summary --------------------------------------------------------------------------------------
Write-Host ''
$fail = @($results | Where-Object Status -eq 'FAIL').Count
$warn = @($results | Where-Object Status -eq 'WARN').Count
if ($fail -eq 0) {
    Write-Host ("READY - {0} warning(s)." -f $warn) -ForegroundColor Green
    exit 0
}
Write-Host ("NOT READY - {0} failure(s), {1} warning(s)." -f $fail, $warn) -ForegroundColor Red
exit 1
