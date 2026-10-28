# probe-transport.ps1 - does the Play button start playback, and where does it think it is?
#
# The Mission 003 acceptance run clicks Play at the position UI Automation reports for that control and
# then looks for a 'Pause' control. When that fails, the two candidates are a click that missed and a
# transport that did not start, and they need different fixes, so this probe prints both:
#
#   * the window rectangle and the Play button's reported centre before and after a resize,
#   * which window actually owns the pixel at that centre (a hit-test, not an assumption),
#   * the transport label and the status message before the click and one second after it.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\probe-transport.ps1
param(
    [string]$Project = 'samples\milestone3\layered.reatl',
    [switch]$Resize
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $root 'tools\DesktopTools.psm1') -Force

$exe = Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$title = 'REA Video Trim - Workspace'

function Zoom-Label {
    $controls = Get-DtwControls -Title $title
    $zoom = $controls.controls | Where-Object { $_.name -match 'zoom \d+ px/s' } | Select-Object -First 1
    if ($zoom) { return $zoom.name }

    return ''
}

function Report([string]$label) {
    $controls = Get-DtwControls -Title $title
    if (-not $controls.ok) { Write-Host ("$label : UI Automation could not read the window: " + $controls.error); return }
    $play = $controls.controls | Where-Object { $_.name -eq 'Play' -or $_.name -eq 'Pause' } | Select-Object -First 1
    $status = $controls.controls | Where-Object { $_.name -match '^(playing|paused at|preview|audio)' } | Select-Object -First 1
    $rect = (Get-DtwWindow -Title $title).target_rect
    Write-Host ("{0,-12} window={1}  transport='{2}' at {3}  status='{4}'" -f $label, $rect, $play.name, $play.center, $(if ($status) { $status.name } else { '' }))
    return $play
}

$app = Start-DtwApp -Path $exe -AppArguments @('--workspace', (Join-Path $root $Project))
if (-not $app.ok) { throw "could not launch the workspace: $($app.error)" }
Start-Sleep -Seconds 3

try {
    Step-DtwActivate -Title $title | Out-Null
    $play = Report 'before'
    if (-not $play) { throw 'no transport control was found' }

    $p = $play.center -split ','
    $at = Get-DtwWindowAt -X ([int]$p[0]) -Y ([int]$p[1])
    Write-Host ("hit-test at {0}: pid={1} class={2}" -f $play.center, $at.root_pid, $at.root_class)
    Write-Host ("application pid : {0}" -f $app.launched_pid)

    $click = Invoke-DtwClick -X ([int]$p[0]) -Y ([int]$p[1]) -Button left
    Write-Host ("click ok={0} on_top_at_point={1}" -f $click.ok, $click.on_top_at_point)
    Start-Sleep -Milliseconds 1000
    [void](Report 'after click')

    if ($Resize) {
        $r = (Get-DtwWindow -Title $title).target_rect -split '[ ,x]+'
        $x = [int]$r[0]; $y = [int]$r[1]; $w = [int]$r[2]; $h = [int]$r[3]
        $corner = ("{0},{1}" -f ($x + $w - 1), ($y + $h - 1))
        Invoke-DtwDrag -From $corner -To ("{0},{1}" -f ($x + 1200 - 1), ($y + 740 - 1)) -Button left -Steps 12 | Out-Null
        Start-Sleep -Milliseconds 800
        $play2 = Report 'after resize'
        $p2 = $play2.center -split ','
        $at2 = Get-DtwWindowAt -X ([int]$p2[0]) -Y ([int]$p2[1])
        Write-Host ("hit-test at {0}: pid={1} class={2}" -f $play2.center, $at2.root_pid, $at2.root_class)
        $click2 = Invoke-DtwClick -X ([int]$p2[0]) -Y ([int]$p2[1]) -Button left
        Write-Host ("click ok={0} on_top_at_point={1}" -f $click2.ok, $click2.on_top_at_point)
        Start-Sleep -Milliseconds 1000
        [void](Report 'after resize click')

        # The acceptance step clicks the zoom-in control while frames decode and waits for the zoom
        # label to change. Print that control's position and the label either side of the click.
        $zoomBefore = Zoom-Label
        $plus = (Get-DtwControls -Title $title).controls | Where-Object { $_.name -eq '+' } | Select-Object -First 1
        if (-not $plus) { Write-Host 'no + control was found'; return }
        $pp = $plus.center -split ','
        $at3 = Get-DtwWindowAt -X ([int]$pp[0]) -Y ([int]$pp[1])
        Write-Host ("+ control at {0}; hit-test pid={1} class={2}" -f $plus.center, $at3.root_pid, $at3.root_class)
        $click3 = Invoke-DtwClick -X ([int]$pp[0]) -Y ([int]$pp[1]) -Button left
        Write-Host ("+ click ok={0} on_top_at_point={1}" -f $click3.ok, $click3.on_top_at_point)
        Start-Sleep -Milliseconds 900
        $zoomAfter = Zoom-Label
        Write-Host ("zoom label: '{0}' -> '{1}'" -f $zoomBefore, $zoomAfter)
        [void](Report 'after zoom click')
    }
}
finally {
    $null = Close-DtwWindow -Title $title
    Start-Sleep -Milliseconds 500
    Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}
