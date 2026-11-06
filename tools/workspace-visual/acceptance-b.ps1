# Milestone C acceptance - phase B: reload the saved project, play it, move/trim/split clips with the
# mouse, undo and redo, save, then export through the real Save dialog and validate the result.
#
# Geometry (physical pixels, from captured frames):
#   window client starts at x=238; timeline canvas at x=245; track gutter is 148 px wide
#   V2 row centre y=710, V1 row centre y=766, ruler y=672
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
Import-Module (Join-Path $repo 'tools\DesktopTools.psm1') -Force

$poc = 'C:\Users\hazel\Downloads\REA VIDEO EDITOR POC'
$exe = Join-Path $poc 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$project = Join-Path $poc 'samples\milestone-c\acceptance.reatl'
$exportPath = Join-Path $poc 'samples\demo\milestone-C-workspace-demo.mp4'
$out = Join-Path $poc 'docs\workspace'
$TITLE = 'REA Video Trim - Workspace'
$CANVAS_X = 245
$GUTTER = 148
$V2_Y = 710
$V1_Y = 766
$RULER_Y = 672

$script:clock = [System.Diagnostics.Stopwatch]::StartNew()
function Say($msg) { Write-Host ("  [{0,6:0.0}s] {1}" -f $script:clock.Elapsed.TotalSeconds, $msg) }
function Fail($msg) { throw "FAILED: $msg" }

function Controls {
    # Attached by handle once the workspace window is known. A title search re-walks every top-level
    # window on each call - measured at 5.8-6.4 s for this window against 0.8-2.0 s by handle. That is why
    # this phase used to report "no 'Pause*' control" while the window was visibly playing: the read was
    # issued before the playback started and finished after it ended, so it saw the button back at 'Play'.
    $r = if ($script:wsHwnd) { Get-DtwControls -Hwnd $script:wsHwnd } else { Get-DtwControls -Title $TITLE }
    if (-not $r.ok) { $r = Get-DtwControls -Title $TITLE }
    if (-not $r.ok) { Fail "UI Automation could not read the workspace ($($r.error))" }
    return $r.controls
}

function Control([string]$name, [string]$type = $null) {
    for ($attempt = 0; $attempt -lt 4; $attempt++) {
        $all = Controls
        $c = $all | Where-Object { $_.name -eq $name -and ($null -eq $type -or $_.type -eq $type) } | Select-Object -First 1
        if (-not $c) { $c = $all | Where-Object { $_.name -like $name -and ($null -eq $type -or $_.type -eq $type) } | Select-Object -First 1 }
        if ($c) { return $c }
        Start-Sleep -Milliseconds 350
    }

    Fail "no '$name' control"
}

function Assert-OnTop([int]$x, [int]$y, [string]$what) {
    $at = Get-DtwWindowAt -X $x -Y $y
    if ($at.root_pid -ne $script:appPid) {
        Fail "point $x,$y for '$what' is over pid $($at.root_pid) ($($at.root_class)), not the workspace"
    }
}

function Focus-Target([string]$what) {
    # Another window can take the foreground between steps (Freebuff sits over the same screen area),
    # so the target is re-activated immediately before each injection and the hit test is repeated.
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        Step-DtwActivate -Title $TITLE | Out-Null
        $at = Get-DtwWindowAt -X $script:lastX -Y $script:lastY
        if ($at.root_pid -eq $script:appPid) { return }
        Start-Sleep -Milliseconds 400
    }

    Fail ("{0}: the workspace is not the window under {1},{2}" -f $what, $script:lastX, $script:lastY)
}

function Click-Point([int]$x, [int]$y, [string]$what) {
    $script:lastX = $x
    $script:lastY = $y
    Focus-Target $what
    $r = Invoke-DtwClick -X $x -Y $y -Button left
    if (-not $r.ok) { Fail "click at $x,$y ($what): $($r.error)" }
    Say "clicked $what at $x,$y"
}

function Click-Control([string]$name, [string]$type = $null) {
    $c = Control $name $type
    $p = $c.center -split ','
    Click-Point ([int]$p[0]) ([int]$p[1]) "'$name'"
}

function Drag([int]$x1, [int]$y1, [int]$x2, [int]$y2, [string]$what) {
    $script:lastX = $x1
    $script:lastY = $y1
    Focus-Target $what
    $r = Invoke-DtwDrag -From "$x1,$y1" -To "$x2,$y2" -Button left -Steps 10
    if (-not $r.ok) { Fail "drag $what failed: $($r.error)" }
    Say "$what : $x1,$y1 -> $x2,$y2 (steps $($r.drag_steps))"
}

function History-Depth {
    $c = (Controls) | Where-Object { $_.name -like 'undo *' } | Select-Object -First 1
    if ($c -and $c.name -match 'undo (\d+)') { return [int]$Matches[1] }
    return -1
}

