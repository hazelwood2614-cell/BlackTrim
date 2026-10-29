# Mission 004A interactive checks against the real window: transport behaviour at the end of the
# sequence, replay, and how quickly the UI answers while two 1080p layers play.
#
# Two measurement decisions shape this script, and both come from things that went wrong first:
#
#  * Live state is read from the controls' own windows (GetWindowText, IsWindowEnabled). A UI Automation
#    descendant walk of this window costs 0.7-6.4 s because of the log, media and timeline panels, which
#    is longer than the events being measured; UI Automation runs once here, for geometry only.
#  * Every action is followed by bounded polling for the state it is supposed to produce, not a fixed
#    sleep. A posted click can sit in the queue behind a busy UI thread, so "clicked and slept 400 ms"
#    measures the sleep, not the application. The poll reports how long the action actually took.
#
# The view is fitted before any ruler click: this fixture opens zoomed, where a click at 5.2 s would
# land outside the canvas and hit the inspector instead.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\workspace-visual\mission004a-gui-checks.ps1
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
Import-Module (Join-Path $repo 'tools\DesktopTools.psm1') -Force
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing

$exe = Join-Path $repo 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$dll = Join-Path $repo 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.dll'
$project = Join-Path $repo 'samples\mission4\perf-two-layer-1080p.reatl'
$out = Join-Path $repo 'docs\mission004a'
$reportDir = Join-Path $repo 'reports\mission004a'
New-Item -ItemType Directory -Force -Path $out, $reportDir | Out-Null

$inv = [System.Globalization.CultureInfo]::InvariantCulture
$script:steps = New-Object System.Collections.Generic.List[object]
$script:shots = New-Object System.Collections.Generic.List[object]
$script:runId = 'm4gui-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + (-join ((48..57) + (97..102) | Get-Random -Count 6 | ForEach-Object { [char]$_ }))
$script:startedAt = (Get-Date).ToString('o')
$script:clock = [System.Diagnostics.Stopwatch]::StartNew()

function Say($msg) { Write-Host ("  [{0,6:0.0}s] {1}" -f $script:clock.Elapsed.TotalSeconds, $msg) }
function Fail($msg) { throw "FAILED: $msg" }

function Add-Step([string]$id, [string]$what, [string]$observed, [bool]$pass) {
    $script:steps.Add([pscustomobject]@{ id = $id; check = $what; observed = $observed; pass = $pass })
    $mark = if ($pass) { 'PASS' } else { 'FAIL' }
    Say ("[{0}] {1}  {2}" -f $mark, $id, $what)
    Say ("        observed: {0}" -f $observed)
}

