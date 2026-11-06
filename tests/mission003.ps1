# mission003.ps1 - Mission 003 acceptance, driven through the real window.
#
#   build -> desktop-control health check -> launch the layered fixture
#         -> composite check (the portrait's side margins must show the lower track)
#         -> zoom in, scroll, drag a clip while scrolled
#         -> play with audio (the status line reports frames per second)
#         -> seek into the overlap, resize to 1200x740, re-check the layout
#         -> responsiveness while frames decode, memory and CPU sampling
#
# Everything below happens through Windows SendInput and UI Automation (tools\DesktopTools.psm1),
# captured with Desktop Duplication. The pixel checks read the captured window, not the application's
# own logs, so a picture that is wrong cannot pass by reporting that it is right.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tests\mission003.ps1 [-SkipBuild]
param(
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$inv = [System.Globalization.CultureInfo]::InvariantCulture
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $root 'tools\DesktopTools.psm1') -Force

$exe = Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$project = Join-Path $root 'samples\milestone3\layered.reatl'
$shots = Join-Path $root 'docs\workspace'
$reportPath = Join-Path $root 'reports\mission003.json'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logPath = Join-Path $root ('logs\mission003-' + $stamp + '.log')
$TITLE = 'REA Video Trim - Workspace'

foreach ($d in @($shots, (Split-Path -Parent $reportPath), (Split-Path -Parent $logPath))) {
    New-Item -ItemType Directory -Force -Path $d | Out-Null
}

$script:clock = [System.Diagnostics.Stopwatch]::StartNew()
$script:hwnd = ''
$script:notes = New-Object System.Collections.Generic.List[string]
$script:checks = New-Object System.Collections.Generic.List[object]

function Say([string]$text) {
    Write-Host $text
    $script:notes.Add($text)
    Add-Content -LiteralPath $logPath -Value $text
}

function Fail([string]$message) { throw "FAILED: $message" }

function Add-Check {
    param([string]$Id, [string]$Description, [string]$Expected, [string]$Actual, [bool]$Pass)
    $mark = if ($Pass) { 'PASS' } else { 'FAIL' }
    $script:checks.Add([pscustomobject]@{ Id = $Id; Description = $Description; Expected = $Expected; Actual = $Actual; Pass = $Pass })
    Say ("[{0}] {1}  {2}" -f $mark, $Id, $Description)
    Say ("        expected: {0}" -f $Expected)
    Say ("        actual  : {0}" -f $Actual)
}

function Step([string]$name, [scriptblock]$body) {
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    Say ''
    Say ("=== {0} ===" -f $name)
    try {
        & $body
        $watch.Stop()
        Say ("--- {0}: PASS ({1:0.0} s)" -f $name, $watch.Elapsed.TotalSeconds)
        return [pscustomobject]@{ Step = $name; Passed = $true; Seconds = [Math]::Round($watch.Elapsed.TotalSeconds, 1); Error = '' }
    }
    catch {
        $watch.Stop()
        Say ("--- {0}: FAIL ({1:0.0} s): {2}" -f $name, $watch.Elapsed.TotalSeconds, $_.Exception.Message)
        return [pscustomobject]@{ Step = $name; Passed = $false; Seconds = [Math]::Round($watch.Elapsed.TotalSeconds, 1); Error = $_.Exception.Message }
    }
}

$results = New-Object System.Collections.Generic.List[object]

# ------------------------------------------------------------------ window helpers

function Controls {
    # Attached by handle once the window is found: a title search re-walks every top-level window on
    # each call, which cost ~6 s per read against this window (~0.7 s by handle).
    $r = if ($script:hwnd) { Get-DtwControls -Hwnd $script:hwnd } else { Get-DtwControls -Title $TITLE }
    if (-not $r.ok) { $r = Get-DtwControls -Title $TITLE }
    if (-not $r.ok) { Fail "UI Automation could not read the workspace ($($r.error))" }
    return $r.controls
}

function Control([string]$name) {
    for ($attempt = 0; $attempt -lt 5; $attempt++) {
        $all = Controls
        $c = $all | Where-Object { $_.name -eq $name } | Select-Object -First 1
        if (-not $c) { $c = $all | Where-Object { $_.name -like $name } | Select-Object -First 1 }
        if ($c) { return $c }
        Start-Sleep -Milliseconds 350
    }

    Fail "no '$name' control"
}