function Redo-Depth {
    $c = (Controls) | Where-Object { $_.name -like 'undo *' } | Select-Object -First 1
    if ($c -and $c.name -match 'redo (\d+)') { return [int]$Matches[1] }
    return -1
}

function Selected-Clip {
    # The inspector's CLIP summary is the source of truth.  Its old fixed y-position moved when
    # Phase 4 added the transform controls, so select it by its clip name and inspector-side x value.
    $c = (Controls) | Where-Object {
        if ($_.type -ne 'Text' -or $_.name -notlike 'seq*') { return $false }
        $parts = $_.rect -split '[, x]+' | Where-Object { $_ -ne '' }
        $parts.Count -ge 1 -and ([int]($parts[0])) -ge 1400
    } | Select-Object -First 1
    if ($c) { return $c.name }
    return $null
}

# The canvas origin is measured, not assumed: clicking the ruler puts the playhead at
# (x - origin - gutter) / pixelsPerSecond, and the transport reports that time back, so one click
# solves for the origin exactly instead of relying on a number read off a screenshot.
function Calibrate-CanvasOrigin([int]$probeX) {
    $pps = [double](((Controls) | Where-Object { $_.type -eq 'Text' -and $_.name -match '^zoom\s+[0-9.]+ px/s' } | Select-Object -First 1).name -replace 'zoom\s+([0-9.]+).*', '$1')
    Click-Point $probeX $RULER_Y 'ruler for calibration'
    Start-Sleep -Milliseconds 500
    $tc = (Control '00:*' 'Text').name
    $seconds = Timecode-Seconds $tc
    $origin = [int][Math]::Round($probeX - $GUTTER - $seconds * $pps)
    Say ("calibration: ruler x=$probeX -> playhead {0} ({1:0.000} s at {2} px/s) => canvas origin x={3}" -f $tc, $seconds, $pps, $origin)
    return @{ Origin = $origin; Pps = $pps }
}

function Wait-For([scriptblock]$test, [string]$what, [int]$timeoutMs = 8000) {
    $deadline = (Get-Date).AddMilliseconds($timeoutMs)
    while ((Get-Date) -lt $deadline) {
        if (& $test) { return $true }
        Start-Sleep -Milliseconds 200
    }
    Fail "timed out waiting for $what"
}

function Capture([string]$name) {
    $shot = Save-DtwCapture -Out (Join-Path $out $name)
    if (-not $shot.ok) { Fail "capture $name failed: $($shot.error)" }
    Say "captured $name"
}

# ------------------------------------------------------------------ reopen the saved project

Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
if (-not (Test-Path $project)) { Fail "phase A did not leave $project behind" }

$launch = Start-DtwApp -Path $exe -AppArguments @('--workspace', $project) -TimeoutMs 40000
if (-not $launch.ok) { Fail "the workspace did not open: $($launch.error)" }
$script:appPid = $launch.launched_pid
$script:wsHwnd = $launch.target_hwnd
Say "reopened the saved project (pid $($script:appPid), hwnd $($script:wsHwnd))"
Start-Sleep -Seconds 4

$canvas = Control 'TIMELINE CANVAS' 'Pane'
$canvasParts = $canvas.rect -split '[, x]+' | Where-Object { $_ -ne '' }
$scale = [double](Get-DtwWindow -Pid $script:appPid).target_dpi / 96.0
$script:CANVAS_X = [int]($canvasParts[0])
$GUTTER = [int][Math]::Round(148 * $scale)
$RULER_Y = ([int]($canvasParts[1])) + [int][Math]::Round(14 * $scale)
$V2_Y = ([int]($canvasParts[1])) + [int][Math]::Round((28 + 4 + 29) * $scale)
$V1_Y = $V2_Y + [int][Math]::Round(61 * $scale)
Say "timeline bounds=$($canvas.rect); ruler y=$RULER_Y; V2 y=$V2_Y; V1 y=$V1_Y; gutter=$GUTTER"

$depth = History-Depth
Say "history after reload: undo $depth (a reloaded project starts with an empty history)"
if ($depth -ne 0) { Fail "a reloaded project should have no undo history, got $depth" }

$tc = Control '00:*' 'Text'
Say "transport shows $($tc.name)"
if ($tc.name -notlike '*00:00:12:00*') { Fail "reloaded duration should be 12 s, transport says $($tc.name)" }
Capture 'ws-05-reloaded.png'

# ------------------------------------------------------------------ play

function Timecode-Seconds([string]$text) {
    if ($text -match '^(\d+):(\d\d):(\d\d):(\d\d)') {
        return ([int]$Matches[1]) * 3600 + ([int]$Matches[2]) * 60 + ([int]$Matches[3]) + ([int]$Matches[4]) / 30.0
    }

    return -1
}

