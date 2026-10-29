# regression.ps1 - run every suite in this repository against one recorded build.
#
# Each suite keeps its own report and log; this driver adds only what a per-suite run cannot show:
#   * the executable was built once, before the first suite, and every suite reports the same path;
#   * the executable's SHA256 is recorded before and after the run, so "the same freshly built
#     executable" is checkable rather than asserted (the .NET SDK builds deterministically, so an
#     unchanged source tree produces identical bytes; the suites that build again are the test);
#   * one suite failing does not stop the others, and the exit code says whether any failed.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tests\regression.ps1 [-SkipBuild]
#          [-Only mission003,gui-verify] [-Append]   one suite at a time, merged into one report
#
# A long GUI suite can exceed a single command window, so -Only runs a subset and -Append merges the
# result into the report an earlier invocation wrote instead of replacing it. Every entry records the
# executable hash that was in force while it ran, so a merged report still shows whether the suites
# shared one build.
param(
    [switch]$SkipBuild,
    [string]$Only = '',
    [switch]$Append
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
# The .exe is the apphost, a launcher whose bytes do not change when the source does; the code is in the
# assembly beside it. Hashing the apphost reported "the same build" across changes to the application, so
# the drift check follows the assembly.
$assembly = Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.dll'
# A unique id for this run, and the wall clock it started at. The stamp alone is only second-resolution
# and identical across suites that share a driver invocation; the id is what a report, a log and a
# screenshot can all be tied back to.
$startedAtDate = Get-Date
$stamp = $startedAtDate.ToString('yyyyMMdd-HHmmss')
$runId = 'reg-' + $stamp + '-' + (-join ((48..57) + (97..102) | Get-Random -Count 6 | ForEach-Object { [char]$_ }))
$logDir = Join-Path $root 'logs'
$reportPath = Join-Path $root 'reports\regression.json'
$logPath = Join-Path $logDir ('regression-' + $stamp + '.log')
New-Item -ItemType Directory -Force -Path $logDir, (Split-Path -Parent $reportPath) | Out-Null

$script:lines = New-Object System.Collections.Generic.List[string]

function Say([string]$text) {
    Write-Host $text
    $script:lines.Add($text)
}

# Category keeps the two kinds of result apart in the report: the editor suites answer "does the product
# work", and desktop-health answers "is the automation tooling reliable right now". Both are reported,
# and a failure in either still fails the run - they are just not the same claim.
function Suite {
    param([string]$Name, [string]$Kind, [string]$Path, [string[]]$Arguments = @(), [string]$Category = 'editor')
    return [pscustomobject]@{ Name = $Name; Kind = $Kind; Path = $Path; Arguments = $Arguments; Category = $Category }
}

$suites = @(
    (Suite 'timeline-core'  'ps1' 'tests\timeline-core.ps1')
    (Suite 'validate'       'ps1' 'tests\validate.ps1')
    (Suite 'sequence'       'ps1' 'tests\sequence.ps1')
    (Suite 'preview-parity' 'ps1' 'tests\preview-parity.ps1')
    (Suite 'preview-audio'  'ps1' 'tests\preview-audio.ps1')
    (Suite 'preview-performance' 'ps1' 'tests\preview-performance.ps1' @('-SkipBuild'))
    (Suite 'desktop-health' 'ps1' 'tools\Test-DesktopControlHealth.ps1' @() 'desktop-control')
    (Suite 'preview-verify' 'ps1' 'tests\preview-verify.ps1')
    (Suite 'gui-verify'     'ps1' 'tests\gui-verify.ps1')
    (Suite 'failure-recovery' 'ps1' 'tests\failure-recovery.ps1')
    (Suite 'milestone-c'    'ps1' 'tests\milestone-c.ps1' @('-SkipBuild'))
    (Suite 'mission003'     'ps1' 'tests\mission003.ps1' @('-SkipBuild'))
)

# -File hands the argument over as one string, so the list is comma-separated rather than bound as
# an array (`-Only a,b` -- not `-Only a -Only b`, which PowerShell would accept but -File will not).
$onlyList = @($Only -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
if ($onlyList.Count -gt 0) {
    $known = @($suites | ForEach-Object { $_.Name })
    $unknown = @($onlyList | Where-Object { $known -notcontains $_ })
    if ($unknown.Count -gt 0) { Write-Host ('unknown suite: ' + ($unknown -join ', ')); exit 2 }
    $suites = @($suites | Where-Object { $onlyList -contains $_.Name })
}

function Invoke-Suite($suite) {
    $path = Join-Path $root $suite.Path
    $suiteLog = Join-Path $logDir ($suite.Name + '-' + $stamp + '.log')
    if (-not (Test-Path -LiteralPath $path)) {
        return [pscustomobject]@{ Suite = $suite.Name; Status = 'MISSING'; Seconds = 0.0; ExitCode = $null; Log = $suiteLog; Path = $suite.Path }
    }

    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $path) + $suite.Arguments
    Say ('  > ' + $suite.Path + ' ' + ($suite.Arguments -join ' '))
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $output = & powershell @arguments 2>&1 | ForEach-Object { $_.ToString() }
    $code = $LASTEXITCODE
    $watch.Stop()
    $output | Set-Content -LiteralPath $suiteLog -Encoding UTF8

    foreach ($line in $output) {
        if ($line -match '^\s*(\[FAIL|FAIL|BLOCKED|--- .*: FAIL|failed)') { Say ('    ' + $line.Trim()) }
    }

    $tail = ($output | Select-Object -Last 1)
    $status = if ($code -eq 0) { 'PASS' } else { 'FAIL' }
    Say ('    {0} ({1:0.0} s, exit {2}) {3}' -f $status, $watch.Elapsed.TotalSeconds, $code, $tail)
    return [pscustomobject]@{
        Suite    = $suite.Name
        Path     = $suite.Path
        Status   = $status
        Seconds  = [Math]::Round($watch.Elapsed.TotalSeconds, 1)
        ExitCode = $code
        LastLine = $tail
        Log      = $suiteLog
    }
}

Say ('regression run ' + $stamp)
Say ('run id          : ' + $runId)
Say ('repository      : ' + $root)

if (-not $SkipBuild) {
    Say ''
    Say '=== build ==='
    $build = & dotnet build (Join-Path $root 'src\ReaVideoTrim\ReaVideoTrim.csproj') -c Release --nologo 2>&1 | ForEach-Object { $_.ToString() }
    $build | Set-Content -LiteralPath (Join-Path $logDir ('regression-build-' + $stamp + '.log')) -Encoding UTF8
    $buildCode = $LASTEXITCODE
    foreach ($line in $build) { if ($line -match 'error|warning|Build succeeded') { Say ('  ' + $line.Trim()) } }
    if ($buildCode -ne 0) {
        Say ('build FAILED (exit {0})' -f $buildCode)
        Say ('see logs\regression-build-' + $stamp + '.log')
        exit 1
    }
}

if (-not (Test-Path -LiteralPath $exe)) { Say ('missing executable: ' + $exe); exit 1 }
if (-not (Test-Path -LiteralPath $assembly)) { Say ('missing assembly: ' + $assembly); exit 1 }
$hashBefore = (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash
$builtAt = (Get-Item -LiteralPath $assembly).LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss')

# Which source is this binary? The assembly hash proves the suites shared one build; the revision and the
# dirty flag prove which source that build came from, so a report can be tied to a commit rather than to
# "whatever was on disk".
$sourceRev = (& git -C $root rev-parse --short HEAD 2>$null)
$sourceDirty = @(& git -C $root status --porcelain -- src 2>$null | Where-Object { $_ })
Say ('executable      : ' + $exe)
Say ('assembly        : ' + $assembly)
Say ('built           : ' + $builtAt)
Say ('source revision : ' + $sourceRev + $(if ($sourceDirty.Count -gt 0) { ' (src has uncommitted changes)' } else { ' (src clean)' }))
Say ('sha256 (before) : ' + $hashBefore)

$results = New-Object System.Collections.Generic.List[object]
foreach ($suite in $suites) {
    Say ''
    Say ('=== ' + $suite.Name + ' ===')
    $results.Add((Invoke-Suite $suite))
}

$hashAfter = (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash
Say ''
Say '=== summary ==='
foreach ($r in $results) { Say ('  {0,-17} {1,-4} {2,7:0.0} s' -f $r.Suite, $r.Status, $r.Seconds) }
Say ('sha256 (after)  : ' + $hashAfter)

$sameBinary = ($hashBefore -eq $hashAfter)
if (-not $sameBinary) { Say 'WARNING: the executable changed during the run' }

$failed = @($results | Where-Object { $_.Status -ne 'PASS' })
$sameBinary = ($hashBefore -eq $hashAfter)
if (-not $sameBinary) { Say 'WARNING: the executable changed during the run' }

# -Append: keep what an earlier invocation recorded for the suites this one did not run.
$ran = @($results | ForEach-Object { $_.Suite })
$merged = New-Object System.Collections.Generic.List[object]
$runs = New-Object System.Collections.Generic.List[object]
if ($Append -and (Test-Path -LiteralPath $reportPath)) {
    $previous = Get-Content -Raw -LiteralPath $reportPath | ConvertFrom-Json
    foreach ($entry in $previous.suites) { if ($ran -notcontains $entry.Suite) { $merged.Add($entry) } }
    foreach ($entry in $previous.runs) { $runs.Add($entry) }
}
foreach ($entry in $results) { $merged.Add($entry) }
$runs.Add([pscustomobject]@{
        stamp         = $stamp
        sha256_before = $hashBefore
        sha256_after  = $hashAfter
        same_binary   = $sameBinary
        suites        = $ran
    })

$failed = @($merged | Where-Object { $_.Status -ne 'PASS' })
$binaryDrift = @($runs | Where-Object { -not $_.same_binary })
$ok = ($failed.Count -eq 0) -and ($binaryDrift.Count -eq 0)

# Pictures and reports the suites wrote while this run was going: the manifest names the artefacts, not
# just the suites, so "which screenshots did this build produce" is answerable from the file itself.
$artifactList = @(Get-ChildItem -LiteralPath (Join-Path $root 'docs') -Recurse -File -ErrorAction SilentlyContinue |
    Where-Object { $_.LastWriteTime -ge $startedAtDate } |
    ForEach-Object {
        [pscustomobject]@{
            file  = $_.FullName.Substring($root.Length + 1).Replace('\', '/')
            bytes = $_.Length
        }
    } | Sort-Object file)

$report = [pscustomobject]@{
    ok            = $ok
    run_id        = $runId
    started_at    = $startedAtDate.ToString('o')
    finished_at   = (Get-Date).ToString('o')
    git_commit    = (& git -C $root rev-parse HEAD 2>$null)
    git_branch    = (& git -C $root branch --show-current 2>$null)
    stamp         = $stamp
    executable    = $exe
    assembly      = $assembly
    built_at      = $builtAt
    source_revision = $sourceRev
    source_dirty  = ($sourceDirty.Count -gt 0)
    sha256        = $hashBefore
    suites_run    = $merged.Count
    suites_passed = @($merged | Where-Object { $_.Status -eq 'PASS' }).Count
    suites_failed = $failed.Count
    # Two answers, not one: the product and the tooling.
    editor = [pscustomobject]@{
        suites = @($merged | Where-Object { $_.Category -ne 'desktop-control' }).Count
        failed = @($merged | Where-Object { $_.Category -ne 'desktop-control' -and $_.Status -ne 'PASS' }).Count
    }
    desktop_control = [pscustomobject]@{
        suites = @($merged | Where-Object { $_.Category -eq 'desktop-control' }).Count
        failed = @($merged | Where-Object { $_.Category -eq 'desktop-control' -and $_.Status -ne 'PASS' }).Count
    }
    suites        = $merged
    runs          = $runs
    artifacts     = $artifactList
}
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $reportPath -Encoding UTF8
$script:lines | Set-Content -LiteralPath $logPath -Encoding UTF8

Say ''
Say ('report   : ' + $reportPath)
Say ('log      : ' + $logPath)
Say ('RESULT   : ' + $(if ($ok) { 'ALL SUITES PASSED' } else { 'FAILURES PRESENT' }))

foreach ($r in $merged) { Say ('  {0,-17} {1,-4} {2,7:0.0} s' -f $r.Suite, $r.Status, $r.Seconds) }

exit $(if ($ok) { 0 } else { 1 })