function Rect {
    $r = (Get-DtwWindow -Pid $script:appPid).target_rect -split '[ ,x]+'
    return @{ X = [int]$r[0]; Y = [int]$r[1]; W = [int]$r[2]; H = [int]$r[3] }
}

function Focus-Target([int]$x, [int]$y, [string]$what) {
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        Step-DtwActivate -Title $TITLE | Out-Null
        $at = Get-DtwWindowAt -X $x -Y $y
        if ($at.root_pid -eq $script:appPid) { return }
        Start-Sleep -Milliseconds 400
    }

    Fail ("{0}: the workspace is not the window under {1},{2}" -f $what, $x, $y)
}

function Click-Control([string]$name) {
    $c = Control $name
    $p = $c.center -split ','
    $x = [int]$p[0]
    $y = [int]$p[1]
    Focus-Target $x $y "'$name'"
    $r = Invoke-DtwClick -X $x -Y $y -Button left
    if (-not $r.ok) { Fail "click on '$name': $($r.error)" }
    Say ("clicked '{0}' at {1},{2}" -f $name, $x, $y)
}

function Click-Point([int]$x, [int]$y, [string]$what) {
    Focus-Target $x $y $what
    $r = Invoke-DtwClick -X $x -Y $y -Button left
    if (-not $r.ok) { Fail "click at $x,$y ($what): $($r.error)" }
    Say ("clicked {0} at {1},{2}" -f $what, $x, $y)
}

function Drag([int]$x1, [int]$y1, [int]$x2, [int]$y2, [string]$what) {
    Focus-Target $x1 $y1 $what
    $r = Invoke-DtwDrag -From "$x1,$y1" -To "$x2,$y2" -Button left -Steps 12
    if (-not $r.ok) { Fail "drag $what failed: $($r.error)" }
    Say ("dragged {0}: {1},{2} -> {3},{4}" -f $what, $x1, $y1, $x2, $y2)
}

function Capture-Window([string]$name) {
    $r = Rect
    # The crop is of the screen at the window's rectangle, so it photographs whatever is on top there.
    # Raise the editor and verify it owns the centre of that rectangle before saving the shot.
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        Step-DtwActivate -Title $TITLE | Out-Null
        $at = Get-DtwWindowAt -X ($r.X + [int]($r.W / 2)) -Y ($r.Y + [int]($r.H / 2))
        if ($at.root_pid -eq $script:appPid) { break }
        Start-Sleep -Milliseconds 500
    }

    if ($at.root_pid -ne $script:appPid) {
        Fail ("capture {0}: refusing to save a picture of another window (centre is pid {1})" -f $name, $at.root_pid)
    }

    $path = Join-Path $shots $name
    $shot = Save-DtwCapture -Out $path -Crop ("{0},{1},{2},{3}" -f $r.X, $r.Y, $r.W, $r.H)
    if (-not $shot.ok) { Fail "capture failed: $($shot.error)" }
    return $path
}

function Status-Text {
    $labels = (Controls) | Where-Object { $_.type -eq 'Text' }
    $line = $labels | Where-Object { $_.name -match 'view [0-9.]+-' -or $_.name -match 'zoom \d+ px/s' } | Select-Object -First 1
    if ($line) { return $line.name }
    return ''
}

function Status-Message {
    # The status bar's message is a Text control that is neither the detail line nor a caption; the
    # message is what 'playing', 'paused at', '... applied' and error text read from.
    $labels = (Controls) | Where-Object { $_.type -eq 'Text' }
    foreach ($l in $labels) {
        if ($l.name -match '^(playing|paused at|Move clip|Fit|opened|new project|preparing|audio)') { return $l.name }
    }

    return ''
}

function Undo-Depth {
    $c = (Controls) | Where-Object { $_.name -match '^undo \d+ ' } | Select-Object -First 1
    if ($c -and $c.name -match '^undo (\d+)') { return [int]$Matches[1] }
    return -1
}

function Zoom-Pps {
    $c = (Controls) | Where-Object { $_.name -match '^zoom ([0-9.]+) px/s' } | Select-Object -First 1
    if ($c -and $c.name -match 'zoom ([0-9.]+) px/s') { return [double]::Parse($Matches[1], $inv) }
    return 0
}

function View-Range {
    $c = (Controls) | Where-Object { $_.name -match 'view ([0-9.]+)-([0-9.]+) s' } | Select-Object -First 1
    if ($c -and $c.name -match 'view ([0-9.]+)-([0-9.]+) s') {
        return @{ Start = [double]::Parse($Matches[1], $inv); End = [double]::Parse($Matches[2], $inv) }
    }

    return $null
}

