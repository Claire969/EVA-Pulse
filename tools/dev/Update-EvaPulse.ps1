<#
.SYNOPSIS
    Updates a local EVA Pulse to the newest green CI build from GitHub and restarts it with the same settings.

.DESCRIPTION
    Development helper (not part of a published build). Uses the GitHub CLI (gh), signed in with your own account:
    no token is stored anywhere. On a computer without it, step 0 installs gh (winget, current user) and opens the
    GitHub sign-in; when it is already there, step 0 is skipped. Steps:
      1. finds the newest successful build (optionally of one branch) of Claire969/EVA-Pulse;
      2. downloads its artifact ("Eva Pulse - Module Kit V…") into a temporary folder;
      3. shows installed version -> new version and asks to confirm;
      4. waits for EVA Pulse to be quit (or closes it if you agree);
      5. backs up the install folder, then copies the new Application files OVER it.
         Nothing else is deleted: EvaPulse.settings.json (portable settings), profiles, the vendor database and any
         other file in the folder stay as they are. Settings in %APPDATA% are never touched either;
      6. restarts EVA Pulse (same settings, so the same session / layout if "Restore previous session" is on).
    If copying fails, the backup is put back.

.EXAMPLE
    .\Update-EvaPulse.ps1
.EXAMPLE
    .\Update-EvaPulse.ps1 -Branch r5.3/theme-engine
.EXAMPLE
    .\Update-EvaPulse.ps1 -InstallDir "D:\Tools\EVA Pulse" -Yes
.EXAMPLE
    EVA Pulse's Dock "Ship Update" button runs:  -WaitPid <its process id> -RestartAlways
    (waits for EVA Pulse to quit by itself, then always reopens it, updated or not)
#>
[CmdletBinding()]
param(
    [string]$Branch,
    [string]$InstallDir,
    [switch]$Yes,
    [switch]$NoRestart,
    [int]$WaitPid,
    [switch]$RestartAlways
)

$ErrorActionPreference = 'Stop'
$Repo = 'Claire969/EVA-Pulse'

function Say([string]$Text, [string]$Color = 'Cyan') { Write-Host $Text -ForegroundColor $Color }
function Ask([string]$Question) {
    if ($Yes) { return $true }
    $answer = Read-Host "$Question [y/N]"
    return $answer -match '^(y|yes|o|oui)$'
}

$script:exe = $null
$script:updated = $false
if ($WaitPid) {
    $caller = Get-Process -Id $WaitPid -ErrorAction SilentlyContinue
    if ($caller -and $caller.Path) { $script:exe = $caller.Path } # reopened at the end whatever happens
}

try {
# ----- 0. Dependencies (skipped when present) -----------------------------------------------------------------------
function Update-PathFromRegistry {
    $machine = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $user = [Environment]::GetEnvironmentVariable('Path', 'User')
    $env:Path = (@($machine, $user) | Where-Object { $_ }) -join ';'
}

function Find-Gh {
    $cmd = Get-Command gh -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($candidate in @("$env:ProgramFiles\GitHub CLI\gh.exe", "$env:LOCALAPPDATA\Programs\GitHub CLI\gh.exe")) {
        if (Test-Path $candidate) { $env:Path = (Split-Path -Parent $candidate) + ';' + $env:Path; return $candidate }
    }
    return $null
}

if (-not (Find-Gh)) {
    Say 'GitHub CLI (gh) is not installed: installing it (one time)…' 'Yellow'
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
        throw 'winget is not available on this computer. Install "App Installer" from the Microsoft Store, or GitHub CLI from https://cli.github.com, then run this again.'
    }
    winget install --id GitHub.cli --exact --source winget --accept-package-agreements --accept-source-agreements
    Update-PathFromRegistry
    if (-not (Find-Gh)) { throw 'GitHub CLI was installed but cannot be found yet: close this window and run the update again.' }
    Say 'GitHub CLI installed.' 'Green'
}

gh auth status *> $null
if ($LASTEXITCODE -ne 0) {
    Say 'GitHub sign-in needed (one time): a browser window opens; sign in with the account that can see Claire969/EVA-Pulse.' 'Yellow'
    gh auth login --hostname github.com --git-protocol https --web
    gh auth status *> $null
    if ($LASTEXITCODE -ne 0) { throw 'GitHub sign-in did not complete: nothing changed.' }
}

# ----- 2. Install folder --------------------------------------------------------------------------------------------
if ($WaitPid) {
    # Started by EVA Pulse's Ship Update button: it quits by itself; wait for it (max 60 s).
    $parent = Get-Process -Id $WaitPid -ErrorAction SilentlyContinue
    if ($parent) {
        if (-not $InstallDir -and $parent.Path) { $InstallDir = Split-Path -Parent $parent.Path }
        Say 'Waiting for EVA Pulse to close…'
        $parent | Wait-Process -Timeout 60 -ErrorAction SilentlyContinue
    }
}

$running = Get-Process -Name EvaPulse -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $InstallDir) {
    if ($running -and $running.Path) { $InstallDir = Split-Path -Parent $running.Path } else { $InstallDir = $PSScriptRoot }
}
$InstallDir = (Resolve-Path $InstallDir).Path
$exe = Join-Path $InstallDir 'EvaPulse.exe'
$script:exe = $exe
if (-not (Test-Path $exe)) { throw "EvaPulse.exe not found in '$InstallDir'. Use -InstallDir <folder of EvaPulse.exe>." }
$installed = (Get-Item $exe).VersionInfo.ProductVersion
if ($installed) { $installed = ($installed -split '\+')[0] } else { $installed = 'unknown' }

