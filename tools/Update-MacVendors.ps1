<#
.SYNOPSIS
    Downloads the IEEE MAC-prefix listings used by EVA Pulse to name access points.

.DESCRIPTION
    Source: IEEE Registration Authority public listings (https://standards-oui.ieee.org/).
    Files are written to src\EvaPulse.App\MacVendors (copied next to EvaPulse.exe at build time),
    with SOURCE.txt recording the date, URLs and SHA-256 hashes. Read-only for the network: nothing is
    sent except the HTTPS download requests. No administrator rights needed.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Update-MacVendors.ps1
    Default destination: src\EvaPulse.App\MacVendors (derived from the script location).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Update-MacVendors.ps1 -Destination D:\EvaPulse\MacVendors
#>
[CmdletBinding()]
param(
    # Optional. Default: src\EvaPulse.App\MacVendors, resolved from this script's location below
    # ($PSScriptRoot can be empty inside a param() default under Windows PowerShell 5.1).
    [string]$Destination
)

$scriptDir = $PSScriptRoot
if ([string]::IsNullOrEmpty($scriptDir)) { $scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path }
if ([string]::IsNullOrEmpty($scriptDir)) { $scriptDir = (Get-Location).Path }
if ([string]::IsNullOrEmpty($Destination)) {
    $Destination = Join-Path (Split-Path -Parent $scriptDir) 'src\EvaPulse.App\MacVendors'
}

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$sources = [ordered]@{
    'oui.csv'   = 'https://standards-oui.ieee.org/oui/oui.csv'
    'mam.csv'   = 'https://standards-oui.ieee.org/oui28/mam.csv'
    'oui36.csv' = 'https://standards-oui.ieee.org/oui36/oui36.csv'
    'iab.csv'   = 'https://standards-oui.ieee.org/iab/iab.csv'
}

$esc = [char]27
function Write-Ok($text)   { Write-Host "$esc[92m  [OK]   $text$esc[0m" }
function Write-Fail($text) { Write-Host "$esc[91m  [FAIL] $text$esc[0m" }

Write-Host "$esc[96m  EVA Pulse - manufacturer database update (IEEE Registration Authority)$esc[0m"
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$Destination = (Resolve-Path $Destination).Path

$lines = @(
    'EVA Pulse manufacturer database',
    'Source: IEEE Registration Authority public listings',
    ('Downloaded: ' + (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss') + ' UTC'),
    ''
)
$failed = 0

foreach ($name in $sources.Keys) {
    $url = $sources[$name]
    $temp = Join-Path $Destination ($name + '.download')
    try {
        # The IEEE site rejects some non-browser clients: send an explicit user agent.
        Invoke-WebRequest -Uri $url -OutFile $temp -UseBasicParsing -TimeoutSec 120 `
            -Headers @{ 'User-Agent' = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) EVA-Pulse-vendor-update' }
        $first = Get-Content -Path $temp -TotalCount 1
        if ($first -notmatch '^Registry,Assignment') {
            throw "unexpected content (first line: $first)"
        }
        Move-Item -Force -Path $temp -Destination (Join-Path $Destination $name)
        $file = Join-Path $Destination $name
        $hash = (Get-FileHash -Algorithm SHA256 -Path $file).Hash
        $count = (Get-Content -Path $file | Measure-Object -Line).Lines - 1
        $lines += "$name  $url  $count entries  SHA256 $hash"
        Write-Ok "$name ($count entries)"
    }
    catch {
        $failed++
        if (Test-Path $temp) { Remove-Item -Force $temp }
        Write-Fail "$name : $($_.Exception.Message)"
    }
}

$lines | Set-Content -Encoding UTF8 -Path (Join-Path $Destination 'SOURCE.txt')

if ($failed -gt 0) {
    Write-Fail "$failed file(s) could not be downloaded. Existing files were kept."
    exit 1
}
Write-Ok "Saved to $Destination. Rebuild (Build-EVA-Pulse.bat) to copy them next to EvaPulse.exe."
exit 0