function Timecode-Seconds {
    # The transport label is "HH:MM:SS:FF / HH:MM:SS:FF" (PreviewMonitor.Timecode). -1 means the label
    # could not be read at all, so a caller can tell 'at zero' from 'not measured'. The frame field
    # counts at 30 fps, which is this fixture's canvas rate: one frame is 33 ms, far inside the seek
    # tolerance below.
    $c = (Controls) | Where-Object { $_.name -match '^\d\d:\d\d:\d\d:\d\d / ' } | Select-Object -First 1
    if (-not $c) { return -1 }
    if ($c.name -match '^(\d+):(\d\d):(\d\d):(\d\d)') {
        return [int]$Matches[1] * 3600 + [int]$Matches[2] * 60 + [int]$Matches[3] + [int]$Matches[4] / 30.0
    }

    return -1
}

# The canvas rectangle, read from UI Automation rather than inferred from the window: the pane puts a
# toolbar strip above the canvas and a scrollbar below it, so the canvas origin is not the window
# origin. The canvas name is set by TimelineCanvas for exactly this reason.
function Canvas-Rect {
    $c = Control 'TIMELINE CANVAS'
    if (-not $c) { Fail 'the timeline canvas is not exposed through UI Automation' }
    $p = $c.rect -split '[ ,x]+'
    return @{ X = [int]$p[0]; Y = [int]$p[1]; W = [int]$p[2]; H = [int]$p[3] }
}

# The x of a timeline position: the canvas draws a 148 px gutter before time zero
# (TimelineCanvas.GutterWidth) and one pixel per pixels-per-second after it.
function Timeline-X([double]$seconds, [double]$scroll) {
    $c = Canvas-Rect
    return [int]($c.X + 148 + ($seconds - $scroll) * (Zoom-Pps))
}

# The ruler is the top 28 px of the canvas (TimelineCanvas.RulerHeight) and a click there scrubs, so
# its middle is 14 px below the canvas' top edge.
function Ruler-Y {
    return (Canvas-Rect).Y + 14
}

# Clicks the ruler at a timeline position and proves the playhead moved there. A seek that silently
# misses leaves the monitor showing a different frame, which then looks like a compositing defect.
function Seek-To([double]$seconds, [string]$what) {
    # A zoomed-in view may not contain the position at all - after playback the view follows the
    # playhead back to the start - so the position is brought on screen first instead of clicking at
    # a coordinate that has no ruler under it.
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        $view = View-Range
        if (-not $view) { Fail "${what}: the status line did not report a view range" }
        $canvas = Canvas-Rect
        $pps = Zoom-Pps
        $x = [int]($canvas.X + 148 + ($seconds - $view.Start) * $pps)
        if ($x -lt $canvas.X + 148 -or $x -gt $canvas.X + $canvas.W - 12) {
            Say ("{0}: {1:0.000} s is off screen (view {2:0.00}-{3:0.00} s); fitting the sequence first" -f $what, $seconds, $view.Start, $view.End)
            Click-Control 'Fit'
            Start-Sleep -Milliseconds 600
            continue
        }

        Click-Point $x (Ruler-Y) $what
        Start-Sleep -Milliseconds 900

        $at = Timecode-Seconds
        if ($at -lt 0) { Fail "${what}: could not read the playhead timecode" }
        if ([Math]::Abs($at - $seconds) -gt 0.4) {
            Fail ("{0}: the playhead is at {1:0.000} s, not {2:0.000} s - the click missed the ruler" -f $what, $at, $seconds)
        }

        Say ("seeked to {0:0.000} s (playhead reads {1:0.000} s)" -f $seconds, $at)
        return
    }

    Fail "${what}: could not bring $seconds s on screen"
}