# ----- 3. Newest green build ----------------------------------------------------------------------------------------
$listArgs = @('run', 'list', '-R', $Repo, '--workflow', 'build.yml', '--status', 'success', '--limit', '30',
              '--json', 'databaseId,headBranch,headSha,createdAt')
if ($Branch) { $listArgs += @('--branch', $Branch) }
$runs = gh @listArgs | ConvertFrom-Json
$run = $runs | Sort-Object { [datetime]$_.createdAt } -Descending | Select-Object -First 1
if (-not $run) { throw "No successful build found$(if ($Branch) { " for branch '$Branch'" })." }

$artifacts = (gh api "repos/$Repo/actions/runs/$($run.databaseId)/artifacts" | ConvertFrom-Json).artifacts |
    Where-Object { -not $_.expired -and $_.name -like 'Eva Pulse - *' }
$artifact = $artifacts | Select-Object -First 1
if (-not $artifact) { throw "Build $($run.databaseId) has no downloadable delivery (expired?)." }

$newVersion = ($artifact.name -replace '^.* V', '')
Say ''
Say "Installed : $installed  ($InstallDir)"
Say "Available : $newVersion  — branch $($run.headBranch), commit $($run.headSha.Substring(0, 7)), built $($run.createdAt)"
if ($installed -eq $newVersion -and -not (Ask 'Same version. Reinstall anyway?')) { Say 'Nothing to do.' 'Green'; return }
if (-not (Ask "Update EVA Pulse to $newVersion?")) { Say 'Cancelled: nothing changed.' 'Yellow'; return }

# ----- Download (before closing anything) ---------------------------------------------------------------------------
$temp = Join-Path ([IO.Path]::GetTempPath()) ("EvaPulseUpdate-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
try {
    Say "Downloading '$($artifact.name)'…"
    gh run download $run.databaseId -R $Repo -n $artifact.name -D $temp
    if ($LASTEXITCODE -ne 0) { throw 'Download failed: nothing changed.' }
    $app = Join-Path $temp 'Application'
    if (-not (Test-Path (Join-Path $app 'EvaPulse.exe'))) { throw 'The download has no Application\EvaPulse.exe: nothing changed.' }
    $app = (Get-Item -LiteralPath $app).FullName

    # ----- 4. EVA Pulse must not be running -------------------------------------------------------------------------
    $running = Get-Process -Name EvaPulse -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and (Split-Path -Parent $_.Path) -eq $InstallDir }
    if ($running) {
        Say 'EVA Pulse is running: quit it (tray icon > Quit EVA Pulse). Waiting up to 60 s…' 'Yellow'
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and ($running | Where-Object { -not $_.HasExited })) { Start-Sleep -Milliseconds 500 }
        if ($running | Where-Object { -not $_.HasExited }) {
            if (-not (Ask 'Still running. Close it now? (settings are saved as they change)')) { throw 'Cancelled: nothing changed.' }
            $running | Where-Object { -not $_.HasExited } | Stop-Process -Force
            Start-Sleep -Seconds 1
        }
    }

    # ----- 5. Backup, then copy over (nothing deleted) -------------------------------------------------------------
    $backup = "$InstallDir.backup-" + (Get-Date -Format 'yyyyMMdd-HHmmss')
    Say "Backup: $backup"
    Copy-Item -Path $InstallDir -Destination $backup -Recurse
    try {
        Get-ChildItem -LiteralPath $app -Recurse -File | Where-Object { $_.Name -notlike '*.settings.json' } | ForEach-Object {
            $target = Join-Path $InstallDir ($_.FullName.Substring($app.Length).TrimStart('\'))
            New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
            Copy-Item -Path $_.FullName -Destination $target -Force
        }
    }
    catch {
        Say "Copy failed ($($_.Exception.Message)): restoring the backup…" 'Red'
        Copy-Item -Path (Join-Path $backup '*') -Destination $InstallDir -Recurse -Force
        throw 'Update failed; the previous version was put back.'
    }

    Say "EVA Pulse updated to $newVersion. Settings untouched." 'Green'
    $script:updated = $true

    # ----- 6. Restart -------------------------------------------------------------------------------------------------
    if (-not $NoRestart) { Start-Process -FilePath $exe -WorkingDirectory $InstallDir; Say 'Restarted.' 'Green' }
}
finally {
    Remove-Item -Path $temp -Recurse -Force -ErrorAction SilentlyContinue
}
}
catch {
    Say $_.Exception.Message 'Red'
    if (-not $WaitPid) { throw }
}
finally {
    # Ship Update button: EVA Pulse closed itself for this, so it always comes back (updated or not).
    if ($RestartAlways -and -not $script:updated -and $script:exe -and (Test-Path $script:exe) -and
        -not (Get-Process -Name EvaPulse -ErrorAction SilentlyContinue)) {
        Start-Process -FilePath $script:exe -WorkingDirectory (Split-Path -Parent $script:exe)
        Say 'EVA Pulse reopened (not updated).' 'Yellow'
    }

    if ($WaitPid) { Read-Host 'Press Enter to close this window' | Out-Null }
}
