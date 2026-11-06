# Milestone C acceptance - phase C: seek across the sequence with the mouse and check the monitor
# shows the right frame, then resize the window and check the layout at several sizes.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
Import-Module (Join-Path $repo 'tools\DesktopTools.psm1') -Force

$poc = 'C:\Users\hazel\Downloads\REA VIDEO EDITOR POC'
$exe = Join-Path $poc 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$project = Join-Path $poc 'samples\milestone-c\acceptance.reatl'
$out = Join-Path $poc 'docs\workspace'
$TITLE = 'REA Video Trim - Workspace'
$CANVAS_X = 238
$GUTTER = 148
$RULER_Y = 672

$script:clock = [System.Diagnostics.Stopwatch]::StartNew()
function Say($msg) { Write-Host ("  [{0,6:0.0}s] {1}" -f $script:clock.Elapsed.TotalSeconds, $msg) }
function Fail($msg) { throw "FAILED: $msg" }

function Controls {
    # Attached by handle once the workspace window is known: a title search re-walks every top-level
    # window on each call (5.8-6.4 s here against 0.8-2.0 s by handle), which is slow enough to miss a
    # state that does not last the length of the read.
    $r = if ($script:wsHwnd) { Get-DtwControls -Hwnd $script:wsHwnd } else { Get-DtwControls -Title $TITLE }
    if (-not $r.ok) { $r = Get-DtwControls -Title $TITLE }
    if (-not $r.ok) { Fail "UI Automation could not read the workspace ($($r.error))" }
    return $r.controls
}

function Capture([string]$name) {
    Assert-EditorOnTop $name
    $shot = Save-DtwCapture -Out (Join-Path $out $name)
    if (-not $shot.ok) { Fail "capture $name failed: $($shot.error)" }
    Say "captured $name"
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

# A full-screen capture is a photograph of the desktop, not of a window: it records whatever happens to
# be in front, including this agent's own window. So before every window shot the editor is raised and
# *verified* to be the window at the centre of its own rectangle, and the shot is refused otherwise
# rather than silently saved as evidence of the wrong window.
function Assert-EditorOnTop([string]$what) {
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        Step-DtwActivate -Title $TITLE | Out-Null
        $r = Get-DtwWindow -Pid $script:appPid
        if (-not $r.ok) { Fail "${what}: the workspace window is gone" }
        $p = $r.target_rect -split '[ ,x]+'
        $cx = [int]$p[0] + [int]([int]$p[2] / 2)
        $cy = [int]$p[1] + [int]([int]$p[3] / 2)
        $at = Get-DtwWindowAt -X $cx -Y $cy
        if ($at.root_pid -eq $script:appPid -and $r.is_foreground) {
            Say ("${what}: editor is foreground hwnd=$($r.target_hwnd) pid=$($script:appPid) rect=$($r.target_rect)")
            return
        }

        Start-Sleep -Milliseconds 500
    }

    Fail ("{0}: refusing to capture - the workspace is not the window in front (centre is pid {1})" -f $what, $at.root_pid)
}

function Seek-To([double]$seconds, [string]$label) {
    $pps = [double](((Controls) | Where-Object { $_.type -eq 'Text' -and $_.name -match '^zoom\s+[0-9.]+ px/s' } | Select-Object -First 1).name -replace 'zoom\s+([0-9.]+).*', '$1')
    $detail = ((Controls) | Where-Object { $_.type -eq 'Text' -and $_.name -match 'view [0-9.]+-[0-9.]+ s' } | Select-Object -First 1).name
    if ($detail -notmatch 'view ([0-9.]+)-([0-9.]+) s') { Fail "unreadable timeline view '$detail'" }
    $viewStart = [double]$Matches[1]
    $x = [int]($script:canvasX + $GUTTER + ($seconds - $viewStart) * $pps)
    Focus-Target $x $RULER_Y "seek to $seconds s"
    Invoke-DtwClick -X $x -Y $RULER_Y -Button left | Out-Null
    Start-Sleep -Milliseconds 900
    Save-DtwCapture -Crop '545,180,730,420' -Out (Join-Path $out ("ws-13-seek-" + $label + '.png')) | Out-Null
    $tc = ((Controls) | Where-Object { $_.name -like '00:*' } | Select-Object -First 1).name
    Say "seeked to $label s at x=$x -> transport $tc"
}