# Scans the captured window for the composite: a horizontal band where the blue clip is visible, then
# the green portrait, then blue again. That pattern cannot appear unless the lower track shows through
# the portrait's transparent side margins.
function Test-Composite {
    param([string]$Path)

    $bmp = [System.Drawing.Bitmap]::FromFile($Path)
    try {
        $best = $null
        $startY = [int]($bmp.Height * 0.18)
        $endY = [int]($bmp.Height * 0.55)
        for ($y = $startY; $y -lt $endY; $y += 6) {
            $pattern = @()
            $lastKind = ''
            $blueCount = 0
            $greenCount = 0
            $minX = [int]($bmp.Width * 0.22)
            $maxX = [int]($bmp.Width * 0.80)
            for ($x = $minX; $x -lt $maxX; $x += 3) {
                $c = $bmp.GetPixel($x, $y)
                $kind = if ($c.B -gt 140 -and $c.R -lt 90 -and $c.G -lt 90) { 'blue' }
                        elseif ($c.G -gt 60 -and $c.R -lt 90 -and $c.B -lt 90) { 'green' }
                        else { 'other' }
                if ($kind -ne $lastKind) {
                    $pattern += $kind
                    $lastKind = $kind
                }

                if ($kind -eq 'blue') { $blueCount++ }
                if ($kind -eq 'green') { $greenCount++ }
            }

            $joined = $pattern -join ','
            if ($blueCount -gt 10 -and $greenCount -gt 10 -and $joined -match 'blue,green,blue') {
                $best = [pscustomobject]@{ Row = $y; Blue = $blueCount; Green = $greenCount; Pattern = $joined }
                break
            }
        }

        return $best
    }
    finally {
        $bmp.Dispose()
    }
}

# ------------------------------------------------------------------ build

Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600

if (-not $SkipBuild) {
    $results.Add((Step 'build (release)' {
        Push-Location $root
        try {
            $out = & dotnet build 'src\ReaVideoTrim\ReaVideoTrim.csproj' -c Release --nologo 2>&1
            $out | ForEach-Object { Say $_ }
            if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }
        }
        finally { Pop-Location }
        if (-not (Test-Path $exe)) { throw "no executable at $exe after the build" }
        Say ("executable: {0} ({1:yyyy-MM-dd HH:mm:ss})" -f $exe, (Get-Item $exe).LastWriteTime)
    }))
}

if (-not (Test-Path $exe)) { throw "build the application first: $exe is missing" }
if (-not (Test-Path $project)) { throw "missing fixture: $project" }

# Every check below reads the application through the interactive desktop. On a locked workstation
# injected input lands on the lock screen, so stop here with the environment named rather than
# reporting a pile of input failures that are not the application's fault.
$state = Get-DtwWorkstationState
if ($state.locked) {
    Say ('BLOCKED: ' + $state.reason)
    Say 'Unlock the workstation and run this script again; nothing was launched and nothing changed.'
    exit 2
}

# ------------------------------------------------------------------ desktop toolchain

$results.Add((Step 'desktop-control health check' {
    $health = Join-Path $root 'tools\Test-DesktopControlHealth.ps1'
    $out = & powershell -NoProfile -ExecutionPolicy Bypass -File $health 2>&1
    $out | ForEach-Object { Say $_ }
    if ($LASTEXITCODE -ne 0) { throw "the desktop-control health check failed (exit $LASTEXITCODE)" }
}))

# ------------------------------------------------------------------ launch

$results.Add((Step 'launch the workspace on the layered fixture' {
    $launch = Start-DtwApp -Path $exe -AppArguments @('--workspace', $project) -TimeoutMs 40000
    if (-not $launch.ok) { Fail "launch failed: $($launch.error)" }
    $script:appPid = $launch.launched_pid
    $script:hwnd = $launch.target_hwnd
    Say ("launched pid {0}, window 0x{1:x}" -f $script:appPid, $script:hwnd)

    # The project opens at the start; seek into the overlap (7 s) so the monitor has two layers.
    Start-Sleep -Seconds 3
    Step-DtwActivate -Title $TITLE | Out-Null
    $r = Rect
    Say ("window {0},{1} {2}x{3}" -f $r.X, $r.Y, $r.W, $r.H)
    if ($r.W -lt 900) { Fail "the workspace opened at only $($r.W) px wide" }
}))

# ------------------------------------------------------------------ composite

