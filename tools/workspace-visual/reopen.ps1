# Reopens the saved acceptance project (no imports) and captures it, to check that a reload restores
# the timeline and that the monitor decodes a frame at the playhead.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
Import-Module (Join-Path $repo 'tools\DesktopTools.psm1') -Force

$poc = 'C:\Users\hazel\Downloads\REA VIDEO EDITOR POC'
$exe = Join-Path $poc 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$project = Join-Path $poc 'samples\milestone-c\acceptance.reatl'
$out = Join-Path $poc 'docs\workspace'
$TITLE = 'REA Video Trim - Workspace'

Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

$launch = Start-DtwApp -Path $exe -AppArguments @('--workspace', $project) -TimeoutMs 40000
if (-not $launch.ok) { throw "launch failed: $($launch.error)" }
Write-Host ("pid={0} rect={1}" -f $launch.launched_pid, $launch.target_rect)
Start-Sleep -Seconds 5

$shot = Save-DtwCapture -Out (Join-Path $out 'ws-05-reloaded.png')
Write-Host ("capture: {0} {1}" -f $shot.ok, $shot.png_size)

# Crop the program monitor so the decoded frame is visible at full detail.
Save-DtwCapture -Crop '545,180,730,420' -Out (Join-Path $out 'ws-crop-monitor.png') | Out-Null
Save-DtwCapture -Crop '242,580,1440,260' -Out (Join-Path $out 'ws-crop-timeline.png') | Out-Null

$c = Get-DtwControls -Title $TITLE
$c.controls | Where-Object { $_.name -like '00:*' -or $_.name -like 'zoom*' } |
    Select-Object name, center | Format-Table -AutoSize | Out-String -Width 140 | Write-Host