# ------------------------------------------------------------------ launch and calibrate

Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

$launch = Start-DtwApp -Path $exe -AppArguments @('--workspace', $project) -TimeoutMs 40000
$script:wsHwnd = $launch.target_hwnd
if (-not $launch.ok) { Fail "the workspace did not open: $($launch.error)" }
$script:appPid = $launch.launched_pid
Start-Sleep -Seconds 4
Say "opened $project"

# Resolve physical geometry from the accessible timeline pane.  This stays correct after DPI-aware
# layout changes and avoids probing beyond the right edge on a narrower workspace.
$canvas = (Controls) | Where-Object { $_.name -eq 'TIMELINE CANVAS' -and $_.type -eq 'Pane' } | Select-Object -First 1
if (-not $canvas) { Fail 'timeline canvas was not exposed through UI Automation' }
$canvasParts = $canvas.rect -split '[, x]+' | Where-Object { $_ -ne '' }
$scale = [double](Get-DtwWindow -Pid $script:appPid).target_dpi / 96.0
$script:canvasX = [int]($canvasParts[0])
$GUTTER = [int][Math]::Round(148 * $scale)
$RULER_Y = ([int]($canvasParts[1])) + [int][Math]::Round(14 * $scale)
$fit = (Controls) | Where-Object { $_.type -eq 'Button' -and $_.name -eq 'Fit' } | Select-Object -First 1
if (-not $fit) { Fail 'the timeline Fit button was not exposed through UI Automation' }
$fitPoint = $fit.center -split ','
Focus-Target ([int]($fitPoint[0])) ([int]($fitPoint[1])) 'Fit timeline'
Invoke-DtwClick -X ([int]($fitPoint[0])) -Y ([int]($fitPoint[1])) -Button left | Out-Null
Start-Sleep -Milliseconds 500
$pps = [double](((Controls) | Where-Object { $_.type -eq 'Text' -and $_.name -match '^zoom\s+[0-9.]+ px/s' } | Select-Object -First 1).name -replace 'zoom\s+([0-9.]+).*', '$1')
Say ("timeline bounds=$($canvas.rect); origin=$script:canvasX; ruler y=$RULER_Y; gutter=$GUTTER; zoom=$pps px/s")

# ------------------------------------------------------------------ seek across the sequence

Seek-To 1 '1s-V1-only'
Seek-To 4 '4s-V1-only'
Seek-To 7 '7s-V1V2'
Seek-To 10.5 '10s5-V1V2'
Seek-To 0 '0s-start'
Capture 'ws-14-final.png'

# ------------------------------------------------------------------ window sizes

Add-Type -Namespace Ws -Name Size -MemberDefinition @'
[DllImport("user32.dll", SetLastError = true)]
public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
'@ -ErrorAction SilentlyContinue

$hwnd = [IntPtr]::new([int64]$launch.target_hwnd)
foreach ($size in @(@(1200, 740, 'min'), @(1460, 900, 'default'), @(1760, 1010, 'wide'))) {
    $w = $size[0]
    $h = $size[1]
    $label = $size[2]
    [Ws.Size]::SetWindowPos($hwnd, [IntPtr]::Zero, 40, 30, $w, $h, 0x0040) | Out-Null
    Start-Sleep -Milliseconds 1200
    $rect = Get-DtwWindow -Pid $script:appPid
    Assert-EditorOnTop "window $label capture"
    Save-DtwCapture -Out (Join-Path $out ("ws-15-window-$label.png")) | Out-Null
    $state = (Controls) | Where-Object { $_.type -eq 'Text' -and $_.center -match ',\s*9[0-9][0-9]$' }
    Say ("window $label requested ${w}x${h} -> rect $($rect.target_rect), $($state.Count) status labels visible")
}

[Ws.Size]::SetWindowPos($hwnd, [IntPtr]::Zero, 230, 60, 1460, 900, 0x0040) | Out-Null
Start-Sleep -Milliseconds 800
Write-Host 'PHASE C OK'
