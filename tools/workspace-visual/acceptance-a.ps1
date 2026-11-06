# Milestone C acceptance - phase A: launch empty, import three media files through the real
# "Import media..." dialog, then place clips on two tracks with the mouse.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools/workspace-visual/acceptance-a.ps1
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
Import-Module (Join-Path $repo 'tools\DesktopTools.psm1') -Force

$poc = 'C:\Users\hazel\Downloads\REA VIDEO EDITOR POC'
$exe = Join-Path $poc 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$project = Join-Path $poc 'samples\milestone-c\acceptance.reatl'
$out = Join-Path $poc 'docs\workspace'
$TITLE = 'REA Video Trim - Workspace'
$media = @(
    (Join-Path $poc 'media\sequence\seqA_1280x720_red.mp4'),
    (Join-Path $poc 'media\sequence\seqB_854x480_blue.mp4'),
    (Join-Path $poc 'media\sequence\seqC_480x640_green.mp4')
)

$script:clock = [System.Diagnostics.Stopwatch]::StartNew()
function Say($msg) { Write-Host ("  [{0,6:0.0}s] {1}" -f $script:clock.Elapsed.TotalSeconds, $msg) }
function Fail($msg) { throw "FAILED: $msg" }

function Controls {
    # Attached by handle once the workspace window is known. A title search re-walks every top-level
    # window on each call - measured at 5.8-6.4 s for this window against 0.8-2.0 s by handle - and a read
    # that slow finishes after a playback that started before it has ended.
    $r = if ($script:wsHwnd) { Get-DtwControls -Hwnd $script:wsHwnd } else { Get-DtwControls -Title $TITLE }
    if (-not $r.ok) { $r = Get-DtwControls -Title $TITLE }
    if (-not $r.ok) { Fail "UI Automation could not read the workspace window ($($r.error))" }
    return $r.controls
}

function Control([string]$name, [string]$type = $null) {
    # Exact first, then a wildcard fallback: labels carry typographic characters (the ellipsis in
    # "Import media…") that a plain -eq comparison silently misses.
    for ($attempt = 0; $attempt -lt 4; $attempt++) {
        $all = Controls
        $c = $all | Where-Object { $_.name -eq $name -and ($null -eq $type -or $_.type -eq $type) } | Select-Object -First 1
        if (-not $c) { $c = $all | Where-Object { $_.name -like $name -and ($null -eq $type -or $_.type -eq $type) } | Select-Object -First 1 }
        if ($c) { return $c }
        Start-Sleep -Milliseconds 400
    }

    $names = (Controls) | Where-Object { $null -eq $type -or $_.type -eq $type } | ForEach-Object { "[$($_.name)]" }
    Fail ("no '$name' control in the workspace; saw: " + ($names -join ' '))
}

function Point($center) {
    $p = $center -split ','
    return @([int]$p[0], [int]$p[1])
}

function Assert-OnTop([int]$x, [int]$y, [string]$what) {
    $at = Get-DtwWindowAt -X $x -Y $y
    if ($at.root_pid -ne $script:appPid) {
        Fail "point $x,$y for '$what' is over pid $($at.root_pid) ($($at.root_class)), not the workspace ($script:appPid)"
    }
}

function Click-Control([string]$name, [string]$type = $null) {
    $c = Control $name $type
    $pt = Point $c.center
    Assert-OnTop $pt[0] $pt[1] $name
    $r = Invoke-DtwClick -X $pt[0] -Y $pt[1] -Button left
    if (-not $r.ok) { Fail "click on '$name' failed: $($r.error)" }
    Say "clicked '$name' at $($pt[0]),$($pt[1]) (window under point: $($r.on_top_at_point))"
}

function Click-Point([int]$x, [int]$y, [string]$what) {
    Assert-OnTop $x $y $what
    $r = Invoke-DtwClick -X $x -Y $y -Button left
    if (-not $r.ok) { Fail "click at $x,$y ($what) failed: $($r.error)" }
    Say "clicked $what at $x,$y"
}

function Timeline-TrackPoint([int]$rowFromTop) {
    $canvas = Control 'TIMELINE CANVAS' 'Pane'
    $parts = $canvas.rect -split '[, x]+' | Where-Object { $_ -ne '' }
    $dpi = [double](Get-DtwWindow -Pid $script:appPid).target_dpi
    $scale = $dpi / 96.0
    # TrackRows orders the highest video index first.  The ruler is 28 logical pixels high,
    # followed by four pixels of padding, then 58-pixel rows with three pixels between them.
    $x = ([int]($parts[0])) + [int][Math]::Round(28 * $scale)
    $y = ([int]($parts[1])) + [int][Math]::Round((28 + 4 + 29 + (($rowFromTop - 1) * 61)) * $scale)
    return @($x, $y)
}

function History-Depth {
    $c = (Controls) | Where-Object { $_.name -like 'undo *' } | Select-Object -First 1
    if (-not $c) { return -1 }
    if ($c.name -match 'undo (\d+)') { return [int]$Matches[1] }
    return -1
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
    Say "captured $name ($($shot.png_size))"
}

# ------------------------------------------------------------------ launch

Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 400
if (Test-Path $project) { Remove-Item $project -Force }

$launch = Start-DtwApp -Path $exe -AppArguments @('--workspace', $project) -TimeoutMs 40000
if (-not $launch.ok) { Fail "the workspace did not open: $($launch.error)" }
$script:appPid = $launch.launched_pid
Say "workspace pid $($launch.launched_pid), hwnd $($launch.target_hwnd), rect $($launch.target_rect)"
$script:wsHwnd = $launch.target_hwnd

