<#
.SYNOPSIS
    Stages one EVA Pulse delivery folder: Application, Source, TestResults, root documents and a build manifest.

.DESCRIPTION
    Used by the Windows CI workflow after every test suite passed. The delivery name comes from release.json
    ("<product> - <edition> V<version>", e.g. "Eva Pulse - Module Kit V6.5-r2"). Source/ is a `git archive` of the
    exact commit that was built (no .git, no bin/obj, nothing ignored or uncommitted). The folder is checked before it
    is uploaded (layout, expected binaries, one TRX per test project, no nested archives, no settings, keys, vendor
    listings or token-like strings); any problem stops the delivery. Nothing is compressed here: the CI uploads the
    folder's contents as one artifact and GitHub produces the single downloadable ZIP.

.EXAMPLE
    pwsh tools/delivery/New-Delivery.ps1 -Repository . -Application publish -TestResults TestResults -Output dist
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Repository,
    [Parameter(Mandatory)] [string] $Application,
    [Parameter(Mandatory)] [string] $TestResults,
    [Parameter(Mandatory)] [string] $Output,
    [string] $Configuration = 'Release',
    [string] $Ref = '',
    [string] $PullRequest = '',
    [string] $RunUrl = '',
    [string] $RunNumber = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Stop-Delivery([string] $Message) {
    Write-Output "::error title=Delivery stopped::$Message"
    throw "Delivery stopped: $Message"
}

$repo = (Resolve-Path $Repository).Path

# ----- Name and exact revision ---------------------------------------------------------------------------------
$release = Get-Content (Join-Path $repo 'release.json') -Raw | ConvertFrom-Json
$name = "$($release.product) - $($release.edition) V$($release.version)"
if ([string]::IsNullOrWhiteSpace($release.version) -or $name -match '[\\/:*?"<>|]') {
    Stop-Delivery "release.json gives an invalid delivery name: '$name'"
}

$commit = (git -C $repo rev-parse HEAD).Trim()
$tree = (git -C $repo rev-parse 'HEAD^{tree}').Trim()
$changed = git -C $repo status --porcelain --untracked-files=no
if ($changed) {
    Stop-Delivery 'tracked files differ from the commit; Source/ would not correspond to the build'
}

if (Test-Path $Output) {
    Stop-Delivery "the staging folder '$Output' already exists"
}

New-Item -ItemType Directory -Path $Output | Out-Null
$out = (Resolve-Path $Output).Path

# ----- Application/ ---------------------------------------------------------------------------------------------
$app = Join-Path $out 'Application'
Copy-Item -Path (Resolve-Path $Application).Path -Destination $app -Recurse
foreach ($file in 'EvaPulse.exe', 'EvaPulse.dll', 'EvaPulse.NetConfig.exe', 'EvaPulse.NetConfig.dll',
                  'EvaPulse.Core.dll', 'EvaPulse.Platform.Windows.dll', 'EvaPulse.Presentation.dll', 'EvaPulse.Storage.dll',
                  'Microsoft.Data.Sqlite.dll', 'EvaPulse.runtimeconfig.json', 'EvaPulse.deps.json') {
    if (-not (Test-Path (Join-Path $app $file))) {
        Stop-Delivery "Application/$file is missing"
    }
}

# 6.5-m4: the native SQLite library for Windows x64 must ship with the portable application (recording storage).
if (-not (Get-ChildItem $app -Recurse -File -Filter 'e_sqlite3.dll' | Where-Object { $_.FullName -match 'win-x64' })) {
    Stop-Delivery 'Application: native SQLite (runtimes/win-x64/native/e_sqlite3.dll) is missing'
}

# ----- Source/ (git archive of the built commit) ----------------------------------------------------------------
$src = Join-Path $out 'Source'
$archive = Join-Path ([IO.Path]::GetTempPath()) "evapulse-source-$commit.zip"
git -C $repo archive --format=zip -o $archive HEAD
if ($LASTEXITCODE -ne 0) {
    Stop-Delivery 'git archive failed'
}

Expand-Archive -Path $archive -DestinationPath $src
Remove-Item $archive
foreach ($file in 'EvaPulse.sln', 'global.json', 'Directory.Build.props', 'Directory.Packages.props', 'Build-EVA-Pulse.bat',
                  'README.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md', 'CHANGELOG.md', 'release.json',
                  'src/EvaPulse.App/EvaPulse.App.csproj', 'src/EvaPulse.NetConfig/EvaPulse.NetConfig.csproj') {
    if (-not (Test-Path (Join-Path $src $file))) {
        Stop-Delivery "Source/$file is missing"
    }
}