if (-not ('ReaWorkspaceNative' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
public static class ReaWorkspaceNative {
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int max);
    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    public const uint BM_CLICK = 0x00F5;

    public static string FindMatch(IntPtr parent, string pattern) {
        string found = null;
        EnumChildWindows(parent, delegate (IntPtr h, IntPtr l) {
            var buffer = new StringBuilder(2048);
            GetWindowTextW(h, buffer, buffer.Capacity);
            var text = buffer.ToString();
            if (text.Length > 0 && Regex.IsMatch(text, pattern)) { found = text; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public static IntPtr FindHandle(IntPtr parent, string text) {
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(parent, delegate (IntPtr h, IntPtr l) {
            var buffer = new StringBuilder(512);
            GetWindowTextW(h, buffer, buffer.Capacity);
            if (string.Equals(buffer.ToString(), text, StringComparison.Ordinal)) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public static string Dump(IntPtr parent) {
        var all = new StringBuilder();
        EnumChildWindows(parent, delegate (IntPtr h, IntPtr l) {
            var buffer = new StringBuilder(512);
            GetWindowTextW(h, buffer, buffer.Capacity);
            if (buffer.Length > 0) all.AppendLine(buffer.ToString());
            return true;
        }, IntPtr.Zero);
        return all.ToString();
    }
}
'@
}

Add-Type -Namespace Ws -Name Size -MemberDefinition @'
[DllImport("user32.dll", SetLastError = true)]
public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
'@ -ErrorAction SilentlyContinue

$state = Get-DtwWorkstationState
if ($state.locked) { Fail $state.reason }

Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600

$launch = Start-DtwApp -Path $exe -AppArguments @('--workspace', $project) -TimeoutMs 60000
if (-not $launch.ok) { Fail "the workspace did not open: $($launch.error)" }
$script:appPid = $launch.launched_pid
$script:hwnd = $launch.target_hwnd
$script:window = [IntPtr]::new([int64]$script:hwnd)

$found = Get-DtwWindow -Hwnd $script:hwnd
if (-not $found.ok) { Fail "the launched window cannot be queried: $($found.error)" }
if ($found.target_pid -ne $script:appPid) { Fail "handle $($script:hwnd) belongs to pid $($found.target_pid), not the launched $($script:appPid)" }
Add-Step 'E01' 'The window under test is the process that was launched' `
    ("pid={0}; hwnd={1}; class='{2}'; title='{3}'; dpi={4}" -f $found.target_pid, $found.target_hwnd, $found.target_class, $found.target_title, $found.target_dpi) $true

# One automation pass for geometry; everything after this is a cheap window-text read.
function Controls { return (Get-DtwControls -Hwnd $script:hwnd).controls }
function Element([string]$name) { return (Controls) | Where-Object { $_.name -eq $name } | Select-Object -First 1 }
function Rect-Of($element) {
    $p = $element.rect -split '[ ,x]+'
    return @{ X = [int]$p[0]; Y = [int]$p[1]; W = [int]$p[2]; H = [int]$p[3] }
}

# The window is resized to its final size *before* any geometry is read: the first version of this
# script captured the canvas rectangle at launch and then resized the window, so every later click used
# coordinates from the old layout and landed wherever the new one happened to put them.
[void][Ws.Size]::SetWindowPos($script:window, [IntPtr]::Zero, 40, 30, 1536, 816, 0x0040)
Start-Sleep -Milliseconds 1800
Start-Sleep -Seconds 2

$canvasEl = Element 'TIMELINE CANVAS'
$monitorCaption = Element 'PROGRAM MONITOR'
$inspectorCaption = Element 'INSPECTOR'
$playElement = Element 'Play'
$mediaEl = Element 'MEDIA LIBRARY'
foreach ($pair in @(@($canvasEl, 'timeline canvas'), @($monitorCaption, 'program monitor'), @($inspectorCaption, 'inspector'), @($playElement, 'Play button'), @($mediaEl, 'media library'))) {
    if (-not $pair[0]) { Fail ("{0} is not exposed through UI Automation" -f $pair[1]) }
}

$canvasRect = Rect-Of $canvasEl
$capRect = Rect-Of $monitorCaption
$inspRect = Rect-Of $inspectorCaption
$playRect = Rect-Of $playElement
$band = @{
    X = $capRect.X + 6
    Y = $capRect.Y + 30
    W = ($inspRect.X - $capRect.X) - 14
    H = ($playRect.Y - ($capRect.Y + 30)) - 12
}
if ($band.W -le 0 -or $band.H -le 0) { Fail ("the monitor band is empty: {0}x{1}" -f $band.W, $band.H) }
Say ("canvas {0},{1} {2}x{3}; monitor band {4},{5} {6}x{7}" -f $canvasRect.X, $canvasRect.Y, $canvasRect.W, $canvasRect.H, $band.X, $band.Y, $band.W, $band.H)

$playHwnd = [ReaWorkspaceNative]::FindHandle($script:window, 'Play')
$fitHwnd = [ReaWorkspaceNative]::FindHandle($script:window, 'Fit')
$zoomInHwnd = [ReaWorkspaceNative]::FindHandle($script:window, '+')
$zoomOutHwnd = [ReaWorkspaceNative]::FindHandle($script:window, [string][char]0x2212)
if ($zoomOutHwnd -eq [IntPtr]::Zero) { $zoomOutHwnd = [ReaWorkspaceNative]::FindHandle($script:window, '-') }
if ($playHwnd -eq [IntPtr]::Zero) { Fail 'the Play button has no window handle' }
if ($zoomInHwnd -eq [IntPtr]::Zero -or $zoomOutHwnd -eq [IntPtr]::Zero) { Fail 'the zoom buttons have no window handles' }

function Assert-OnTop([string]$what) {
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        Step-DtwActivate -Hwnd $script:hwnd | Out-Null
        $r = (Get-DtwWindow -Hwnd $script:hwnd).target_rect -split '[ ,x]+'
        $cx = [int]$r[0] + [int]([int]$r[2] / 2)
        $cy = [int]$r[1] + [int]([int]$r[3] / 2)
        $at = Get-DtwWindowAt -X $cx -Y $cy
        if ($at.root_pid -eq $script:appPid) { return }
        Start-Sleep -Milliseconds 500
    }

    Fail ("${what}: the editor is not the window in front (centre is pid $($at.root_pid))")
}

function Shot([string]$name, [string]$crop) {
    Assert-OnTop $name
    $path = Join-Path $out $name
    $shot = if ($crop) { Save-DtwCapture -Out $path -Crop $crop } else { Save-DtwCapture -Out $path }
    if (-not $shot.ok) { Fail "capture $name failed: $($shot.error)" }
    Say ("captured {0} ({1})" -f $name, $shot.png_size)
    $script:shots.Add([pscustomobject]@{
            file     = $name
            png_size = $shot.png_size
            sha256   = (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()
            window   = [pscustomobject]@{ pid = $script:appPid; hwnd = $script:hwnd }
        })
    return $path
}

function Transport {
    # "HH:MM:SS:FF / HH:MM:SS:FF" -> seconds, or -1 when the label cannot be read.
    $text = [ReaWorkspaceNative]::FindMatch($script:window, '^\d\d:\d\d:\d\d:\d\d / ')
    if (-not $text) { return -1 }
    if ($text -match '^(\d+):(\d\d):(\d\d):(\d\d)') {
        return [int]$Matches[1] * 3600 + [int]$Matches[2] * 60 + [int]$Matches[3] + [int]$Matches[4] / 30.0
    }

    return -1
}

function Status {
    $text = [ReaWorkspaceNative]::FindMatch($script:window, '^(playing|paused at)')
    if ($text) { return $text }
    return ''
}

function Zoom {
    $text = [ReaWorkspaceNative]::FindMatch($script:window, '^zoom [0-9.]+ px/s')
    if ($text -and $text -match '^zoom ([0-9.]+) px/s') { return [double]::Parse($Matches[1], $inv) }
    return 0
}

function View-Start {
    $text = [ReaWorkspaceNative]::FindMatch($script:window, '^view [0-9.]+-[0-9.]+ s')
    if ($text -and $text -match '^view ([0-9.]+)-') { return [double]::Parse($Matches[1], $inv) }
    return 0
}

function Sequence-Duration {
    $text = [ReaWorkspaceNative]::FindMatch($script:window, '^zoom [0-9.]+ px/s\s+\|')
    if ($text -and $text -match '\|\s+([0-9.]+) s\s+\|') { return [double]::Parse($Matches[1], $inv) }
    return 0
}

# Bounded polling: the answer to "did the click work" is the state it produced and how long it took,
# never how long the harness happened to sleep.
function Wait-Until([scriptblock]$condition, [int]$timeoutMs, [int]$intervalMs = 25) {
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    while ($watch.ElapsedMilliseconds -lt $timeoutMs) {
        if (& $condition) { return @{ Ok = $true; Ms = [Math]::Round($watch.Elapsed.TotalMilliseconds, 0) } }
        Start-Sleep -Milliseconds $intervalMs
    }

    return @{ Ok = $false; Ms = [Math]::Round($watch.Elapsed.TotalMilliseconds, 0) }
}

function Click-Button([IntPtr]$handle, [string]$what) {
    Assert-OnTop "click $what"
    [void][ReaWorkspaceNative]::PostMessage($handle, [ReaWorkspaceNative]::BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero)
}

# The canvas draws a 148 px gutter before time zero (TimelineCanvas.GutterWidth) and one pixel per
# pixels-per-second after it; the visible start comes from the status line because the view can scroll.
function Ruler-Point([double]$seconds) {
    $x = [int]($canvasRect.X + 148 + ($seconds - (View-Start)) * (Zoom))
    if ($x -lt ($canvasRect.X + 150) -or $x -gt ($canvasRect.X + $canvasRect.W - 4)) {
        Fail ("a click at {0} s would land at x={1}, outside the canvas {2}..{3}" -f $seconds, $x, ($canvasRect.X + 148), ($canvasRect.X + $canvasRect.W))
    }

    return @{ X = $x; Y = ($canvasRect.Y + 14) }
}

function Click-Ruler([double]$seconds) {
    $p = Ruler-Point $seconds
    Assert-OnTop ("seek to {0:0.000} s" -f $seconds)
    $r = Invoke-DtwClick -X $p.X -Y $p.Y -Button left
    if (-not $r.ok) { Fail ("the ruler click at x={0},y={1} failed: {2}" -f $p.X, $p.Y, $r.error) }
    return $p
}

function Monitor-Stats {
    $tmp = Join-Path $env:TEMP ('rea-monitor-' + [guid]::NewGuid().ToString('N') + '.png')
    Assert-OnTop 'monitor statistics'
    $crop = "{0},{1},{2},{3}" -f $band.X, $band.Y, $band.W, $band.H
    $shot = Save-DtwCapture -Out $tmp -Crop $crop -NoCursor
    if (-not $shot.ok) { Fail "monitor capture failed: $($shot.error)" }
    $bmp = [System.Drawing.Bitmap]::FromFile($tmp)
    try {
        $sum = 0.0; $sumSq = 0.0; $n = 0
        for ($y = 0; $y -lt $bmp.Height; $y += 3) {
            for ($x = 0; $x -lt $bmp.Width; $x += 3) {
                $p = $bmp.GetPixel($x, $y)
                $l = 0.299 * $p.R + 0.587 * $p.G + 0.114 * $p.B
                $sum += $l; $sumSq += $l * $l; $n++
            }
        }

        $mean = $sum / $n
        $variance = [Math]::Max(0.0, ($sumSq / $n) - ($mean * $mean))
        return [pscustomobject]@{ Mean = [Math]::Round($mean, 1); StdDev = [Math]::Round([Math]::Sqrt($variance), 1); Samples = $n }
    }
    finally {
        $bmp.Dispose()
        Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
    }
}

# Fit the whole sequence into the canvas before any ruler click.
$duration = Sequence-Duration
if ($fitHwnd -ne [IntPtr]::Zero) { Click-Button $fitHwnd 'Fit' }
Start-Sleep -Milliseconds 900
$inner = $canvasRect.W - 148
$tries = 0
while ((Zoom) -gt 0 -and ($inner / (Zoom)) -lt ($duration + 0.2) -and $tries -lt 24) {
    Click-Button $zoomOutHwnd 'zoom out'
    Start-Sleep -Milliseconds 250
    $tries++
}

Say ("sequence {0:0.000} s; view starts at {1:0.00} s, spans {2:0.00} s at {3:0.#} px/s" -f $duration, (View-Start), ($inner / [Math]::Max(1.0, (Zoom))), (Zoom))

# ------------------------------------------------------------------ seek near the end

$target = 5.2
Click-Ruler $target | Out-Null
$seek = Wait-Until { [Math]::Abs((Transport) - $target) -le 0.15 } 2000
$nearEnd = Transport
Add-Step 'E02' 'A seek near the end of the sequence lands where it was clicked' `
    ("transport {0:0.000} s after clicking 5.2 s, settled in {1} ms (one frame = 0.033 s)" -f $nearEnd, $seek.Ms) ($seek.Ok)

# ------------------------------------------------------------------ play to the end

Click-Button $playHwnd 'Play'
$started = Wait-Until { (Status) -like 'playing*' } 3000
$advance = Wait-Until { (Transport) -gt ($nearEnd + 0.15) } 3000
Add-Step 'E03' 'Playback starts from the seek position and the transport advances' `
    ("status '{0}' {1} ms after the click; transport {2:0.000} s and advancing after {3} ms" -f (Status), $started.Ms, (Transport), $advance.Ms) ($started.Ok -and $advance.Ok)

$budget = [int]((($duration - $nearEnd) * 1000) + 3000)
$ended = Wait-Until { (Status) -like 'paused at 00:00:06.000*' } $budget 50
$endStatus = Status
$endTransport = Transport
# The status formats the playhead as mm:ss.mmm below an hour (00:06.000), so the end is recognised by
# "paused at" plus a transport on the last frame, not by a hard-coded hh:mm:ss spelling.
$endNamed = ($endStatus -like 'paused at*') -and ($endStatus -like '*06.000*')
$endClose = ([Math]::Abs([double]$endTransport - 6.0) -le 0.05)
Add-Step 'E04' 'Playback runs to the end of the sequence and stops itself' `
    ("status '{0}' (named-end={1}) at transport {2:0.000} s (within-a-frame={3}), reached {4} ms after the run started from {5:0.000} s" -f $endStatus, $endNamed, $endTransport, $endClose, $ended.Ms, $nearEnd) `
    ($endNamed -and $endClose)

Add-Step 'E05' 'The end of the sequence is not reported as a rendering error' `
    ("status '{0}'" -f $endStatus) (-not ($endStatus -like '*outside the sequence*'))

$stats = Monitor-Stats
Add-Step 'E06' 'The monitor still shows a picture at the end, not a blank frame' `
    ("luminance mean {0}, standard deviation {1} over {2} sampled pixels" -f $stats.Mean, $stats.StdDev, $stats.Samples) ($stats.StdDev -gt 5.0)

Shot 'm4-06-end-of-sequence.png' | Out-Null

# ------------------------------------------------------------------ replay from the end

Click-Button $playHwnd 'Play from the end'
$replayed = Wait-Until { $t = (Transport); $t -ge 0 -and $t -lt 1.6 } 2500
$replayTransport = Transport
Add-Step 'E07' 'Play from the end starts the sequence again rather than staying parked' `
    ("transport {0:0.000} s {1} ms after Play (was 6.000 s); status '{2}'" -f $replayTransport, $replayed.Ms, (Status)) ($replayed.Ok)

# ------------------------------------------------------------------ pause and seek while playing

Start-Sleep -Milliseconds 400
$atPause = Transport
Click-Button $playHwnd 'Pause'
$paused = Wait-Until { (Status) -like 'paused at*' } 3000
Start-Sleep -Milliseconds 400
$frozenA = Transport
Start-Sleep -Milliseconds 500
$frozenB = Transport
Add-Step 'E08' 'Pause during two-layer playback stops the transport' `
    ("status '{0}' {1} ms after the click; transport {2:0.000} s then {3:0.000} s 500 ms later (was {4:0.000} s when clicked)" -f (Status), $paused.Ms, $frozenA, $frozenB, $atPause) `
    ($paused.Ok -and ([Math]::Abs($frozenB - $frozenA) -le 0.05))

Click-Button $playHwnd 'Play again'
[void](Wait-Until { (Status) -like 'playing*' } 3000)
Start-Sleep -Milliseconds 400
$beforeSeek = Transport
# Forward, and far enough that playback could not reach it on its own inside the poll budget: a seek
# that silently did nothing would otherwise look like a pass because the transport had advanced anyway.
$seekPoint = 4.5
Click-Ruler $seekPoint | Out-Null
$seeked = Wait-Until { (Transport) -ge ($seekPoint - 0.15) } 2000 20
$afterSeek = Transport
$seekStatus = Status
# The workspace stops playback when the timeline moves the playhead (WorkspaceForm.WireEvents) - the
# same behaviour Premiere and Resolve have for a ruler click - so the check is that the run stops and
# the playhead lands where it was clicked, not that the picture keeps rolling.
Add-Step 'E09' 'A ruler click during playback parks the playhead where it was clicked' `
    ("transport {0:0.000} s -> {1:0.000} s for a click at {2:0.000} s, reached in {3} ms; status '{4}'" -f $beforeSeek, $afterSeek, $seekPoint, $seeked.Ms, $seekStatus) `
    ($seeked.Ok -and ($afterSeek -lt ($seekPoint + 0.6)) -and ($seekStatus -like 'paused at*'))

# ------------------------------------------------------------------ timeline navigation while playing

# Playback is running again from the seek, and the zoom buttons are exercised while it runs: this is
# the navigation a user does during playback, and it has to answer without stopping the picture.
Click-Button $playHwnd 'Play from the seek'
[void](Wait-Until { (Status) -like 'playing*' } 3000)
$zoomBefore = Zoom
Click-Button $zoomInHwnd 'zoom in'
$zoomedIn = Wait-Until { (Zoom) -gt $zoomBefore } 2500
$zoomAfter = Zoom
Click-Button $zoomOutHwnd 'zoom out'
$zoomedOut = Wait-Until { (Zoom) -lt $zoomAfter } 2500
$zoomBack = Zoom
$navStatus = Status
Add-Step 'E10' 'Zoom controls respond while two layers are playing' `
    ("zoom {0} -> {1} in {2} ms -> {3} in {4} ms px/s; status '{5}'" -f $zoomBefore, $zoomAfter, $zoomedIn.Ms, $zoomBack, $zoomedOut.Ms, $navStatus) `
    ($zoomedIn.Ok -and $zoomedOut.Ok -and ($navStatus -like 'playing*'))

Shot 'm4-07-playing-navigated.png' | Out-Null

# ------------------------------------------------------------------ stop, close and clean up

# The 6 s fixture runs out during the checks above, so playback is started again before the cleanup is
# measured: "no decoder is left behind" only means something if one was running when the window closed.
if (-not ((Status) -like 'playing*')) {
    Click-Button $playHwnd 'Play before closing'
    [void](Wait-Until { (Status) -like 'playing*' } 3000)
}

$ffmpegWhilePlaying = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($script:appPid)" -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -eq 'ffmpeg.exe' }).Count
$wasPlaying = (Status) -like 'playing*'
if ($wasPlaying) {
    Click-Button $playHwnd 'Pause before closing'
    [void](Wait-Until { (Status) -like 'paused at*' } 3000)
}

$closeAt = [System.Diagnostics.Stopwatch]::StartNew()
Close-DtwWindow -Hwnd $script:hwnd | Out-Null
$exited = Wait-Until { @(Get-Process -Id $script:appPid -ErrorAction SilentlyContinue).Count -eq 0 } 5000
$alive = @(Get-Process -Id $script:appPid -ErrorAction SilentlyContinue).Count
if ($alive -gt 0) { Stop-Process -Id $script:appPid -Force -ErrorAction SilentlyContinue }
$ffmpegAfter = @(Get-Process ffmpeg -ErrorAction SilentlyContinue).Count
Add-Step 'E11' 'Closing the window takes the decoder and the audio device with it' `
    ("was playing: {0}; decoders owned by the app then: {1}; app exited in {2} ms: {3}; ffmpeg processes after close: {4}" -f $wasPlaying, $ffmpegWhilePlaying, $exited.Ms, $exited.Ok, $ffmpegAfter) `
    ($wasPlaying -and ($ffmpegWhilePlaying -ge 1) -and $exited.Ok -and ($ffmpegAfter -eq 0))

# ------------------------------------------------------------------ report

$passed = @($script:steps | Where-Object { $_.pass }).Count
$failed = @($script:steps | Where-Object { -not $_.pass }).Count
$report = [pscustomobject]@{
    mission    = 'mission004a-gui-checks'
    run_id     = $script:runId
    started_at = $script:startedAt
    measured   = (Get-Date).ToString('o')
    executable = $exe
    project    = $project
    # The window these captures came from, and the binary it was built from: a screenshot is only
    # evidence for the build it was taken of.
    window     = [pscustomobject]@{ pid = $script:appPid; hwnd = $script:hwnd }
    assembly   = [pscustomobject]@{
        exe_sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash.ToLowerInvariant()
        dll_sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $dll).Hash.ToLowerInvariant()
        exe_built  = (Get-Item -LiteralPath $exe).LastWriteTime.ToString('o')
    }
    screenshots = $script:shots
    result     = if ($failed -eq 0) { 'PASS' } else { 'FAIL' }
    passed     = $passed
    failed     = $failed
    checks     = $script:steps
    status_dump_on_failure = if ($failed -gt 0) { ([ReaWorkspaceNative]::Dump($script:window)) } else { $null }
}
$reportPath = Join-Path $reportDir 'gui-checks.json'
$report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $reportPath -Encoding UTF8

Say ''
Say ("result : {0}" -f $report.result)
Say ("checks : {0} passed, {1} failed" -f $passed, $failed)
Say ("report : {0}" -f $reportPath)
if ($failed -ne 0) { exit 1 }
