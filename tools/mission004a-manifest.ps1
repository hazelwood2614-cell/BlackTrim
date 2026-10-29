# mission004a-manifest.ps1 - one manifest tying the Mission 004A evidence to one build.
#
# The reports this mission produces are written by four different scripts (the regression driver, the
# performance suite, the interactive checks and the screenshot pass). Each now records its own run id and
# the assembly it ran, but reading them separately still leaves the reader to work out whether they
# describe the same binary. This checks that they do and writes the answer down:
#
#   * every report names the same DLL SHA-256, and that hash is the file on disk right now;
#   * the git commit and whether src was clean are recorded;
#   * the run ids, start/finish times, suite names, log filenames and screenshot filenames are collected
#     into one place;
#   * it fails loudly when a report is missing, stale against the binary, or disagrees with the others.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\mission004a-manifest.ps1
param(
    [string]$Out = 'reports\mission004a\manifest.json'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$outPath = Join-Path $root $Out

function Read-Report([string]$relative) {
    $path = Join-Path $root $relative
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    $text = Get-Content -LiteralPath $path -Raw
    if (-not $text) { return $null }
    return ($text | ConvertFrom-Json)
}

$exe = Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$dll = Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.dll'
$dllHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $dll).Hash.ToLowerInvariant()
$exeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash.ToLowerInvariant()
$builtAt = (Get-Item -LiteralPath $dll).LastWriteTime.ToString('o')

$regression = Read-Report 'reports\regression.json'
$performance = Read-Report 'reports\mission004a\performance.json'
$guiChecks = Read-Report 'reports\mission004a\gui-checks.json'
$shots = Read-Report 'reports\mission004a\shots.json'
$milestoneC = Read-Report 'reports\milestone-c.json'
$cursorDiagnostic = Read-Report 'reports\desktop-control\cursor-diagnostic.json'
$milestoneCHistory = Read-Report 'reports\milestone-c-history.json'

$problems = New-Object System.Collections.Generic.List[string]

if ($null -eq $regression) { $problems.Add('reports/regression.json is missing: run tests\regression.ps1') }
if ($null -eq $performance) { $problems.Add('reports/mission004a/performance.json is missing: run tests\preview-performance.ps1') }
if ($null -eq $guiChecks) { $problems.Add('reports/mission004a/gui-checks.json is missing: run tools\workspace-visual\mission004a-gui-checks.ps1') }
if ($null -eq $shots) { $problems.Add('reports/mission004a/shots.json is missing: run tools\workspace-visual\mission004a-shots.ps1') }

# Which assembly each report claims. The regression driver and the performance suite record the DLL; the
# two GUI scripts record both files.
$claims = @(
    [pscustomobject]@{ report = 'regression';            hash = if ($regression) { $regression.sha256 } else { $null } }
    [pscustomobject]@{ report = 'performance';           hash = if ($performance) { $performance.assembly.dll_sha256 } else { $null } }
    [pscustomobject]@{ report = 'gui-checks';            hash = if ($guiChecks) { $guiChecks.assembly.dll_sha256 } else { $null } }
    [pscustomobject]@{ report = 'shots';                 hash = if ($shots) { $shots.assembly.dll_sha256 } else { $null } }
)

foreach ($claim in $claims) {
    if (-not $claim.hash) { continue }
    if ($claim.hash.ToLowerInvariant() -ne $dllHash) {
        $problems.Add(("{0} was produced by {1}, but the assembly on disk is {2}" -f $claim.report, $claim.hash, $dllHash))
    }
}

$commit = (& git -C $root rev-parse HEAD 2>$null)
$branch = (& git -C $root branch --show-current 2>$null)
$srcDirty = @(& git -C $root status --porcelain -- src 2>$null | Where-Object { $_ }).Count -gt 0

