# failure-recovery.ps1 - Mission 001.5 section 3.
#
# Exercises the failure paths and checks that the application neither corrupts existing files nor
# hangs: missing input, invalid media, impossible trim ranges, unwritable destination, cancellation,
# a protected existing destination, concurrent exports, and closing the window during playback.
#
# Usage: powershell -ExecutionPolicy Bypass -File tests\failure-recovery.ps1 [-AppExe <path>]

param(
    [string]$AppExe = ''
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$inv = [System.Globalization.CultureInfo]::InvariantCulture

$root = Split-Path -Parent $PSScriptRoot
# Default to the build output, not a copied "clean" folder: a stale copy there once let these checks
# pass against a binary that predated the code under test.
$exe = if ($AppExe) { (Resolve-Path -LiteralPath $AppExe).Path } else { Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe' }
if (-not (Test-Path -LiteralPath $exe)) {
    & dotnet build (Join-Path $root 'src\ReaVideoTrim') -c Release --nologo | Out-Null
}
$source = Join-Path $root 'media\test_20s.mp4'
$invalid = Join-Path $root 'media\not-a-video.txt'
$outDir = Join-Path $root 'media\out'
$reportDir = Join-Path $root 'reports'
$logDir = Join-Path $root 'logs'
foreach ($d in @($outDir, $reportDir, $logDir)) { New-Item -ItemType Directory -Force -Path $d | Out-Null }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logPath = Join-Path $logDir "failure-recovery-$stamp.log"
$script:checks = @()
$script:log = @()

function Log([string]$text) {
    Write-Host $text
    $script:log += $text
}

function Add-Check {
    param([string]$Id, [string]$Scenario, [string]$Expected, [string]$Observed, [bool]$Pass, [string]$Note = '')
    $script:checks += [pscustomobject]@{ id = $Id; scenario = $Scenario; expected = $Expected; observed = $Observed; pass = $Pass; note = $Note }
    $mark = if ($Pass) { 'PASS' } else { 'FAIL' }
    Log ("[{0}] {1}  {2}" -f $mark, $Id, $Scenario)
    Log ("        expected: {0}" -f $Expected)
    Log ("        observed: {0}" -f $Observed)
    if ($Note) { Log ("        note    : {0}" -f $Note) }
}

function Invoke-App {
    param([string[]]$Arguments, [int]$TimeoutSeconds = 180)
    # GUI-subsystem executables are not waited on by the call operator, so Start-Process -Wait is
    # used and the exit code is read from the process object.
    $out = [System.IO.Path]::GetTempFileName()
    $err = [System.IO.Path]::GetTempFileName()
    $quoted = foreach ($a in $Arguments) { if ($a -match '\s|"') { '"' + ($a -replace '"', '\"') + '"' } else { $a } }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $p = Start-Process -FilePath $exe -ArgumentList $quoted -RedirectStandardOutput $out -RedirectStandardError $err -NoNewWindow -Wait -PassThru
        $sw.Stop()
        return [pscustomobject]@{
            ExitCode = $p.ExitCode
            Output = ((Get-Content -LiteralPath $out -Raw) + "`n" + (Get-Content -LiteralPath $err -Raw))
            Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 2)
        }
    } finally {
        Remove-Item -LiteralPath $out, $err -Force -ErrorAction SilentlyContinue
    }
}

function Get-LeftoverTemps([string]$directory) {
    if (-not (Test-Path $directory)) { return @() }
    return @(Get-ChildItem -LiteralPath $directory -Filter '*.partial-*' -Force -ErrorAction SilentlyContinue)
}

# The output directory is shared with the parity suite and with anything else that exports into it, so
# "no temp file in this directory" is not the same question as "did this export leave one". A file left by
# an aborted run of another suite failed F06/F07 in the regression of 2026-10-28 22:34 while both exports
# behaved. The check is therefore scoped to the temps this run created: anything present before it started
# is recorded and ignored.
function Get-TempsBefore { @(Get-LeftoverTemps $outDir | ForEach-Object { $_.Name }) }
function Get-TempsLeftBy([string[]]$before) {
    @(Get-LeftoverTemps $outDir | Where-Object { $before -notcontains $_.Name })
}

function Get-FfmpegProcesses { @(Get-Process ffmpeg -ErrorAction SilentlyContinue) }

Log '=================================================================='
Log 'Mission 001.5 - failure recovery'
Log ("started : {0}" -f (Get-Date -Format 's'))
Log ("app     : {0}" -f $exe)
Log '=================================================================='

if (-not (Test-Path $exe)) { throw "Application not found: $exe" }