$fg = Get-DtwWindow -Pid $script:appPid
Say "foreground=$($fg.is_foreground) dpi=$($fg.target_dpi) awareness=per-monitor"
$rectParts = $launch.target_rect -split '[ ,x]+'
$script:winX = [int]$rectParts[0]
$script:winY = [int]$rectParts[1]
Capture 'ws-02-empty.png'

# ------------------------------------------------------------------ import through the dialog

# One dialog per file: the file-name field is focused with a real click and filled with real
# keystrokes, because a ValuePattern write left the dialog's own selection untouched and Open
# imported whatever happened to be highlighted.
function Import-One([string]$path, [int]$expectedItems) {
    Click-Control 'Import media*' 'Button'

    # The Win32 file dialog is an owned #32770 window: window enumeration finds it, UI Automation's
    # root children do not, so it is located by handle and then addressed by that handle.
    Wait-For {
        $script:dlgWin = Find-DtwWindow -Title 'Import media'
        $script:dlgWin.target_found
    } 'the import dialog to appear' 10000
    $hwnd = $script:dlgWin.target_hwnd
    Say "import dialog: hwnd $hwnd rect $($script:dlgWin.target_rect)"

    $dlg = Get-DtwControls -Hwnd $hwnd
    if (-not $dlg.ok) { Fail "UI Automation could not read the import dialog: $($dlg.error)" }
    $field = $dlg.controls | Where-Object { $_.type -eq 'Edit' -and $_.automation_id -eq '1148' } | Select-Object -First 1
    if (-not $field) { Fail 'the import dialog has no file-name field' }

    $pt = Point $field.center
    Assert-OnTop $pt[0] $pt[1] 'file name field'
    Invoke-DtwClick -X $pt[0] -Y $pt[1] -Button left | Out-Null
    Send-DtwKey -Combo 'CTRL+A' | Out-Null
    $typed = Send-DtwKey -Text $path
    if (-not $typed.ok) { Fail "could not type the path: $($typed.error)" }
    Say "typed $([System.IO.Path]::GetFileName($path)) into the file-name field"
    Start-Sleep -Milliseconds 250

    $after = Get-DtwControls -Hwnd $hwnd
    $readback = ($after.controls | Where-Object { $_.type -eq 'Edit' -and $_.automation_id -eq '1148' } | Select-Object -First 1).value
    Say "file-name field now reads: $readback"
    if ($readback -ne $path) { Say 'WARNING: the field text does not match the path exactly; pressing Enter anyway' }
    Capture ('ws-03a-import-dialog-' + [System.IO.Path]::GetFileNameWithoutExtension($path) + '.png')

    Send-DtwKey -Vk '0x0D' | Out-Null
    Say 'pressed Enter'
    try {
        Wait-For { @((Controls) | Where-Object { $_.type -eq 'ListItem' }).Count -ge $expectedItems } "$expectedItems media item(s) in the library" 60000
    }
    catch {
        Capture 'ws-fail-after-enter.png'
        $still = Find-DtwWindow -Title 'Import media'
        Say "dialog still open: $($still.target_found)"
        throw
    }

    Say "library now holds $expectedItems item(s)"
}

$index = 0
foreach ($file in $media) {
    $index++
    Import-One $file $index
}

$items = (Controls) | Where-Object { $_.type -eq 'ListItem' }
Say ('library: ' + (($items | ForEach-Object { $_.name }) -join ' | '))
Capture 'ws-03-imported.png'

# ------------------------------------------------------------------ place clips

$undo = History-Depth
Say "history depth after import: $undo"

function Add-Selected([string]$label) {
    $before = History-Depth
    Wait-For { (Control 'Add to timeline' 'Button').enabled } "the add button to become enabled for $label" 6000
    Click-Control 'Add to timeline' 'Button'
    Wait-For { (History-Depth) -gt $before } "history to record '$label'"
    Say "$label placed (history $before -> $(History-Depth))"
}

$items = (Controls) | Where-Object { $_.type -eq 'ListItem' }
Click-Control $items[0].name 'ListItem'
Add-Selected 'seqA on V1'

$items = (Controls) | Where-Object { $_.type -eq 'ListItem' }
Click-Control $items[1].name 'ListItem'
Add-Selected 'seqB on V1'

# V2: derive the first visible track row from the actual timeline bounds.  The former fixed y=650
# point was above the canvas after the redesigned workspace moved the timeline lower in the window.
$v2 = Timeline-TrackPoint 1
Click-Point $v2[0] $v2[1] 'V2 track header'
Start-Sleep -Milliseconds 300
$items = (Controls) | Where-Object { $_.type -eq 'ListItem' }
Click-Control $items[2].name 'ListItem'
Add-Selected 'seqC on V2'

Capture 'ws-04-three-clips.png'

# Save so the document can be checked on disk, then report.
Click-Control 'Save*' 'Button'
Wait-For { Test-Path $project } 'the project file to be written'
Start-Sleep -Milliseconds 500
$doc = Get-Content $project -Raw | ConvertFrom-Json
Say ("saved: tracks=" + $doc.tracks.Count + " clips=" + (($doc.tracks | ForEach-Object { $_.clips.Count }) -join '/'))
if ($doc.tracks[0].clips.Count -ne 2 -or $doc.tracks[1].clips.Count -ne 1) {
    Fail 'expected two clips on V1 and one clip on V2 after track selection'
}
foreach ($t in $doc.tracks) {
    foreach ($c in $t.clips) {
        Say ("  {0} {1} start={2}us in={3}us dur={4}us" -f $t.name, $c.name, $c.timeline_start_us, $c.source_in_us, $c.source_duration_us)
    }
}
Write-Host "PHASE A OK"