$results.Add((Step 'the monitor composites both layers' {
    # Seek to 7 s through the timeline: the ruler click is the user's own gesture.
    $status = Status-Text
    Say ("status detail: {0}" -f $status)
    Say ("zoom {0:0} px/s" -f (Zoom-Pps))
    # The V2 overlay runs from 6.236 s and the blue clip sits under it, so 7 s is the position where
    # the lower track has to show through the portrait's side margins.
    Seek-To 7.0 'ruler at 7 s'

    $shot = Capture-Window 'm3-01-composite.png'
    $composite = Test-Composite -Path $shot
    $overlay = (Controls) | Where-Object { $_.name -match 'seqC' } | Select-Object -First 1
    Add-Check -Id 'M301' -Description 'The portrait overlay shows the lower track in its side margins' `
        -Expected 'a blue, green, blue band in the monitor of the captured window' `
        -Actual $(if ($composite) { "row {0}: {1} blue / {2} green samples ({3})" -f $composite.Row, $composite.Blue, $composite.Green, $composite.Pattern } else { 'no blue-green-blue band found' }) `
        -Pass ($null -ne $composite)
    if (-not $composite) { Fail "the monitor never showed both layers; captured $shot" }
    Say ("overlay text: {0}" -f $(if ($overlay) { $overlay.name } else { 'not read' }))
}))

# ------------------------------------------------------------------ zoom + scroll

$results.Add((Step 'zoom in, scroll, and edit a clip while scrolled' {
    $before = Zoom-Pps
    Click-Control '+'
    Start-Sleep -Milliseconds 400
    Click-Control '+'
    Start-Sleep -Milliseconds 700
    $after = Zoom-Pps
    Add-Check -Id 'M302' -Description 'The zoom-in control increases the timeline scale' `
        -Expected 'pixels per second increase after two zoom-in clicks' `
        -Actual ("{0:0} px/s -> {1:0} px/s" -f $before, $after) `
        -Pass ($after -gt $before * 1.5)

    $viewBefore = View-Range
    Say ("view before scrolling: {0:0.00}-{1:0.00} s" -f $viewBefore.Start, $viewBefore.End)

    # Drag the scrollbar's thumb right: a real click on the scroll control, not a UIA value write.
    $r = Rect
    $scrollCentre = (Controls) | Where-Object {
        if ($_.type -ne 'ScrollBar') { return $false }
        $parts = $_.rect -split '[, x]+' | Where-Object { $_ -ne '' }
        $parts.Count -ge 4 -and [int]$parts[2] -gt [int]$parts[3]
    } | Select-Object -First 1
    if (-not $scrollCentre) { Fail 'no scrollbar control in the workspace' }
    $p = $scrollCentre.center -split ','
    $sx = [int]$p[0]
    $sy = [int]$p[1]
    Say ("scrollbar control at {0},{1} ({2})" -f $sx, $sy, $scrollCentre.type)
    Click-Point ([int]($r.X + $r.W - 60)) $sy 'timeline scrollbar page right'
    Start-Sleep -Milliseconds 700
    $viewAfter = View-Range
    Add-Check -Id 'M303' -Description 'The timeline scrollbar moves the view along the sequence' `
        -Expected 'the visible range starts later after scrolling right' `
        -Actual ("{0:0.00}-{1:0.00} s -> {2:0.00}-{3:0.00} s" -f $viewBefore.Start, $viewBefore.End, $viewAfter.Start, $viewAfter.End) `
        -Pass ($viewAfter.Start -gt $viewBefore.Start + 0.05)

    $scrollShot = Capture-Window 'm3-02-scrolled.png'

    # Edit at this zoom: find a clip body in the timeline band and drag it right by 60 px.
    $bmp = [System.Drawing.Bitmap]::FromFile($scrollShot)
    try {
        $hit = $null
        $startY = [int]($bmp.Height * 0.72)
        for ($y = $startY; $y -lt [int]($bmp.Height * 0.95); $y += 4) {
            for ($x = [int]($bmp.Width * 0.30); $x -lt [int]($bmp.Width * 0.85); $x += 8) {
                $c = $bmp.GetPixel($x, $y)
                if ($c.B -gt 90 -and $c.B -gt $c.R + 25 -and $c.G -gt 60) { $hit = @($x, $y); break }
            }

            if ($hit) { break }
        }
    }
    finally {
        $bmp.Dispose()
    }

    if (-not $hit) { Fail 'no clip was visible in the scrolled timeline' }
    Say ("clip body found at {0},{1} in the captured window" -f $hit[0], $hit[1])

    $undoBefore = (Controls) | Where-Object { $_.name -match '^undo \d+' } | Select-Object -First 1
    Drag ($r.X + $hit[0]) ($r.Y + $hit[1]) ($r.X + $hit[0] + 70) ($r.Y + $hit[1]) 'clip in the scrolled view'
    Start-Sleep -Milliseconds 900

    $undoAfter = (Controls) | Where-Object { $_.name -match '^undo \d+' } | Select-Object -First 1
    $depthBefore = if ($undoBefore -and $undoBefore.name -match 'undo (\d+)') { [int]$Matches[1] } else { -1 }
    $depthAfter = if ($undoAfter -and $undoAfter.name -match 'undo (\d+)') { [int]$Matches[1] } else { -1 }
    Capture-Window 'm3-03-drag-scrolled.png' | Out-Null
    Add-Check -Id 'M304' -Description 'A clip can be dragged while the timeline is scrolled and zoomed' `
        -Expected 'the undo depth increases by one (the drag was accepted as an edit)' `
        -Actual ("undo {0} -> {1}" -f $depthBefore, $depthAfter) `
        -Pass ($depthAfter -eq $depthBefore + 1)
}))