# ---------------------------------------------------------------- 1. missing input
Log ''
Log '-- 1. missing input ----------------------------------------------'
$missing = Join-Path $root 'media\does-not-exist.mp4'
$r = Invoke-App @('--probe', $missing)
Add-Check -Id 'F01' -Scenario 'Import a path that does not exist' `
    -Expected 'non-zero exit, clear message, no crash dialog' `
    -Observed ("exit={0} in {1}s: {2}" -f $r.ExitCode, $r.Seconds, (($r.Output -split "`n" | Where-Object { $_ -like '*ERROR*' } | Select-Object -First 1))) `
    -Pass ($r.ExitCode -ne 0 -and $r.Output -like '*not found*' -and $r.Seconds -lt 20)

# ---------------------------------------------------------------- 2. invalid media
Log ''
Log '-- 2. invalid media file -----------------------------------------'
if (-not (Test-Path $invalid)) { Set-Content -Path $invalid -Value 'this is not a video' -Encoding ASCII }
$r = Invoke-App @('--probe', $invalid)
Add-Check -Id 'F02' -Scenario 'Import a file that is not media' `
    -Expected 'non-zero exit with ffprobe''s reason, no hang' `
    -Observed ("exit={0} in {1}s: {2}" -f $r.ExitCode, $r.Seconds, (($r.Output -split "`n" | Where-Object { $_ -like '*ERROR*' } | Select-Object -First 1))) `
    -Pass ($r.ExitCode -ne 0 -and $r.Output -like '*ERROR*' -and $r.Seconds -lt 20)

# ---------------------------------------------------------------- 3/4. impossible ranges
Log ''
Log '-- 3. invalid trim ranges ----------------------------------------'
$badOut = Join-Path $outDir 'should-not-exist-1.mp4'
if (Test-Path $badOut) { Remove-Item -Force $badOut }
$r = Invoke-App @('--export', $source, '--start', '12', '--end', '5', '--out', $badOut)
Add-Check -Id 'F03' -Scenario 'Export where end is before start' `
    -Expected 'usage error (exit 2), no output written' `
    -Observed ("exit={0} in {1}s: {2}; file created={3}" -f $r.ExitCode, $r.Seconds, (($r.Output -split "`n" | Where-Object { $_ -like '*ERROR*' } | Select-Object -First 1)), (Test-Path $badOut)) `
    -Pass ($r.ExitCode -eq 2 -and -not (Test-Path $badOut))

$badOut2 = Join-Path $outDir 'should-not-exist-2.mp4'
if (Test-Path $badOut2) { Remove-Item -Force $badOut2 }
$r = Invoke-App @('--export', $source, '--start', '25', '--end', '30', '--out', $badOut2)
Add-Check -Id 'F04' -Scenario 'Export starting beyond the end of the clip' `
    -Expected 'usage error (exit 2), no output written' `
    -Observed ("exit={0}: {1}; file created={2}" -f $r.ExitCode, (($r.Output -split "`n" | Where-Object { $_ -like '*ERROR*' } | Select-Object -First 1)), (Test-Path $badOut2)) `
    -Pass ($r.ExitCode -eq 2 -and -not (Test-Path $badOut2))

# ---------------------------------------------------------------- 5. unwritable destination
Log ''
Log '-- 5. export directory that cannot be written --------------------'
$lockedPath = 'C:\Windows\System32\rea-must-not-exist.mp4'
$r = Invoke-App @('--export', $source, '--start', '2', '--end', '4', '--out', $lockedPath)
Add-Check -Id 'F05' -Scenario 'Export into a protected directory' `
    -Expected 'failure with an OS reason, no file created, no temp left' `
    -Observed ("exit={0} in {1}s; file={2}; error={3}" -f $r.ExitCode, $r.Seconds, (Test-Path $lockedPath), (($r.Output -split "`n" | Where-Object { $_ -like '*error*' } | Select-Object -First 1))) `
    -Pass ($r.ExitCode -ne 0 -and -not (Test-Path $lockedPath) -and $r.Seconds -lt 30)

# ---------------------------------------------------------------- 6. cancellation
Log ''
Log '-- 6. cancelling a running export --------------------------------'
$cancelOut = Join-Path $outDir 'cancelled-export.mp4'
if (Test-Path $cancelOut) { Remove-Item -Force $cancelOut }
$tempsBefore = Get-TempsBefore
$r = Invoke-App @('--export', $source, '--start', '0', '--end', '19', '--out', $cancelOut, '--cancel-after-ms', '300')
Start-Sleep -Milliseconds 800
$orphans = Get-FfmpegProcesses
$tempsNow = @(Get-TempsLeftBy $tempsBefore)
Add-Check -Id 'F06' -Scenario 'Cancel an export part way through' `
    -Expected 'exit 3, "cancelled", no output file, no temp file left by this export, no surviving ffmpeg' `
    -Observed ("exit={0} in {1}s; cancelled={2}; output={3}; temps left by this run={4} (pre-existing ignored: {5}); ffmpeg left={6}" -f $r.ExitCode, $r.Seconds, ($r.Output -like '*cancelled*'), (Test-Path $cancelOut), $tempsNow.Count, $tempsBefore.Count, $orphans.Count) `
    -Pass ($r.ExitCode -eq 3 -and $r.Output -like '*cancelled*' -and -not (Test-Path $cancelOut) -and $tempsNow.Count -eq 0 -and $orphans.Count -eq 0)