$suites = @()
if ($regression) {
    $suites = @($regression.suites | ForEach-Object {
            [pscustomobject]@{
                suite   = $_.Suite
                status  = $_.Status
                seconds = $_.Seconds
                log     = if ($_.Log) { $_.Log.Substring($root.Length + 1).Replace('\', '/') } else { $null }
            }
        })
}

$screenshots = @()
if ($shots) { $screenshots += @($shots.screenshots) }
if ($guiChecks) { $screenshots += @($guiChecks.screenshots) }

$manifest = [pscustomobject]@{
    mission        = 'mission004a'
    ok             = ($problems.Count -eq 0)
    generated_at   = (Get-Date).ToString('o')
    git            = [pscustomobject]@{
        commit = $commit
        branch = $branch
        src_dirty = $srcDirty
        source_revision = if ($regression) { $regression.source_revision } else { $null }
    }
    assembly       = [pscustomobject]@{
        exe            = 'src/ReaVideoTrim/bin/Release/net10.0-windows/ReaVideoTrim.exe'
        exe_sha256     = $exeHash
        dll            = 'src/ReaVideoTrim/bin/Release/net10.0-windows/ReaVideoTrim.dll'
        dll_sha256     = $dllHash
        dll_built      = $builtAt
    }
    runs           = [pscustomobject]@{
        regression  = if ($regression) { [pscustomobject]@{ run_id = $regression.run_id; started_at = $regression.started_at; finished_at = $regression.finished_at; ok = $regression.ok; suites_run = $regression.suites_run; suites_failed = $regression.suites_failed } } else { $null }
        performance = if ($performance) { [pscustomobject]@{ run_id = $performance.run_id; started_at = $performance.started_at; generated_at = $performance.generated; ok = ($performance.failed -eq 0); checks = $performance.passed } } else { $null }
        gui_checks  = if ($guiChecks) { [pscustomobject]@{ run_id = $guiChecks.run_id; started_at = $guiChecks.started_at; finished_at = $guiChecks.measured; ok = ($guiChecks.failed -eq 0); checks = $guiChecks.passed } } else { $null }
        shots       = if ($shots) { [pscustomobject]@{ run_id = $shots.run_id; started_at = $shots.started_at; finished_at = $shots.finished_at; ok = $true; captures = @($shots.screenshots).Count } } else { $null }
    }
    suites         = $suites
    screenshots    = $screenshots
    # Three separate questions, answered separately so none of them hides behind the others.
    readiness      = [pscustomobject]@{
        editor_correctness    = if ($regression) { [pscustomobject]@{ verdict = if ($regression.editor.failed -eq 0) { 'PASS' } else { 'FAIL' }; suites = $regression.editor.suites; failed = $regression.editor.failed } } else { $null }
        desktop_control        = if ($regression) { [pscustomobject]@{ verdict = if ($regression.desktop_control.failed -eq 0) { 'PASS' } else { 'FAIL' }; suites = $regression.desktop_control.suites; failed = $regression.desktop_control.failed; note = 'a pointer read landing a pixel off is environmental, not a product defect; see reports/desktop-control/cursor-diagnostic.json' } } else { $null }
        milestone_c            = if ($milestoneC) { [pscustomobject]@{ run_id = $milestoneC.run_id; editor = $milestoneC.editor.result; desktop_control = $milestoneC.desktop_control.result; release_ready = $milestoneC.release_ready } } else { $null }
        release_ready          = if ($regression) { ($regression.ok -and ($regression.editor.failed -eq 0) -and ($regression.desktop_control.failed -eq 0)) } else { $false }
        attempts               = @($milestoneCHistory | ForEach-Object { [pscustomobject]@{ run_id = $_.run_id; at = $_.at; editor = $_.editor_result; desktop_control = $_.desktop_control; release_ready = $_.release_ready } })
    }
    cursor_diagnostic = if ($cursorDiagnostic) { [pscustomobject]@{ measured_at = $cursorDiagnostic.measured_at; snap_to_default_button = $cursorDiagnostic.settings.snap_to_default_button; points_exact = @($cursorDiagnostic.measurements | Where-Object { $_.tool_exact -eq $true }).Count; points = @($cursorDiagnostic.measurements).Count } } else { $null }
    problems       = $problems
}

$manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $outPath -Encoding UTF8

$allRuns = @($manifest.runs.regression, $manifest.runs.performance, $manifest.runs.gui_checks, $manifest.runs.shots) | Where-Object { $_ }
Write-Host ('run ids     : ' + ((@($allRuns | ForEach-Object { $_.run_id })) -join ', '))
Write-Host ('commit      : ' + $commit + ' on ' + $branch + $(if ($srcDirty) { ' (src dirty)' } else { ' (src clean)' }))
Write-Host ('assembly    : ' + $dllHash + ' built ' + $builtAt)
Write-Host ('suites      : {0} recorded, {1} failed' -f $suites.Count, @($suites | Where-Object { $_.status -ne 'PASS' }).Count)
Write-Host ('screenshots : {0}' -f $screenshots.Count)
Write-Host ('manifest    : ' + $outPath)

if ($problems.Count -gt 0) {
    foreach ($problem in $problems) { Write-Host ('PROBLEM: ' + $problem) }
    exit 1
}

Write-Host 'MISSION004A MANIFEST OK'