$startTc = (Control '00:*' 'Text').name
$startSeconds = Timecode-Seconds $startTc
Click-Control 'Play' 'Button'
Start-Sleep -Milliseconds 1200
Save-DtwCapture -Crop '545,180,730,420' -Out (Join-Path $out 'ws-06a-playing-1s.png') | Out-Null
Start-Sleep -Milliseconds 1200
Save-DtwCapture -Crop '545,180,730,420' -Out (Join-Path $out 'ws-06b-playing-2s.png') | Out-Null
Capture 'ws-06-playing.png'
Click-Control 'Pause*' 'Button'
$playing = Control '00:*' 'Text'
$endSeconds = Timecode-Seconds $playing.name
Say ("transport {0} -> {1} (playback advanced {2:0.0} s)" -f $startTc, $playing.name, ($endSeconds - $startSeconds))
if ($endSeconds -le $startSeconds + 1) { Fail "playback did not advance the transport (got $($playing.name))" }
if ($endSeconds -gt 12.05) { Fail "playback ran past the sequence end (got $($playing.name))" }
$moved = Compare-DtwCapture -Before (Join-Path $out 'ws-06a-playing-1s.png') -After (Join-Path $out 'ws-06b-playing-2s.png')
# The fixtures are flat-colour clips, so most of the monitor is identical between two frames; what
# must move is the running timecode overlay and the few detail marks. Any real change above zero is
# the signal, so the bar is deliberately low rather than tuned to look impressive.
Say ("monitor changed during playback: {0}% of pixels differ" -f $moved.changed_percent)
if ($moved.changed_percent -lt 0.1) { Fail 'the monitor did not change while playing' }

# ------------------------------------------------------------------ select and move a clip

Click-Point ($script:CANVAS_X + $GUTTER + 40) $V2_Y 'V2 clip body'
$name = Selected-Clip
Say "inspector clip after clicking V2: $name"
if ($name -notlike 'seqC*') { Fail "expected seqC on V2, selected '$name'" }

$depth = History-Depth
Drag ($script:CANVAS_X + $GUTTER + 40) $V2_Y ($script:CANVAS_X + $GUTTER + 160) $V2_Y 'move seqC right by 120 px (~1.15 s)'
Wait-For { (History-Depth) -gt $depth } 'the move to be recorded'
Say "history $depth -> $(History-Depth)"
Capture 'ws-07-moved.png'

# ------------------------------------------------------------------ trim the end of V1's second clip

# seqB is the last clip on V1, so a drag near its right edge can only mean "trim the end".
$cal = Calibrate-CanvasOrigin ($script:CANVAS_X + $GUTTER + 700)
$script:CANVAS_X = $cal.Origin
$pps = $cal.Pps

$seqBStart = 6.0
Click-Point ([int]($script:CANVAS_X + $GUTTER + ($seqBStart + 1.0) * $pps)) $V1_Y 'V1 second clip body'
$name = Selected-Clip
Say "inspector clip after clicking V1's second clip: $name"
if ($name -notlike 'seqB*') { Fail "expected seqB on V1, selected '$name'" }

$edgeX = [int]($script:CANVAS_X + $GUTTER + 12.0 * $pps) - 3
Say "seqB right edge is at x=$($edgeX + 3) (12 s at $pps px/s); grabbing 3 px inside it"
$depth = History-Depth
Drag $edgeX $V1_Y ($edgeX - 70) $V1_Y 'trim seqB end by 70 px (-0.67 s)'
Wait-For { (History-Depth) -gt $depth } 'the trim to be recorded'
Say "history $depth -> $(History-Depth)"
Capture 'ws-08-trimmed.png'

# ------------------------------------------------------------------ split at the playhead

Click-Point ([int]($script:CANVAS_X + $GUTTER + 9.0 * $pps)) $RULER_Y 'ruler at 9.0 s'
Start-Sleep -Milliseconds 400
Click-Point ([int]($script:CANVAS_X + $GUTTER + ($seqBStart + 1.0) * $pps)) $V1_Y 'V1 second clip body'
$name = Selected-Clip
Say "clip selected for the split: $name"
$depth = History-Depth
Click-Control 'Split' 'Button'
Wait-For { (History-Depth) -gt $depth } 'the split to be recorded'
Say "history $depth -> $(History-Depth)"
Capture 'ws-09-split.png'

# ------------------------------------------------------------------ undo and redo