# ------------------------------------------------------------------ playback with audio

$results.Add((Step 'playback with audio, measured' {
    # '|<' is the transport's go-to-start button; the test used to look for '<<', which this toolbar
    # has never had.
    Click-Control '|<'
    Start-Sleep -Milliseconds 500
    $atStart = Timecode-Seconds
    if ($atStart -lt 0 -or $atStart -gt 0.2) { Fail ("'|<' did not go to the start: playhead at {0} s" -f $atStart) }
    Say ("playhead after '|<': {0:0.000} s" -f $atStart)
    Click-Control 'Play'
    Start-Sleep -Milliseconds 3200
    $playingStatus = Status-Message
    $playingShot = Capture-Window 'm3-04-playing.png'
    Click-Control 'Pause'
    # The pause summary is written when the playback loop stops, which can happen after the click (and
    # the click's own UI Automation lookup) has returned, so poll for it rather than assume one sleep
    # is long enough - a fixed sleep made this check pass or fail depending on how busy the machine was.
    $pausedStatus = ''
    $deadline = (Get-Date).AddSeconds(8)
    while ((Get-Date) -lt $deadline) {
        $pausedStatus = Status-Message
        if ($pausedStatus -match '^paused at') { break }
        Start-Sleep -Milliseconds 250
    }

    Say ("status while playing: {0}" -f $playingStatus)
    Say ("status after pause : {0}" -f $pausedStatus)

    $fps = 0.0
    $frames = 0
    if ($pausedStatus -match '(\d+) frames in ([0-9.]+) s \(([0-9.]+) fps\)') {
        $frames = [int]$Matches[1]
        $fps = [double]::Parse($Matches[3], $inv)
    }

    Add-Check -Id 'M305' -Description 'Playback reports the frames it displayed and the audio that went with them' `
        -Expected 'a paused status with a frame count, a rate and audio prepared' `
        -Actual ("{0}" -f $pausedStatus) `
        -Pass ($frames -gt 0 -and $pausedStatus -match 'audio')
}))

# ------------------------------------------------------------------ resize

$results.Add((Step 'resize to 1200x740 and re-check the layout' {
    $r = Rect
    $fromX = $r.X + $r.W - 3
    $fromY = $r.Y + $r.H - 3
    $toX = $r.X + 1200 - 3
    $toY = $r.Y + 740 - 3
    Drag $fromX $fromY $toX $toY 'window corner to 1200x740'
    Start-Sleep -Milliseconds 1200

    $small = Rect
    Say ("window is now {0}x{1}" -f $small.W, $small.H)
    # The 1100-DIP workspace minimum is 1370 physical pixels at this desktop's 125% scaling.
    if ($small.W -gt 1410 -or $small.W -lt 1340) { Fail "the resize produced $($small.W) px wide, not the 125%-scaled minimum" }

    # The navigation step above moved the V2 overlay along the timeline with the mouse, so the document
    # is no longer the fixture this check was written against: at 7 s the portrait had been dragged
    # past. Undo restores it (and re-verifies that undo works) so the composite is read on the fixture,
    # which is what 'the composite still renders at 1200x740' means.
    $undoBefore = Undo-Depth
    # The visual refresh added an arrow glyph before the accessible button name (for example,
    # "↶ Undo"); retain support for the legacy label while locating the command by suffix.
    Click-Control '*Undo'
    $deadline = (Get-Date).AddSeconds(6)
    while ((Get-Date) -lt $deadline -and (Undo-Depth) -ge $undoBefore) { Start-Sleep -Milliseconds 200 }
    Say ("undo depth before the small-window check: {0} -> {1}" -f $undoBefore, (Undo-Depth))
    if ((Undo-Depth) -ge $undoBefore) { Fail 'undo did not take the dragged overlay back to the fixture' }

    Seek-To 7.0 'ruler at 7 s in the small window'
    $shot = Capture-Window 'm3-05-small.png'
    $need = @('MEDIA LIBRARY', 'PROGRAM MONITOR', 'INSPECTOR', 'Play', 'Playhead')
    $all = Controls
    $missing = @($need | Where-Object { $name = $_; -not ($all | Where-Object { $_.name -like "*$name*" }) })
    Add-Check -Id 'M306' -Description 'Every panel and navigation control survives the smallest window' `
        -Expected ("all of: {0}" -f ($need -join ', ')) `
        -Actual $(if ($missing.Count -eq 0) { 'all present' } else { 'missing: ' + ($missing -join ', ') }) `
        -Pass ($missing.Count -eq 0)

    $composite = Test-Composite -Path $shot
    Add-Check -Id 'M307' -Description 'The composite still renders in the small window' `
        -Expected 'blue, green, blue band present at 1200x740' `
        -Actual $(if ($composite) { "row {0}: {1} blue / {2} green samples" -f $composite.Row, $composite.Blue, $composite.Green } else { 'no composite found' }) `
        -Pass ($null -ne $composite)
}))

# ------------------------------------------------------------------ responsiveness

$results.Add((Step 'the window stays responsive while frames decode' {
    Click-Control 'Play'
    Start-Sleep -Milliseconds 600

    # State the precondition rather than discovering it later: this step measures a command while the
    # monitor decodes, so playback has to be running before the clock starts.
    if (-not ((Controls) | Where-Object { $_.name -eq 'Pause' })) {
        Fail ("playback did not start, so nothing is decoding: '" + (Status-Message) + "'")
    }
    Say ("playing: '{0}'" -f (Status-Message))

    # The zoom label is watched by a separate process that reads one control every 25 ms, so the figure
    # below is the application's answer time and not the cost of asking. The earlier version re-read
    # every control in the window per sample (~0.7 s each, ~6 s by name), which reported a 12-18 s
    # "stall" that was entirely the instrument.
    $before = Zoom-Pps
    $watch = Start-DtwControlWatch -Hwnd $script:hwnd -NamePrefix 'zoom' -TimeoutMs 8000 -IntervalMs 25
    if (-not $watch.ok) { Fail "could not arm the responsiveness watch: $($watch.error)" }
    Say ("watch armed at {0:HH:mm:ss.fff} UTC" -f $watch.started_at)

    # The button's position and the hit-test are resolved before the clock starts: both are probe work
    # (finding a control costs a UI Automation walk), and charging them to the application is what
    # inflated this figure in the first place. What is timed is the injection and the answer to it.
    # Zoom in rather than Fit: the view is already fitted by the time this step runs, so a Fit click
    # would be a no-op and the watch would have nothing to see. Zooming in always changes the label.
    $command = Control '+'
    $p = $command.center -split ','
    $at = Get-DtwWindowAt -X ([int]$p[0]) -Y ([int]$p[1])
    if ($at.root_pid -ne $script:appPid) { Fail "the zoom control is not under the workspace at $($command.center)" }
    Say ("zoom-in control at {0} (window under the point: {1})" -f $command.center, $at.root_class)

    $sentUtc = [DateTime]::UtcNow
    $click = Invoke-DtwClick -X ([int]$p[0]) -Y ([int]$p[1]) -Button left
    $clickedUtc = [DateTime]::UtcNow
    if (-not $click.ok) { Fail "clicking Fit failed: $($click.error)" }
    $result = Wait-DtwControlWatch -Watch $watch

    # The watch's own verdict is reported before the transport is touched. The layered fixture is
    # 12.236 s long and this step seeks to 7 s, so playback can reach the end while a watch with an
    # 8 s timeout is still waiting - and then there is no 'Pause' control left to find. Reading the
    # transport first turned that into "no 'Pause' control", which said nothing about the measurement.
    Say ("watch: changed={0} samples={1} '{2}' -> '{3}' {4}" -f $result.changed, $result.samples, $result.first_value, $result.last_value, $result.error)
    if (-not $result.changed) { Fail ('the zoom label never changed after the zoom-in command: ' + $result.error) }

    if ((Controls) | Where-Object { $_.name -eq 'Pause' }) {
        Click-Control 'Pause'
    }
    else {
        Say ("playback had already reached the end of the sequence: '{0}'" -f (Status-Message))
    }
    $changedAt = ($result.changed_at - $sentUtc).TotalMilliseconds
    $clickOverhead = ($clickedUtc - $sentUtc).TotalMilliseconds
    $after = Zoom-Pps
    Say ("zoom label: '{0}' -> '{1}'  ({2} samples every {3} ms)" -f $result.first_value, $result.last_value, $result.samples, $result.interval_ms)
    Say ("zoom-in command: injection took {0:0} ms; the label changed {1:0} ms after the click was sent" -f $clickOverhead, $changedAt)
    Add-Check -Id 'M308' -Description 'A toolbar command is handled while the monitor is decoding frames' `
        -Expected 'the zoom-in command changes the zoom within 1500 ms of the injected click, during playback' `
        -Actual ("zoom {0:0} -> {1:0} px/s, label changed {2:0} ms after the click was sent (injection itself took {3:0} ms of that)" -f $before, $after, $changedAt, $clickOverhead) `
        -Pass ($changedAt -lt 1500 -and $after -ne $before)
    $script:fitResponseMs = [Math]::Round($changedAt, 0)
    $script:fitProbeSamples = $result.samples
    $script:fitProbeIntervalMs = $result.interval_ms
}))

