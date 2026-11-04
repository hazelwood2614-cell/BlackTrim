# Mission 004A visual evidence: the real editor window playing the two-layer 1080p fixture.
#
# Every capture is gated on the window actually being in front. Earlier runs in this repository saved
# full-screen grabs that showed another application, because a full-screen capture records the desktop,
# not a window. Here the launcher's pid and handle are checked against the window the tool found, the
# window is raised by handle, and the window under the centre of its own rectangle must belong to that
# pid before a shot is written.
#
# Sizes are requested through SetWindowPos from this (not DPI-aware) process and then *measured*: WinForms
# re-applies its own client size when it handles the DPI change, so a programmatic resize settles a border
# width away from the request. Captures are therefore named after the rectangle that was actually on
# screen, and the log records both numbers.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
Import-Module (Join-Path $repo 'tools\DesktopTools.psm1') -Force

$exe = Join-Path $repo 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$dll = Join-Path $repo 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.dll'
$project = Join-Path $repo 'samples\mission4\perf-two-layer-1080p.reatl'
$out = Join-Path $repo 'docs\mission004a'
$reportDir = Join-Path $repo 'reports\mission004a'
New-Item -ItemType Directory -Force -Path $out, $reportDir | Out-Null

# Every capture is recorded with the window it was taken from and the binary that drew it, so a picture
# can be tied to a build afterwards instead of to "the run we think it came from".
$script:shots = New-Object System.Collections.Generic.List[object]
$script:runId = 'm4shots-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + (-join ((48..57) + (97..102) | Get-Random -Count 6 | ForEach-Object { [char]$_ }))
$script:startedAt = (Get-Date).ToString('o')

$script:clock = [System.Diagnostics.Stopwatch]::StartNew()
function Say($msg) { Write-Host ("  [{0,6:0.0}s] {1}" -f $script:clock.Elapsed.TotalSeconds, $msg) }
function Fail($msg) { throw "FAILED: $msg" }

if (-not (Test-Path -LiteralPath $exe)) { Fail "missing executable: $exe (build first)" }
if (-not (Test-Path -LiteralPath $project)) { Fail "missing project: $project" }

$state = Get-DtwWorkstationState
if ($state.locked) { Fail $state.reason }

Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600

$launch = Start-DtwApp -Path $exe -AppArguments @('--workspace', $project) -TimeoutMs 60000
if (-not $launch.ok) { Fail "the workspace did not open: $($launch.error)" }
$script:appPid = $launch.launched_pid
$script:hwnd = $launch.target_hwnd
Say ("launched pid $($script:appPid), window handle $($script:hwnd)")

$found = Get-DtwWindow -Hwnd $script:hwnd
if (-not $found.ok) { Fail "the launched window handle cannot be queried: $($found.error)" }
if ($found.target_pid -ne $script:appPid) { Fail "handle $($script:hwnd) belongs to pid $($found.target_pid), not the launched $($script:appPid)" }
Say ("verified: hwnd $($found.target_hwnd) pid $($found.target_pid) class $($found.target_class) rect $($found.target_rect) dpi $($found.target_dpi) ($($found.target_scale_percent)%) foreground $($found.is_foreground)")

Start-Sleep -Seconds 3

function Rect {
    $r = (Get-DtwWindow -Hwnd $script:hwnd).target_rect -split '[ ,x]+'
    return @{ X = [int]$r[0]; Y = [int]$r[1]; W = [int]$r[2]; H = [int]$r[3] }
}

function Assert-OnTop([string]$what) {
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        Step-DtwActivate -Hwnd $script:hwnd | Out-Null
        $r = Rect
        $cx = $r.X + [int]($r.W / 2)
        $cy = $r.Y + [int]($r.H / 2)
        $at = Get-DtwWindowAt -X $cx -Y $cy
        if ($at.root_pid -eq $script:appPid) {
            Say ("${what}: editor is the window at $cx,$cy (pid $($at.root_pid)); rect $($r.X),$($r.Y) $($r.W)x$($r.H)")
            return $r
        }

        Start-Sleep -Milliseconds 500
    }

    Fail ("{0}: refusing to capture - the window at the centre is pid {1}, not the editor" -f $what, $at.root_pid)
}