$testProjects = @(Get-ChildItem (Join-Path $src 'tests') -Filter *.csproj -Recurse)

# ----- TestResults/ (sanitised copies) --------------------------------------------------------------------------
$results = Join-Path $out 'TestResults'
New-Item -ItemType Directory -Path $results | Out-Null
$logs = @(Get-ChildItem $TestResults -File | Where-Object { $_.Extension -in '.trx', '.log' })
$logs += @(Get-ChildItem $repo -File -Filter *.log)
$replacements = [ordered]@{ $repo = '[source]' }  # no angle brackets: the TRX files are XML
foreach ($value in @($env:COMPUTERNAME, $env:USERNAME)) {
    if ($value -and $value.Length -ge 3) {
        $replacements[$value] = '[runner]'
    }
}

foreach ($log in $logs) {
    $text = [IO.File]::ReadAllText($log.FullName)
    foreach ($key in $replacements.Keys) {
        $text = $text.Replace($key, $replacements[$key], [StringComparison]::OrdinalIgnoreCase)
    }

    [IO.File]::WriteAllText((Join-Path $results $log.Name), $text, [Text.UTF8Encoding]::new($false))
}

$suites = @()
foreach ($trx in Get-ChildItem $results -Filter *.trx) {
    [xml] $doc = Get-Content $trx.FullName
    $c = $doc.TestRun.ResultSummary.Counters
    $suites += [pscustomobject]@{
        suite = $trx.BaseName
        total = [int] $c.total
        passed = [int] $c.passed
        failed = [int] $c.failed
        notExecuted = [int] $c.notExecuted
    }
}

# 6.5-m5.1: one routine TRX per test project, plus the optional long-session benchmark run (*.Benchmark.trx)
$routine = @($suites | Where-Object { $_.suite -notlike '*.Benchmark' })
$benchmarks = @($suites | Where-Object { $_.suite -like '*.Benchmark' })
if ($routine.Count -ne $testProjects.Count -or $benchmarks.Count -gt 1) {
    Stop-Delivery "$($routine.Count) routine TRX file(s) for $($testProjects.Count) test project(s), $($benchmarks.Count) benchmark TRX"
}

if (@($suites | Where-Object { $_.failed -ne 0 -or $_.total -eq 0 }).Count -ne 0) {
    Stop-Delivery 'a test suite has failures or no tests; no runnable delivery is produced'
}

$skipped = ($suites | Measure-Object -Property notExecuted -Sum).Sum
if ($skipped -gt 0) {
    Write-Output "::warning title=Skipped tests::$skipped test(s) not executed (listed in BUILD-MANIFEST.json and the TRX files)"
}

# ----- Root documents -------------------------------------------------------------------------------------------
foreach ($file in 'CHANGELOG.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md') {
    Copy-Item (Join-Path $repo $file) (Join-Path $out $file)
}

$builtAt = [DateTime]::UtcNow.ToString('yyyy-MM-dd HH:mm:ss')
$template = Get-Content (Join-Path $repo 'tools/delivery/README.template.md') -Raw
$readme = $template.Replace('{{NAME}}', $name).Replace('{{COMMIT}}', $commit).Replace('{{BUILT_AT}}', $builtAt)
[IO.File]::WriteAllText((Join-Path $out 'README.md'), $readme, [Text.UTF8Encoding]::new($false))

# ----- Checks: privacy, layout, no nested archives --------------------------------------------------------------
$all = @(Get-ChildItem $out -Recurse -Force)
$forbidden = $all | Where-Object {
    ($_.PSIsContainer -and $_.Name -in '.git', '.vs', 'TestResults' -and $_.FullName -ne $results) -or
    ($_.PSIsContainer -and $_.Name -in 'bin', 'obj' -and $_.FullName.StartsWith($src)) -or
    (-not $_.PSIsContainer -and (
        $_.Extension -in '.zip', '.7z', '.rar', '.nupkg', '.binlog', '.pfx', '.p12', '.snk', '.key', '.pem', '.user', '.suo' -or
        $_.Name -like '*settings.json' -or
        $_.Name -eq 'SOURCE.txt' -or
        ($_.Extension -eq '.csv' -and $_.DirectoryName -like '*MacVendors*')))
}
if ($forbidden) {
    Stop-Delivery ('forbidden content: ' + (($forbidden | ForEach-Object { $_.FullName.Substring($out.Length + 1) }) -join ', '))
}