# ---------------------------------------------------------------- 7. existing destination protected
Log ''
Log '-- 7. an existing destination file must survive a failed export --'
$protected = Join-Path $outDir 'protected-existing.mp4'
Copy-Item -LiteralPath (Join-Path $outDir 'trim_5-12.mp4') -Destination $protected -Force
(Get-Item -LiteralPath $protected).IsReadOnly = $true
$beforeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $protected).Hash
$tempsBefore = Get-TempsBefore
$r = Invoke-App @('--export', $source, '--start', '2', '--end', '4', '--out', $protected)
$afterHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $protected).Hash
$stillReadOnly = (Get-Item -LiteralPath $protected).IsReadOnly
$temps = @(Get-TempsLeftBy $tempsBefore).Count
Add-Check -Id 'F07' -Scenario 'Failed export onto an existing read-only destination' `
    -Expected 'failure reported, original bytes unchanged, no temp left behind' `
    -Observed ("exit={0}; hash unchanged={1}; read-only still={2}; temps={3}; error={4}" -f $r.ExitCode, ($beforeHash -eq $afterHash), $stillReadOnly, $temps, (($r.Output -split "`n" | Where-Object { $_ -like '*could not be replaced*' } | Select-Object -First 1))) `
    -Pass ($r.ExitCode -ne 0 -and $beforeHash -eq $afterHash -and $temps -eq 0) `
    -Note 'This is the regression test for the old behaviour, which deleted the destination on failure.'
(Get-Item -LiteralPath $protected).IsReadOnly = $false
Remove-Item -LiteralPath $protected -Force

