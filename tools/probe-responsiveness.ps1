# probe-responsiveness.ps1 - how long does a toolbar command take while the monitor is decoding?
#
# The Mission 003 acceptance check times one command per run. This probe repeats it, so a marginal
# single reading can be read as a distribution instead of a verdict.
#
# The measuring instrument is one process watching the zoom label every 25 ms (uiaprobe poll). It
# matters that it is cheap and constant-cost: re-reading every control in the window per sample costs
# ~0.7 s by handle and ~6 s by window name, which previously turned a repaint into an apparent
# 12-18 second stall. It is still an observer - UI Automation is answered on the application's UI
# thread, so a 25 ms watch asks it 40 questions a second while playback is compositing frames.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\probe-responsiveness.ps1 [-Runs 3] [-IntervalMs 25]
#
# -IntervalMs is how often the watch asks the application for the label. Comparing runs at 25 ms and
# at 250 ms is how the observer's own cost is separated from the application's answer time.

param(
    [string]$Project,
    [int]$Runs = 3,
    [int]$IntervalMs = 25
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $root 'tools\DesktopTools.psm1') -Force

$exe = Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
if (-not $Project) { $Project = Join-Path $root 'samples\milestone3\layered.reatl' }
$title = 'REA Video Trim - Workspace'

function Controls { (Get-DtwControls -Hwnd $script:hwnd).controls }

function Ctrl([string]$name) {
    $c = (Controls) | Where-Object { $_.name -eq $name } | Select-Object -First 1
    if (-not $c) { throw "no '$name' control" }
    return $c
}

function ZoomPps {
    $c = (Controls) | Where-Object { $_.name -match '^zoom ([0-9.]+) px/s' } | Select-Object -First 1
    if ($c -and $c.name -match 'zoom ([0-9.]+) px/s') { return [double]::Parse($Matches[1], [System.Globalization.CultureInfo]::InvariantCulture) }
    return 0
}

function Click-Point([int]$x, [int]$y, [string]$what) {
    Step-DtwActivate -Hwnd $script:hwnd | Out-Null
    $r = Invoke-DtwClick -X $x -Y $y -Button left
    if (-not $r.ok) { throw "click '$what' failed: $($r.error)" }
}

Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

$launch = Start-DtwApp -Path $exe -AppArguments @('--workspace', $Project) -TimeoutMs 40000
if (-not $launch.ok) { throw "launch failed: $($launch.error)" }
$script:hwnd = $launch.target_hwnd
$pid0 = $launch.launched_pid
Write-Host ("launched pid {0}, window {1}" -f $pid0, $script:hwnd)

$latencies = @()
try {
    Start-Sleep -Seconds 3
    Step-DtwActivate -Hwnd $script:hwnd | Out-Null

    $play = Ctrl 'Play'
    $pp = $play.center -split ','
    $zoomIn = Ctrl '+'
    $zp = $zoomIn.center -split ','

    # Start from the fit view so each zoom-in click has room to change the label.
    Click-Point ([int]($zp[0])) ([int]($zp[1])) 'zoom in (setup)'
    Start-Sleep -Milliseconds 300

    Click-Point ([int]($pp[0])) ([int]($pp[1])) 'Play'
    Start-Sleep -Milliseconds 700
    Write-Host ("playing; polling every {0} ms" -f $IntervalMs)

    for ($run = 1; $run -le $Runs; $run++) {
        $before = ZoomPps
        $watch = Start-DtwControlWatch -Hwnd $script:hwnd -NamePrefix 'zoom' -TimeoutMs 8000 -IntervalMs $IntervalMs
        if (-not $watch.ok) { throw "the watch did not arm: $($watch.error)" }

        $sentUtc = [DateTime]::UtcNow
        $click = Invoke-DtwClick -X ([int]($zp[0])) -Y ([int]($zp[1])) -Button left
        $returnedUtc = [DateTime]::UtcNow
        if (-not $click.ok) { throw "the click failed: $($click.error)" }

        $result = Wait-DtwControlWatch -Watch $watch
        if (-not $result.changed) { throw 'the zoom label never changed' }
        $latency = ($result.changed_at - $sentUtc).TotalMilliseconds
        $injection = ($returnedUtc - $sentUtc).TotalMilliseconds
        $latencies += $latency
        Write-Host ("run {0}: '{1}' -> '{2}'   answered {3:0} ms after the click  (injection {4:0} ms, {5} samples)" -f `
            $run, $result.first_value, $result.last_value, $latency, $injection, $result.samples)
    }

    Click-Point ([int]($pp[0])) ([int]($pp[1])) 'Pause'
    # Wait for the pause to be acknowledged: the summary line is written when the loop stops, and the
    # tracing hook writes its file at that point.
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline) {
        $statusLabel = (Controls) | Where-Object { $_.name -match '^(paused at|playing|preparing)' } | Select-Object -First 1
        if ($statusLabel -and $statusLabel.name -match '^paused at') { break }
        Click-Point ([int]($pp[0])) ([int]($pp[1])) 'Pause'
        Start-Sleep -Milliseconds 600
    }

    Write-Host ''
    Write-Host ("latency ms: " + (($latencies | ForEach-Object { [Math]::Round($_, 0) }) -join ', ') +
                ("  (min {0:0}, mean {1:0}, max {2:0})" -f ($latencies | Measure-Object -Minimum).Minimum,
                                                          ($latencies | Measure-Object -Average).Average,
                                                          ($latencies | Measure-Object -Maximum).Maximum))
    $status = (Controls) | Where-Object { $_.name -match '^(paused at|playing)' } | Select-Object -First 1
    if ($status) { Write-Host ("playback status: " + $status.name) }
    Write-Host ('ui trace: ' + (Join-Path (Get-Location) 'ui-trace.log'))
}
finally {
    $close = Close-DtwWindow -Hwnd $script:hwnd
    if (-not $close.ok) { Stop-Process -Id $pid0 -Force -ErrorAction SilentlyContinue }
}