# ------------------------------------------------------------------ resources

$results.Add((Step 'sample memory and CPU' {
    $sample = Get-Process -Id $script:appPid -ErrorAction Stop
    $cpuStart = $sample.TotalProcessorTime.TotalSeconds
    $memStart = [double]$sample.WorkingSet64 / 1MB
    Start-Sleep -Seconds 3
    $sample2 = Get-Process -Id $script:appPid -ErrorAction Stop
    $cpuEnd = $sample2.TotalProcessorTime.TotalSeconds
    $memEnd = [double]$sample2.WorkingSet64 / 1MB
    $cpuPercent = ($cpuEnd - $cpuStart) / 3.0 * 100.0

    $script:memoryMb = [Math]::Round($memEnd, 1)
    $script:cpuPercent = [Math]::Round($cpuPercent, 1)
    Say ("working set {0:0.0} MB; idle CPU {1:0.0} % over 3 s" -f $memEnd, $cpuPercent)
    Add-Check -Id 'M309' -Description 'The workspace holds a sane working set while idle' `
        -Expected 'under 900 MB' `
        -Actual ("{0:0.0} MB" -f $memEnd) `
        -Pass ($memEnd -lt 900)
}))

# ------------------------------------------------------------------ close and report

$results.Add((Step 'close the window' {
    $close = Close-DtwWindow -Hwnd $script:hwnd
    if (-not $close.ok) { Fail "closing the window failed: $($close.error)" }
    Say 'window closed'
}))

$passed = @($results | Where-Object { $_.Passed }).Count
$checksPassed = @($script:checks | Where-Object { $_.Pass }).Count
$checksFailed = @($script:checks | Where-Object { -not $_.Pass }).Count

$report = [ordered]@{
    mission = '003 - preview accuracy, timeline navigation and audio'
    stamp = $stamp
    exe = $exe
    exe_written = (Get-Item $exe).LastWriteTime.ToString('o')
    passed = $passed
    total = $results.Count
    result = if ($passed -eq $results.Count -and $checksFailed -eq 0) { 'PASS' } else { 'FAIL' }
    checks_passed = $checksPassed
    checks_failed = $checksFailed
    steps = $results
    checks = $script:checks
    measurements = [ordered]@{
        fit_response_ms = $script:fitResponseMs
        fit_probe_samples = $script:fitProbeSamples
        fit_probe_interval_ms = $script:fitProbeIntervalMs
        memory_mb = $script:memoryMb
        idle_cpu_percent = $script:cpuPercent
    }
    screenshots = @(Get-ChildItem $shots -Filter 'm3-*.png' | ForEach-Object { $_.Name })
}

$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $reportPath -Encoding UTF8

Say ''
Say '=================================================================='
Say ("Mission 003 acceptance: {0} of {1} steps, {2} checks passed, {3} failed" -f $passed, $results.Count, $checksPassed, $checksFailed)
Say ("result : {0}" -f $report.result)
Say '=================================================================='
Say ("report : {0}" -f $reportPath)
Say ("log    : {0}" -f $logPath)

if ($report.result -ne 'PASS') { exit 1 }
exit 0