function Shot([string]$name, [string]$crop) {
    $rect = Assert-OnTop $name
    $path = Join-Path $out $name
    $shot = if ($crop) { Save-DtwCapture -Out $path -Crop $crop } else { Save-DtwCapture -Out $path }
    if (-not $shot.ok) { Fail "capture $name failed: $($shot.error)" }
    Say ("captured {0} ({1}; physical screen {2}) on a {3}x{4} window" -f $name, $shot.png_size, $shot.physical_screen, $rect.W, $rect.H)
    $file = Get-Item -LiteralPath $path
    $script:shots.Add([pscustomobject]@{
            file         = $name
            png_size     = $shot.png_size
            bytes        = $file.Length
            sha256       = (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()
            window       = [pscustomobject]@{ pid = $script:appPid; hwnd = $script:hwnd; rect = ("{0},{1} {2}x{3}" -f $rect.X, $rect.Y, $rect.W, $rect.H) }
            captured_at  = (Get-Date).ToString('o')
        })
    return $path
}

function Controls {
    $r = Get-DtwControls -Hwnd $script:hwnd
    if (-not $r.ok) { Fail "UI Automation could not read the workspace ($($r.error))" }
    return $r.controls
}

function Control([string]$name) {
    return (Controls) | Where-Object { $_.name -eq $name } | Select-Object -First 1
}

# The transport label is "HH:MM:SS:FF / HH:MM:SS:FF"; -1 means it could not be read.
function Timecode-Seconds {
    $c = (Controls) | Where-Object { $_.name -match '^\d\d:\d\d:\d\d:\d\d / ' } | Select-Object -First 1
    if (-not $c) { return -1 }
    if ($c.name -match '^(\d+):(\d\d):(\d\d):(\d\d)') {
        return [int]$Matches[1] * 3600 + [int]$Matches[2] * 60 + [int]$Matches[3] + [int]$Matches[4] / 30.0
    }

    return -1
}

function Status-Message {
    foreach ($l in ((Controls) | Where-Object { $_.type -eq 'Text' })) {
        if ($l.name -match '^(playing|paused at|Move clip)') { return $l.name }
    }

    return ''
}

function Click-Control([string]$name) {
    $c = Control $name
    if (-not $c) { Fail "'$name' is not exposed through UI Automation" }
    $p = $c.center -split ','
    $x = [int]$p[0]
    $y = [int]$p[1]
    Assert-OnTop "click '$name'" | Out-Null
    $r = Invoke-DtwClick -X $x -Y $y -Button left
    if (-not $r.ok) { Fail "click on '$name': $($r.error)" }
    Say ("clicked '{0}' at {1},{2}; window under the point was {3}" -f $name, $x, $y, $r.on_top_at_point)
}

Add-Type -Namespace Ws -Name Size -MemberDefinition @'
[DllImport("user32.dll", SetLastError = true)]
public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
'@ -ErrorAction SilentlyContinue

# Applies a size twice around the DPI rescale WinForms performs after the first change, then reports the
# rectangle that survived. The second call is what makes the result stable rather than eventually right.
function Resize-To([int]$w, [int]$h, [string]$what) {
    $handle = [IntPtr]::new([int64]$script:hwnd)
    [Ws.Size]::SetWindowPos($handle, [IntPtr]::Zero, 40, 30, $w, $h, 0x0040) | Out-Null
    Start-Sleep -Milliseconds 1200
    [Ws.Size]::SetWindowPos($handle, [IntPtr]::Zero, 40, 30, $w, $h, 0x0040) | Out-Null
    Start-Sleep -Milliseconds 1000
    $r = Rect
    Say ("${what}: requested ${w}x${h} -> window is $($r.W)x$($r.H) at $($r.X),$($r.Y)")
    return $r
}

# ------------------------------------------------------------------ full work-area window

$large = Resize-To 1536 816 'large window'
if ($large.W -lt 1800) { Fail "the large window came back only $($large.W) px wide" }
Shot ("m4-01-paused-$($large.W)x$($large.H).png") | Out-Null
Say ("transport reads {0:0.000} s, status '{1}'" -f (Timecode-Seconds), (Status-Message))

# ------------------------------------------------------------------ playback

Click-Control 'Play'
Start-Sleep -Milliseconds 1400
$t1 = Timecode-Seconds
Shot ("m4-02-playing-$($large.W)x$($large.H)-a.png") | Out-Null
$s1 = Status-Message
Start-Sleep -Milliseconds 1400
$t2 = Timecode-Seconds
Shot ("m4-03-playing-$($large.W)x$($large.H)-b.png") | Out-Null
$s2 = Status-Message
Say ("playback: transport {0:0.000} s -> {1:0.000} s while status reads '{2}' then '{3}'" -f $t1, $t2, $s1, $s2)
if (-not ($t2 -gt $t1)) { Fail ("the playhead did not advance during playback ({0:0.000} -> {1:0.000})" -f $t1, $t2) }

# The fixture is 6 s long, so playback may already have run to the end and stopped itself: the Play
# button is back and there is nothing to pause. Either way the transport must be parked, not stuck.
if (Control 'Pause') {
    Click-Control 'Pause'
}
else {
    Say 'playback had already reached the end of the sequence and stopped itself'
}

Start-Sleep -Milliseconds 700
$parked = Timecode-Seconds
$parkedStatus = Status-Message
Say ("parked at {0:0.000} s, status '{1}'" -f $parked, $parkedStatus)
if ($parkedStatus -like '*outside the sequence*') {
    Fail ("the status bar reports a rendering error at the end of playback: '$parkedStatus'")
}

# The monitor band, cropped from a verified foreground capture: the composited picture on its own.
$monitorTop = $large.Y + 137
Shot 'm4-04-monitor-crop.png' ("545,{0},730,420" -f $monitorTop) | Out-Null

# ------------------------------------------------------------------ smallest window

# Asked for 1200x740 physical. The window has its own minimum (1180x720 logical, about 1475x900 physical
# at 125%), so this is the smallest it actually goes; the capture is named after that measurement.
$small = Resize-To 1200 740 'small window'
Shot ("m4-05-small-$($small.W)x$($small.H).png") | Out-Null
$after = Rect
if ($after.W -ne $small.W -or $after.H -ne $small.H) {
    Fail ("the window changed size while being captured: {0}x{1} -> {2}x{3}" -f $small.W, $small.H, $after.W, $after.H)
}

# ------------------------------------------------------------------ close

Close-DtwWindow -Hwnd $script:hwnd | Out-Null
Start-Sleep -Milliseconds 800
$still = @(Get-Process -Id $script:appPid -ErrorAction SilentlyContinue).Count
if ($still -gt 0) {
    Stop-Process -Id $script:appPid -Force -ErrorAction SilentlyContinue
    Say 'the window was closed and the process had to be stopped'
}
else {
    Say 'closed the window; the process exited on its own'
}

# Provenance: which window these captures came from and which binary drew it, written next to them.
# A picture is evidence for the build it was taken of, so the fingerprint is stored with the file list
# rather than left in this console's scrollback.
$manifest = [pscustomobject]@{
    mission     = 'mission004a-shots'
    run_id      = $script:runId
    started_at  = $script:startedAt
    finished_at = (Get-Date).ToString('o')
    git_commit  = (& git -C $repo rev-parse HEAD 2>$null)
    git_branch  = (& git -C $repo branch --show-current 2>$null)
    source_dirty = (@(& git -C $repo status --porcelain -- src 2>$null | Where-Object { $_ }).Count -gt 0)
    assembly    = [pscustomobject]@{
        exe_sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash.ToLowerInvariant()
        dll_sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $dll).Hash.ToLowerInvariant()
        exe_built  = (Get-Item -LiteralPath $exe).LastWriteTime.ToString('o')
    }
    target      = [pscustomobject]@{
        pid   = $script:appPid
        hwnd  = $script:hwnd
        class = $found.target_class
        dpi   = $found.target_dpi
        scale_percent = $found.target_scale_percent
    }
    project     = $project
    screenshots = $script:shots
}
$manifestPath = Join-Path $reportDir 'shots.json'
$manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

Write-Host ('run id      : ' + $script:runId)
Write-Host ('window      : pid {0}, hwnd {1}' -f $script:appPid, $script:hwnd)
Write-Host ('assembly    : ' + $manifest.assembly.dll_sha256)
Write-Host ('built       : ' + $manifest.assembly.exe_built)
Write-Host ('captures    : {0} ({1})' -f $script:shots.Count, (($script:shots | ForEach-Object { $_.file }) -join ', '))
Write-Host ('manifest    : ' + $manifestPath)
Write-Host 'MISSION004A SHOTS OK'
