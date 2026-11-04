# Resizes the workspace by dragging its bottom-right corner like a user would, and captures each size.
# A programmatic SetWindowPos triggered WinForms' per-monitor DPI rescale (requested 1200x740 came back
# as 1500x925), so the real resize gesture is used instead.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
Import-Module (Join-Path $repo 'tools\DesktopTools.psm1') -Force

$poc = 'C:\Users\hazel\Downloads\REA VIDEO EDITOR POC'
$exe = Join-Path $poc 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$project = Join-Path $poc 'samples\milestone-c\acceptance.reatl'
$out = Join-Path $poc 'docs\workspace'
$TITLE = 'REA Video Trim - Workspace'

function Say($msg) { Write-Host "  $msg" }
function Fail($msg) { throw "FAILED: $msg" }

Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600
$launch = Start-DtwApp -Path $exe -AppArguments @('--workspace', $project) -TimeoutMs 40000
if (-not $launch.ok) { Fail "launch failed: $($launch.error)" }
$script:appPid = $launch.launched_pid
Start-Sleep -Seconds 4

function Rect {
    $r = (Get-DtwWindow -Pid $script:appPid).target_rect -split '[ ,x]+'
    return @{ X = [int]$r[0]; Y = [int]$r[1]; W = [int]$r[2]; H = [int]$r[3] }
}

# A full-screen capture records whatever is in front, not the window it is named after. Raise the editor,
# then verify it is the window at the centre of its own rectangle before the shot is written.
function Assert-EditorOnTop([string]$what) {
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        Step-DtwActivate -Title $TITLE | Out-Null
        $r = Get-DtwWindow -Pid $script:appPid
        if (-not $r.ok) { Fail "${what}: the workspace window is gone" }
        $r = Rect
        $cx = $r.X + [int]($r.W / 2)
        $cy = $r.Y + [int]($r.H / 2)
        $at = Get-DtwWindowAt -X $cx -Y $cy
        if ($at.root_pid -eq $script:appPid) {
            Say ("${what}: editor is in front at {0},{1} (pid {2})" -f $cx, $cy, $script:appPid)
            return
        }

        Start-Sleep -Milliseconds 500
    }

    Fail ("{0}: refusing to capture - the workspace is not the window in front (centre is pid {1})" -f $what, $at.root_pid)
}

function Resize-To([int]$w, [int]$h, [string]$label) {
    $r = Rect
    $fromX = $r.X + $r.W - 3
    $fromY = $r.Y + $r.H - 3
    $toX = $r.X + $w - 3
    $toY = $r.Y + $h - 3

    Step-DtwActivate -Title $TITLE | Out-Null
    $at = Get-DtwWindowAt -X $fromX -Y $fromY
    if ($at.root_pid -ne $script:appPid) { Fail "the resize corner $fromX,$fromY is not on the workspace (pid $($at.root_pid))" }

    $drag = Invoke-DtwDrag -From "$fromX,$fromY" -To "$toX,$toY" -Button left -Steps 12
    if (-not $drag.ok) { Fail "resize drag failed: $($drag.error)" }
    Start-Sleep -Milliseconds 1200
    $after = Rect
    Assert-EditorOnTop "window $label capture"
    $shot = Save-DtwCapture -Out (Join-Path $out ("ws-15-window-" + $label + '.png'))
    if (-not $shot.ok) { Fail "capture failed: $($shot.error)" }
    Say ("resize to ${w}x${h}: {0}x{1} -> dragged corner {2},{3} to {4},{5} -> now {6}x{7}; captured ws-15-window-{8}.png" -f `
            $r.W, $r.H, $fromX, $fromY, $toX, $toY, $after.W, $after.H, $label)
    return $after
}

$default = Rect
Say ("default window: {0},{1} {2}x{3}" -f $default.X, $default.Y, $default.W, $default.H)

$min = Resize-To 1200 740 'small'

# The layout must degrade cleanly at the smallest size: every panel is still present.
$c = Get-DtwControls -Title $TITLE
$need = @('MEDIA LIBRARY', 'PROGRAM MONITOR', 'INSPECTOR', 'Add video track', 'Play')
foreach ($n in $need) {
    $found = $c.controls | Where-Object { $_.name -like "*$n*" } | Select-Object -First 1
    if (-not $found) { Fail ("at {0}x{1} the '{2}' panel is missing" -f $min.W, $min.H, $n) }
}

Say ('panels present at the smallest size: ' + ($need -join ', '))

$wide = Resize-To 1680 1000 'wide'

# The wide window's bottom-right corner is past the screen edge, so the default size is restored by
# relaunching rather than by dragging a corner that cannot be reached.
Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600
$again = Start-DtwApp -Path $exe -AppArguments @('--workspace', $project) -TimeoutMs 40000
if (-not $again.ok) { Fail "relaunch failed: $($again.error)" }
$script:appPid = $again.launched_pid
Start-Sleep -Seconds 4
$default = Rect
Assert-EditorOnTop 'relaunch capture'
$shot = Save-DtwCapture -Out (Join-Path $out 'ws-15-window-default.png')
if (-not $shot.ok) { Fail 'capture failed' }
Say ("relaunched at the default size: {0}x{1}; captured ws-15-window-default.png" -f $default.W, $default.H)
Write-Host 'RESIZE OK'