$depth = History-Depth
Click-Control '*Undo' 'Button'
Wait-For { (History-Depth) -lt $depth } 'the undo to be recorded'
Say "undo: history $depth -> $(History-Depth), redo depth $(Redo-Depth)"
Click-Control '*Undo' 'Button'
Start-Sleep -Milliseconds 600
Say "second undo: history $(History-Depth), redo depth $(Redo-Depth)"
Capture 'ws-10-undone.png'
Click-Control '*Redo' 'Button'
Wait-For { (Redo-Depth) -lt 2 } 'the first redo to be applied'
Say "redo 1: history $(History-Depth), redo depth $(Redo-Depth)"
Click-Control '*Redo' 'Button'
Wait-For { (Redo-Depth) -eq 0 } 'the second redo to be applied'
Say "redo 2: history $(History-Depth), redo depth $(Redo-Depth)"
if ((History-Depth) -ne 3) { Fail "two undos and two redos should leave three edits, got $(History-Depth)" }
Capture 'ws-11-redone.png'

# ------------------------------------------------------------------ save and check the document

Click-Control 'Save*' 'Button'
Start-Sleep -Milliseconds 1200
$before = (Get-Content $project -Raw | ConvertFrom-Json)
Say ("saved: " + (($before.tracks | ForEach-Object { "$($_.name)=$($_.clips.Count)" }) -join ', '))
foreach ($t in $before.tracks) {
    foreach ($c in $t.clips) {
        Say ("  {0} {1} start={2}us dur={3}us in={4}us" -f $t.name, $c.name, $c.timeline_start_us, $c.source_duration_us, $c.source_in_us)
    }
}

# The edits have to be visible in the document, not just in the status bar: a moved clip that starts
# approximately one second late (the editor snaps to the frame grid), a trimmed clip, and a split
# that produced a fourth clip.
$all = $before.tracks | ForEach-Object { $_.clips }
$clipCount = ($all | Measure-Object).Count
$moved = $all | Where-Object { $_.name -like 'seqC*' }
$trimmed = $all | Where-Object { $_.name -like 'seqB*' -and $_.source_duration_us -lt 5900000 }
if ($moved.timeline_start_us -le 0) { Fail "seqC was not moved (starts $($moved.timeline_start_us) us)" }
if (-not $trimmed) { Fail 'no seqB clip is shorter than the source, so the trim did not apply' }
if ($clipCount -ne 4) { Fail "expected 4 clips after the split, found $clipCount" }
Say "document checks: 4 clips, seqC moved to $($moved.timeline_start_us) us, trimmed seqB is $($trimmed.source_duration_us) us"

# ------------------------------------------------------------------ export through the Save dialog

if (Test-Path $exportPath) { Remove-Item $exportPath -Force }
Click-Control 'Export*' 'Button'

Wait-For {
    $script:saveWin = Find-DtwWindow -Title 'Export the complete sequence'
    $script:saveWin.target_found
} 'the export dialog to appear' 15000
$hwnd = $script:saveWin.target_hwnd
Say "export dialog: hwnd $hwnd rect $($script:saveWin.target_rect)"

$dlg = Get-DtwControls -Hwnd $hwnd
if (-not $dlg.ok) { Fail "UI Automation could not read the export dialog: $($dlg.error)" }
$field = $dlg.controls | Where-Object { $_.type -eq 'Edit' -and $_.automation_id -eq '1001' } | Select-Object -First 1
if (-not $field) { $field = $dlg.controls | Where-Object { $_.type -eq 'Edit' -and $_.name -like 'File name*' } | Select-Object -First 1 }
if (-not $field) { Fail 'the export dialog has no file-name field' }

$pt = $field.center -split ','
Invoke-DtwClick -X ([int]$pt[0]) -Y ([int]$pt[1]) -Button left | Out-Null
Send-DtwKey -Combo 'CTRL+A' | Out-Null
$typed = Send-DtwKey -Text $exportPath
if (-not $typed.ok) { Fail "could not type the export path: $($typed.error)" }
Start-Sleep -Milliseconds 300
$readback = ((Get-DtwControls -Hwnd $hwnd).controls | Where-Object { $_.type -eq 'Edit' -and $_.name -like 'File name*' } | Select-Object -First 1).value
Say "export path field reads: $readback"

$save = $dlg.controls | Where-Object { $_.type -eq 'Button' -and $_.name -eq 'Save' } | Select-Object -First 1
if (-not $save) { Fail 'the export dialog has no Save button' }
Send-DtwKey -Vk '0x0D' | Out-Null
Say 'pressed Enter to save the export'

Wait-For { Test-Path $exportPath } 'the exported file to appear' 180000
$size = (Get-Item $exportPath).Length
Say ("exported file: {0} bytes" -f $size)
if ($size -lt 10000) { Fail "the exported file is suspiciously small ($size bytes)" }
Capture 'ws-12-exported.png'

$statusLine = (Controls) | Where-Object { $_.type -eq 'Text' -and $_.center -match ',\s*938$' } | Select-Object -First 1
Say "status bar: $($statusLine.name)"
Write-Host "PHASE B OK"