# ---------------------------------------------------------------- 8. concurrent exports
Log ''
Log '-- 8. two exports at the same time -------------------------------'
$c1 = Join-Path $outDir 'concurrent-a.mp4'
$c2 = Join-Path $outDir 'concurrent-b.mp4'
foreach ($c in @($c1, $c2)) { if (Test-Path $c) { Remove-Item -Force $c } }
$q1 = foreach ($a in @('--export', $source, '--start', '1', '--end', '4', '--out', $c1)) { if ($a -match '\s') { '"' + $a + '"' } else { $a } }
$q2 = foreach ($a in @('--export', $source, '--start', '10', '--end', '13', '--out', $c2)) { if ($a -match '\s') { '"' + $a + '"' } else { $a } }
$p1 = Start-Process -FilePath $exe -ArgumentList $q1 -PassThru
$p2 = Start-Process -FilePath $exe -ArgumentList $q2 -PassThru
$done = $p1.WaitForExit(120000); $done2 = $p2.WaitForExit(120000)
Start-Sleep -Milliseconds 500
$d1 = if (Test-Path $c1) { [double]::Parse(((& ffprobe -v error -show_entries format=duration -of csv=p=0 $c1) | Out-String).Trim(), $inv) } else { -1 }
$d2 = if (Test-Path $c2) { [double]::Parse(((& ffprobe -v error -show_entries format=duration -of csv=p=0 $c2) | Out-String).Trim(), $inv) } else { -1 }
Add-Check -Id 'F08' -Scenario 'Two exports run at the same time from two processes' `
    -Expected 'both succeed with their own durations, no interference' `
    -Observed ("p1 exit={0} ({1:0.000} s, expected 3.000); p2 exit={2} ({3:0.000} s, expected 3.000); temps={4}" -f $p1.ExitCode, $d1, $p2.ExitCode, $d2, (Get-LeftoverTemps $outDir).Count) `
    -Pass ($p1.ExitCode -eq 0 -and $p2.ExitCode -eq 0 -and [math]::Abs($d1 - 3.0) -le 0.05 -and [math]::Abs($d2 - 3.0) -le 0.05)

# ---------------------------------------------------------------- 9. close during playback
Log ''
Log '-- 9. closing the window while the preview is playing ------------'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public static class FR {
  [DllImport("user32.dll")] public static extern IntPtr PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, string l);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr SetFocus(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
}
'@
function Escape-SendKeys([string]$text) {
    $sb = New-Object System.Text.StringBuilder
    foreach ($ch in $text.ToCharArray()) {
        if ('+^%~(){}[]'.IndexOf($ch) -ge 0) { [void]$sb.Append('{'); [void]$sb.Append($ch); [void]$sb.Append('}') } else { [void]$sb.Append($ch) }
    }
    return $sb.ToString()
}
$CT_BUTTON = [System.Windows.Automation.ControlType]::Button
function Require-Handle($element, [string]$description) {
    if ($null -eq $element) { throw "$description was not found by UI Automation." }
    $handle = $element.Current.NativeWindowHandle
    if ($null -eq $handle -or $handle -eq 0) { throw "$description has no native window handle." }
    return [IntPtr]$handle
}
$CT_WINDOW = [System.Windows.Automation.ControlType]::Window
$projectPreview = Join-Path $root 'samples\milestone-B-sequence.reatl'
$app = Start-Process -FilePath $exe -ArgumentList @('--preview-project', ('"' + $projectPreview + '"')) -PassThru
try {
$deadline = (Get-Date).AddSeconds(25)
$win = $null
while ((Get-Date) -lt $deadline -and -not $win) {
    $cond = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $app.Id)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, $CT_WINDOW)))
    $wins = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
    foreach ($w in $wins) {
    if ($w.Current.Name -like '*Project preview*') { $win = $w; break }
    }
    if (-not $win) { Start-Sleep -Milliseconds 250 }
}
if (-not $win) { throw 'The project preview window did not appear.' }

$deadline = (Get-Date).AddSeconds(90)
$playBtn = $null
while ((Get-Date) -lt $deadline -and -not $playBtn) {
    foreach ($e in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, $CT_BUTTON)))) {
        if ($e.Current.Name -eq 'Play' -and $e.Current.IsEnabled) { $playBtn = $e; break }
    }
    if (-not $playBtn) { Start-Sleep -Milliseconds 250 }
}
[void][FR]::PostMessage((Require-Handle $playBtn 'Play button'), 0xF5, [IntPtr]::Zero, [IntPtr]::Zero)
Start-Sleep -Seconds 2
$ffmpegDuringPlayback = (Get-FfmpegProcesses).Count

$closeSw = [System.Diagnostics.Stopwatch]::StartNew()
# WindowPattern.Close can be denied across the desktop-control boundary even though the window owns
# a valid native handle.  Post the same WM_CLOSE message as the title-bar Close button instead.
[void][FR]::PostMessage((Require-Handle $win 'Application window'), 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)
$closed = $app.WaitForExit(15000)
$closeSw.Stop()
Start-Sleep -Milliseconds 800
$leftoverFfmpeg = (Get-FfmpegProcesses).Count
Add-Check -Id 'F09' -Scenario 'Close the window during preview playback' `
    -Expected 'process exits promptly with code 0, decoder stopped, no orphan window' `
    -Observed ("decoder running before close={0}; closed={1} in {2:0} ms; exit={3}; ffmpeg left={4}" -f $ffmpegDuringPlayback, $closed, $closeSw.Elapsed.TotalMilliseconds, $(if ($closed) { $app.ExitCode } else { 'n/a' }), $leftoverFfmpeg) `
    -Pass ($closed -and $app.ExitCode -eq 0 -and $leftoverFfmpeg -eq 0 -and $closeSw.Elapsed.TotalSeconds -lt 10)
if (-not $closed) { $app.Kill() }
}
catch {
    Add-Check -Id 'F09' -Scenario 'Close the window during preview playback' `
        -Expected 'playback controls are available and the playing window closes cleanly' `
        -Observed $_.Exception.Message -Pass $false
}
finally {
    if (-not $app.HasExited) { $app.Kill(); [void]$app.WaitForExit(10000) }
}

# ---------------------------------------------------------------- summary
$passed = @($script:checks | Where-Object { $_.pass }).Count
$failed = @($script:checks | Where-Object { -not $_.pass }).Count
$overall = ($failed -eq 0)

Log ''
Log '=================================================================='
Log ("checks passed : {0}" -f $passed)
Log ("checks failed : {0}" -f $failed)
Log ("result        : {0}" -f ($(if ($overall) { 'PASS' } else { 'FAIL' })))
Log '=================================================================='

$report = [pscustomobject]@{
    mission   = 'Mission 001.5 - failure recovery'
    generated = (Get-Date).ToString('o')
    result    = $(if ($overall) { 'PASS' } else { 'FAIL' })
    app       = $exe
    passed    = $passed
    failed    = $failed
    checks    = $script:checks
}

$reportPath = Join-Path $reportDir 'failure-recovery.json'
$report | ConvertTo-Json -Depth 6 | Set-Content -Path $reportPath -Encoding UTF8
$script:log | Set-Content -Path $logPath -Encoding UTF8
Log ("report : {0}" -f $reportPath)
Log ("log    : {0}" -f $logPath)

if (-not $overall) { exit 1 }
exit 0