$tokenPattern = 'gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,}|AKIA[0-9A-Z]{16}|-----BEGIN [A-Z ]*PRIVATE KEY-----|xox[abprs]-[A-Za-z0-9-]{10,}'
$textFiles = $all | Where-Object { -not $_.PSIsContainer -and $_.Extension -in '.cs', '.xaml', '.json', '.md', '.txt', '.log', '.trx', '.yml', '.ps1', '.bat', '.props', '.csproj', '.sln', '.xml', '.config' }
$hits = $textFiles | Select-String -Pattern $tokenPattern -List
if ($hits) {
    Stop-Delivery ('token-like text in: ' + (($hits | ForEach-Object { $_.Path.Substring($out.Length + 1) }) -join ', '))
}

$sourceRelease = Get-Content (Join-Path $src 'release.json') -Raw | ConvertFrom-Json
if ($sourceRelease.version -ne $release.version) {
    Stop-Delivery 'Source/release.json does not match the delivery version'
}

# ----- Manifest -------------------------------------------------------------------------------------------------
$hashes = [ordered]@{}
foreach ($file in 'EvaPulse.exe', 'EvaPulse.dll', 'EvaPulse.NetConfig.exe', 'EvaPulse.NetConfig.dll', 'EvaPulse.Core.dll',
                  'EvaPulse.Platform.Windows.dll', 'EvaPulse.Presentation.dll', 'EvaPulse.Storage.dll') {
    $hashes[$file] = (Get-FileHash (Join-Path $app $file) -Algorithm SHA256).Hash.ToLowerInvariant()
}

$appFiles = @(Get-ChildItem $app -Recurse -File)
$srcFiles = @(Get-ChildItem $src -Recurse -File)
$resultFiles = @(Get-ChildItem $results -File | Sort-Object Name | ForEach-Object Name)
$rootFiles = @('README.md', 'CHANGELOG.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md', 'BUILD-MANIFEST.json')
$manifest = [ordered]@{
    name = $name
    product = $release.product
    edition = $release.edition
    version = $release.version
    commit = $commit
    tree = $tree
    ref = $Ref
    pullRequest = $PullRequest
    run = $RunUrl
    runNumber = $RunNumber
    builtAtUtc = $builtAt
    configuration = $Configuration
    sdk = (dotnet --version).Trim()
    runtimeRequirement = '.NET 10 Desktop Runtime (x64), framework-dependent'
    tests = [ordered]@{
        total = ($suites | Measure-Object -Property total -Sum).Sum
        passed = ($suites | Measure-Object -Property passed -Sum).Sum
        failed = ($suites | Measure-Object -Property failed -Sum).Sum
        notExecuted = ($suites | Measure-Object -Property notExecuted -Sum).Sum
        suites = $suites
    }
    application = [ordered]@{
        files = $appFiles.Count
        bytes = ($appFiles | Measure-Object -Property Length -Sum).Sum
        sha256 = $hashes
    }
    testResults = $resultFiles
    root = $rootFiles
    source = [ordered]@{
        files = $srcFiles.Count
        bytes = ($srcFiles | Measure-Object -Property Length -Sum).Sum
        origin = 'git archive of the commit above (tracked files only)'
    }
}
$json = $manifest | ConvertTo-Json -Depth 6
[IO.File]::WriteAllText((Join-Path $out 'BUILD-MANIFEST.json'), $json, [Text.UTF8Encoding]::new($false))

$total = (Get-ChildItem $out -Recurse -File | Measure-Object -Property Length -Sum).Sum
$count = @(Get-ChildItem $out -Recurse -File).Count
$expected = $appFiles.Count + $srcFiles.Count + $resultFiles.Count + $rootFiles.Count
if ($count -ne $expected) {
    Stop-Delivery "the folder holds $count files, $expected expected (Application + Source + TestResults + root)"
}

Write-Output "::notice title=Delivery layout::$count files — Application/ $($appFiles.Count) · Source/ $($srcFiles.Count) · TestResults/ $($resultFiles -join ', ') · root: $($rootFiles -join ', ')"
$mb = [Math]::Round($total / 1MB, 2)
Write-Output "::notice title=Delivery::$name — commit $commit — $($appFiles.Count) application files, $($srcFiles.Count) source files, $($suites.Count) TRX — $mb MB uncompressed"
if ($env:GITHUB_OUTPUT) {
    "name=$name" >> $env:GITHUB_OUTPUT
    "bytes=$total" >> $env:GITHUB_OUTPUT
}

if ($env:GITHUB_STEP_SUMMARY) {
    "## Delivery`n**$name** — commit ``$commit```n`nApplication: $($appFiles.Count) files · Source: $($srcFiles.Count) files · TestResults: $($suites.Count) TRX · $mb MB uncompressed" >> $env:GITHUB_STEP_SUMMARY
}
