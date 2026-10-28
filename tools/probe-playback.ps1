# probe-playback.ps1 - what the transport does on a first play and on a second one.
#
# The Mission 003 acceptance run reaches the end of the sequence within about two seconds of starting a
# playback that follows an earlier one. This probe reduces that to the smallest reproduction: play from
# the start, sample the status while it runs, pause, play again, and sample again. The two runs are
# printed side by side so a first playback that behaves and a second one that jumps can be compared
# without the acceptance run's other steps in the way.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\probe-playback.ps1
param(
    [string]$Project = 'samples\milestone3\layered.reatl',
    [int]$Samples = 6,
    [int]$IntervalMs = 400
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $root 'tools\DesktopTools.psm1') -Force

$exe = Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$title = 'REA Video Trim - Workspace'

function Transport {
    $controls = Get-DtwControls -Title $title
    $button = $controls.controls | Where-Object { $_.name -eq 'Play' -or $_.name -eq 'Pause' } | Select-Object -First 1
    $status = $controls.controls | Where-Object { $_.name -match '^(playing|paused at|preview|the audio)' } | Select-Object -First 1
    return [pscustomobject]@{
        Button = if ($button) { $button.name } else { 'none' }
        Center = if ($button) { $button.center } else { '' }
        Status = if ($status) { $status.name } else { '' }
    }
}

# Clicked by position, not by label: the label is exactly what is in doubt, and a name-based read of the
# whole window costs seconds here (~6 s for this window against ~0.7 s attached by handle), which is long
# enough to miss a state that lasts as long as a playback.
function Click-Transport {
    $t = Transport
    if (-not $t.Center) { throw 'no transport control was found' }
    $p = $t.Center -split ','
    $at = Get-DtwWindowAt -X ([int]$p[0]) -Y ([int]$p[1])
    if (-not $at.root_process) { throw "nothing under $($t.Center)" }
    $click = Invoke-DtwClick -X ([int]$p[0]) -Y ([int]$p[1]) -Button left
    if (-not $click.ok) { throw "click: $($click.error)" }
    Write-Host ("  clicked the transport at {0} (it read '{1}')" -f $t.Center, $t.Button)
}

function Sample([string]$what) {
    for ($i = 1; $i -le $Samples; $i++) {
        Start-Sleep -Milliseconds $IntervalMs
        $t = Transport
        Write-Host ("  {0} +{1,4} ms  transport={2,-5} {3}" -f $what, ($i * $IntervalMs), $t.Button, $t.Status)
    }
}

$app = Start-DtwApp -Path $exe -AppArguments @('--workspace', (Join-Path $root $Project))
if (-not $app.ok) { throw "could not launch the workspace: $($app.error)" }
Start-Sleep -Seconds 3

try {
    Step-DtwActivate -Title $title | Out-Null
    Write-Host '--- first playback ---'
    Click-Transport
    Sample 'play 1'
    Click-Transport
    Start-Sleep -Milliseconds 700

    Write-Host '--- second playback from the start ---'
    $toStart = (Get-DtwControls -Title $title).controls | Where-Object { $_.name -eq '|<' } | Select-Object -First 1
    if (-not $toStart) { throw 'no |< control was found' }
    $sp = $toStart.center -split ','
    $null = Invoke-DtwClick -X ([int]$sp[0]) -Y ([int]$sp[1]) -Button left
    Start-Sleep -Milliseconds 600
    $before = Transport
    Write-Host ("  before  transport={0,-5} {1}" -f $before.Button, $before.Status)
    Click-Transport
    Sample 'play 2'
}
finally {
    $null = Close-DtwWindow -Title $title
    Start-Sleep -Milliseconds 500
    Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}
