# Requires: powershell -NoProfile -File run.ps1
# Launches the Milestone C workspace on a project and three real media files, then captures it.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
Import-Module (Join-Path $repo 'tools\DesktopTools.psm1') -Force

$poc = 'C:\Users\hazel\Downloads\REA VIDEO EDITOR POC'
$exe = Join-Path $poc 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$project = Join-Path $poc 'samples\milestone-c\acceptance.reatl'
$media = @(
    (Join-Path $poc 'media\sequence\seqA_1280x720_red.mp4'),
    (Join-Path $poc 'media\sequence\seqB_854x480_blue.mp4'),
    (Join-Path $poc 'media\sequence\seqC_480x640_green.mp4')
)
$out = Join-Path $poc 'docs\workspace'

Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300

$launch = Start-DtwApp -Path $exe -AppArguments (@('--workspace', $project) + $media) -TimeoutMs 40000
Write-Host ("launch: ok={0} pid={1} hwnd={2} appeared={3}" -f $launch.ok, $launch.launched_pid, $launch.target_hwnd, $launch.window_appeared)

Start-Sleep -Seconds 8
$find = Find-DtwWindow -Pid $launch.launched_pid
Write-Host ("find: title={0} rect={1} hwnd={2}" -f $find.target_title, $find.target_rect, $find.target_hwnd)

$shot = Save-DtwCapture -Out (Join-Path $out 'ws-01-launched.png')
Write-Host ("capture: ok={0} size={1} matches_physical={2}" -f $shot.ok, $shot.png_size, $shot.matches_physical_screen)

# Crops for close inspection of panels that are too small to judge in a 1920x1080 frame.
$rect = $find.target_rect -split '[, x]+' | Where-Object { $_ -ne '' }
Save-DtwCapture -Crop '240,190,310,420' -Out (Join-Path $out 'ws-crop-media.png') | Out-Null
Save-DtwCapture -Crop '1380,150,300,430' -Out (Join-Path $out 'ws-crop-inspector.png') | Out-Null

$fg = Get-DtwWindow -Pid $launch.launched_pid
Write-Host ("window: rect={0} dpi={1} foreground={2}" -f $fg.target_rect, $fg.target_dpi, $fg.is_foreground)

$controls = Get-DtwControls -Title 'REA Video Trim - Workspace'
Write-Host ("uia: ok={0} count={1}" -f $controls.ok, $controls.control_count)
if ($controls.controls) {
    $controls.controls | Where-Object { $_.type -in @('List','ListItem','Edit','Button','CheckBox','Spinner','Text') } |
        Select-Object -First 40 automation_id, type, name, value, center |
        Format-Table -AutoSize | Out-String -Width 220 | Write-Host
}
