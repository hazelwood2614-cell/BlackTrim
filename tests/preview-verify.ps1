<#
preview-verify.ps1 - Milestone B project preview, driven through the real window.

The preview is a UI feature, so it is checked from outside the process: the fixture project is opened
with --preview-project, then the window is driven with UI Automation (element discovery, RangeValue on
the seek bar) and BM_CLICK on the real buttons. What the picture shows is read back from PrintWindow
captures - the centre pixel at a clip, at a gap, and at the second clip - so "it previews" means the
right frame was on screen, not that a label said so.

Usage: powershell -ExecutionPolicy Bypass -File tests\preview-verify.ps1 [-AppExe <path>]
#>

param(
    [string]$AppExe = '',
    [ValidateRange(1, 300)][int]$ProxyTimeoutSeconds = 120
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$inv = [System.Globalization.CultureInfo]::InvariantCulture

$root = Split-Path -Parent $PSScriptRoot
$exe = if ($AppExe) { (Resolve-Path -LiteralPath $AppExe).Path } else { Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe' }
$project = Join-Path $root 'samples\milestone-B-sequence.reatl'
$shotDir = Join-Path $root 'docs\gui'
$reportDir = Join-Path $root 'reports'
$logDir = Join-Path $root 'logs'
foreach ($d in @($shotDir, $reportDir, $logDir)) { New-Item -ItemType Directory -Force -Path $d | Out-Null }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logPath = Join-Path $logDir "preview-verify-$stamp.log"
$script:steps = @()

function Log([string]$text) {
    Write-Host $text
    Add-Content -LiteralPath $logPath -Value $text
}

function Add-Step {
    param([string]$Id, [string]$Action, [string]$Observed, [bool]$Pass, [string]$Note = '')
    $script:steps += [pscustomobject]@{ id = $Id; action = $Action; observed = $Observed; pass = $Pass; note = $Note }
    $mark = if ($Pass) { 'PASS' } else { 'FAIL' }
    Log ("[{0}] {1}  {2}" -f $mark, $Id, $Action)
    Log ("        observed: {0}" -f $Observed)
    if ($Note) { Log ("        note    : {0}" -f $Note) }
}

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms

if (-not ('ReaPreviewNative' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ReaPreviewNative {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hWnd, out RECT rect);
    public struct RECT { public int Left, Top, Right, Bottom; }
    public const uint BM_CLICK = 0x00F5;
    public const uint WM_CLOSE = 0x0010;
    public const uint WM_KEYDOWN = 0x0100;
    public const uint WM_MOUSEMOVE = 0x0200;
    public const uint WM_LBUTTONDOWN = 0x0201;
    public const uint WM_LBUTTONUP = 0x0202;
    public const int VK_HOME = 0x24;
}
'@
}

$CT_WINDOW = [System.Windows.Automation.ControlType]::Window
$CT_BUTTON = [System.Windows.Automation.ControlType]::Button
$CT_TEXT = [System.Windows.Automation.ControlType]::Text
$CT_SLIDER = [System.Windows.Automation.ControlType]::Slider

function Get-WindowByPid([int]$processId, [string]$titleLike, [int]$timeoutMs = 20000) {
    $deadline = (Get-Date).AddMilliseconds($timeoutMs)
    while ((Get-Date) -lt $deadline) {
        $cond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $processId)),
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, $CT_WINDOW)))
        $wins = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
        foreach ($w in $wins) {
            if ($w.Current.Name -like $titleLike) { return $w }
        }
        Start-Sleep -Milliseconds 200
    }
    return $null
}

function Find-All($root, $controlType) {
    try {
        $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, $controlType)
        return $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $c)
    }
    catch { return @() }
}

function Find-ByName($root, $controlType, [string]$name) {
    foreach ($e in (Find-All $root $controlType)) {
        if ($e.Current.Name -eq $name) { return $e }
    }
    return $null
}

function Send-ButtonClick($element, [string]$what) {
    $hwnd = [IntPtr]$element.Current.NativeWindowHandle
    if ($hwnd -eq [IntPtr]::Zero) { throw "No window handle for '$what'." }
    [void][ReaPreviewNative]::PostMessage($hwnd, [ReaPreviewNative]::BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero)
    Log ("  clicked (BM_CLICK): {0}" -f $what)
    Start-Sleep -Milliseconds 300
}

# The status and timecode labels are read back by their own text, so the check reflects what the
# window actually displays.
# Returns an always-array: PowerShell unrolls a one-element array on return, and indexing that
# string yields a single character instead of the label.
function Get-Labels($window, [string]$prefixLike) {
    $found = @()
    foreach ($t in (Find-All $window $CT_TEXT)) {
        if ($t.Current.Name -like $prefixLike) { $found += $t.Current.Name }
    }
    return , $found
}

function Wait-Label($window, [string]$prefixLike, [int]$timeoutMs = 25000) {
    $deadline = (Get-Date).AddMilliseconds($timeoutMs)
    while ((Get-Date) -lt $deadline) {
        $labels = Get-Labels $window $prefixLike
        if ($labels.Count -gt 0) { return $labels[0] }
        Start-Sleep -Milliseconds 250
    }
    return $null
}

function Get-FrameFromTimecode($window) {
    $labels = Get-Labels $window 'timecode:*'
    if ($labels.Count -eq 0) { return $null }
    if ($labels[0] -match 'frame\s+(\d+)\s*/\s*(\d+)') {
        return [pscustomobject]@{ Index = [int]$Matches[1]; Total = [int]$Matches[2]; Text = $labels[0] }
    }
    return $null
}

# PrintWindow of the whole window, then a coarse sample of the picture area. The layout above the
# picture is fixed (toolbar 44 + header 28 + seek 34), so everything below 40% of the height is
# picture; sampling a grid there avoids depending on a single pixel.
function Get-PictureSample($window, [string]$fileName) {
    $hwnd = [IntPtr]$window.Current.NativeWindowHandle
    $rect = $window.Current.BoundingRectangle
    $w = [int]$rect.Width; $h = [int]$rect.Height
    if ($w -le 0 -or $h -le 0) { return $null }
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    $ok = [ReaPreviewNative]::PrintWindow($hwnd, $hdc, 2)
    $g.ReleaseHdc($hdc)
    $g.Dispose()
    if (-not $ok) { $bmp.Dispose(); return $null }

    if ($fileName) {
        $path = Join-Path $shotDir $fileName
        $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
        Log ("  captured: {0} ({1}x{2})" -f $path, $w, $h)
    }

    $centre = $bmp.GetPixel([int]($w * 0.5), [int]($h * 0.62))
    $sumR = 0; $sumG = 0; $sumB = 0; $n = 0
    foreach ($fy in @(0.45, 0.55, 0.65, 0.75, 0.85)) {
        foreach ($fx in @(0.2, 0.35, 0.5, 0.65, 0.8)) {
            $p = $bmp.GetPixel([int]($w * $fx), [int]($h * $fy))
            $sumR += $p.R; $sumG += $p.G; $sumB += $p.B; $n++
        }
    }
    $bmp.Dispose()
    return [pscustomobject]@{
        CentreR = $centre.R; CentreG = $centre.G; CentreB = $centre.B
        MeanR   = $sumR / $n; MeanG = $sumG / $n; MeanB = $sumB / $n
    }
}

function Get-PictureHash($window) {
    $hwnd = [IntPtr]$window.Current.NativeWindowHandle
    $rect = $window.Current.BoundingRectangle
    $w = [int]$rect.Width; $h = [int]$rect.Height
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    $ok = [ReaPreviewNative]::PrintWindow($hwnd, $hdc, 2)
    $g.ReleaseHdc($hdc)
    $g.Dispose()
    if (-not $ok) { $bmp.Dispose(); return '' }
    # Only the picture band counts: the labels and timecode change text constantly while playing.
    $sum = 0L
    for ($y = [int]($h * 0.45); $y -lt [int]($h * 0.9); $y += 7) {
        for ($x = [int]($w * 0.15); $x -lt [int]($w * 0.85); $x += 7) {
            $p = $bmp.GetPixel($x, $y)
            $sum = ($sum + $p.R * 3 + $p.G * 5 + $p.B * 7) % 1000000007
        }
    }
    $bmp.Dispose()
    return [string]$sum
}

# Seeking is done the way a person does it: Home to rewind, then a real left-button drag on the seek
# bar. The WinForms track bar reports a ValuePattern but rejects every SetValue, so UI Automation
# cannot drive it - posted mouse and key messages can, and they exercise the same code path a user
# does (Scroll/ValueChanged, the app's debounce, then a rendered frame).
function Set-Seek($window, [double]$seconds, [double]$duration) {
    $slider = $null
    foreach ($e in (Find-All $window $CT_SLIDER)) { $slider = $e; break }
    if (-not $slider) { throw 'The seek bar was not found.' }

    $hwnd = [IntPtr]$slider.Current.NativeWindowHandle
    [void][ReaPreviewNative]::PostMessage($hwnd, [ReaPreviewNative]::WM_KEYDOWN, [IntPtr][ReaPreviewNative]::VK_HOME, [IntPtr]::Zero)
    Start-Sleep -Milliseconds 350

    $rect = New-Object ReaPreviewNative+RECT
    [void][ReaPreviewNative]::GetClientRect($hwnd, [ref]$rect)
    $width = $rect.Right - $rect.Left
    $cy = [int](($rect.Bottom - $rect.Top) / 2)
    $fraction = [math]::Min(1.0, [math]::Max(0.0, $seconds / $duration))
    $targetX = [int]($width * $fraction)
    $startX = 10

    $down = [IntPtr](($cy -shl 16) -bor ($startX -band 0xFFFF))
    $move = [IntPtr](($cy -shl 16) -bor ($targetX -band 0xFFFF))
    [void][ReaPreviewNative]::PostMessage($hwnd, [ReaPreviewNative]::WM_LBUTTONDOWN, [IntPtr]1, $down)
    Start-Sleep -Milliseconds 120
    [void][ReaPreviewNative]::PostMessage($hwnd, [ReaPreviewNative]::WM_MOUSEMOVE, [IntPtr]1, $move)
    Start-Sleep -Milliseconds 160
    [void][ReaPreviewNative]::PostMessage($hwnd, [ReaPreviewNative]::WM_LBUTTONUP, [IntPtr]0, $move)
    Log ("  dragged the seek bar to x={0} of {1} (~{2:0.000} s)" -f $targetX, $width, $seconds)
    Start-Sleep -Milliseconds 1400   # debounce plus one decoded frame
}

Log '=================================================================='
Log 'Milestone B - project preview (window-driven verification)'
Log ("started : {0}" -f (Get-Date -Format 's'))
Log ("app     : {0}" -f $exe)
Log ("project : {0}" -f $project)
Log '=================================================================='

if (-not (Test-Path -LiteralPath $exe)) { throw "Application not found: $exe" }
if (-not (Test-Path -LiteralPath $project)) { throw "Fixture project not found: $project" }

$hashBefore = (Get-FileHash -LiteralPath $project -Algorithm SHA256).Hash
$app = Start-Process -FilePath $exe -ArgumentList @('--preview-project', ('"' + $project + '"')) -PassThru
try {
    $window = Get-WindowByPid $app.Id '*Project preview*' 25000
    if (-not $window) { throw 'The preview window did not appear within 25 s.' }
    [void][ReaPreviewNative]::ShowWindow([IntPtr]$window.Current.NativeWindowHandle, 9)
    [void][ReaPreviewNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    Start-Sleep -Milliseconds 600

    Add-Step -Id 'P01' -Action 'The preview window opens for a project passed on the command line' `
        -Observed ("title='{0}' pid={1}" -f $window.Current.Name, $app.Id) `
        -Pass ($window.Current.Name -like '*Project preview*')

    $ready = $null
    $proxyStatus = ''
    $deadline = (Get-Date).AddSeconds($ProxyTimeoutSeconds)
    while ((Get-Date) -lt $deadline -and -not $app.HasExited) {
        $labels = Get-Labels $window '*'
        $proxyStatus = ($labels -join ' | ')
        $ready = $labels | Where-Object { $_ -like 'ready*' } | Select-Object -First 1
        $playReady = Find-ByName $window $CT_BUTTON 'Play'
        if ($ready -and $playReady -and $playReady.Current.IsEnabled) { break }
        $ready = $null
        if ($labels | Where-Object { $_ -match '^(preview failed:|cannot preview:)' }) { break }
        Start-Sleep -Milliseconds 250
    }
    Add-Step -Id 'P02' -Action 'The proxy render finishes and the preview becomes ready' `
        -Observed ("timeout={0}s; labels='{1}'" -f $ProxyTimeoutSeconds, $proxyStatus) -Pass ([bool]$ready)
    if (-not $ready) { throw "Proxy did not become ready; dependent playback checks were not run. $proxyStatus" }

    $tc = Get-FrameFromTimecode $window
    Add-Step -Id 'P03' -Action 'The timecode reports the project length and frame rate' `
        -Observed ("'{0}'" -f $(if ($tc) { $tc.Text } else { '<none>' })) `
        -Pass ([bool]$tc -and $tc.Total -eq 300 -and $tc.Index -eq 0)

    # A drag lands the playhead near the requested time rather than exactly on it (the bar is 946 px
    # wide for 10 s, so one pixel is ~11 ms, and a posted drag lands within a few pixels); the frame is
    # asserted within six frames of the target and the picture is what actually proves the right
    # instant was rendered.
    $duration = $tc.Total / 30.0

    Set-Seek $window 3.0 $duration
    $tc3 = Get-FrameFromTimecode $window
    $shot3 = Get-PictureSample $window 'preview-01-overlap-3s.png'
    $greenOk = $shot3 -and ($shot3.CentreG -gt 60) -and ($shot3.CentreG -gt ($shot3.CentreR + 20)) -and ($shot3.CentreG -gt ($shot3.CentreB + 20))
    Add-Step -Id 'P04' -Action 'Seeking to ~3.000 s shows the composited frame for that instant' `
        -Observed ("frame={0}/{1}; centre=({2},{3},{4})" -f $tc3.Index, $tc3.Total, $shot3.CentreR, $shot3.CentreG, $shot3.CentreB) `
        -Pass ([bool]$tc3 -and [math]::Abs($tc3.Index - 90) -le 6 -and $greenOk) `
        -Note 'The portrait clip is on top at 3 s, so its green centre is what the monitor shows.'

    # The gap between the two V1 clips must read as black, not as a stale frame.
    Set-Seek $window 5.5 $duration
    $tcGap = Get-FrameFromTimecode $window
    $shotGap = Get-PictureSample $window 'preview-02-gap-5.5s.png'
    $gapBlack = $shotGap -and ($shotGap.MeanR -lt 12) -and ($shotGap.MeanG -lt 12) -and ($shotGap.MeanB -lt 12)
    Add-Step -Id 'P05' -Action 'A timeline gap previews as a black frame' `
        -Observed ("frame={0}; mean=({1:0.0},{2:0.0},{3:0.0})" -f $tcGap.Index, $shotGap.MeanR, $shotGap.MeanG, $shotGap.MeanB) `
        -Pass ([bool]$tcGap -and [math]::Abs($tcGap.Index - 165) -le 6 -and $gapBlack)

    Set-Seek $window 7.0 $duration
    $tc7 = Get-FrameFromTimecode $window
    $shot7 = Get-PictureSample $window 'preview-03-second-clip-7s.png'
    $blueOk = $shot7 -and ($shot7.CentreB -gt 120) -and ($shot7.CentreB -gt ($shot7.CentreR + 50))
    Add-Step -Id 'P06' -Action 'Seeking past the gap shows the second clip' `
        -Observed ("frame={0}; centre=({1},{2},{3})" -f $tc7.Index, $shot7.CentreR, $shot7.CentreG, $shot7.CentreB) `
        -Pass ([bool]$tc7 -and [math]::Abs($tc7.Index - 210) -le 6 -and $blueOk)

    # Playback: the frames must change and the timecode must advance at the project's frame rate.
    Set-Seek $window 1.0 $duration
    $play = Find-ByName $window $CT_BUTTON 'Play'
    if (-not $play) { throw 'Play button not found.' }
    $before = Get-FrameFromTimecode $window
    $hashA = Get-PictureHash $window
    $playClock = [System.Diagnostics.Stopwatch]::StartNew()
    Send-ButtonClick $play 'Play'
    Start-Sleep -Milliseconds 1200
    $hashB = Get-PictureHash $window
    $during = Get-FrameFromTimecode $window
    $playClock.Stop()
    $elapsed = $playClock.Elapsed.TotalSeconds
    $advanced = if ($before -and $during) { $during.Index - $before.Index } else { -1 }
    $rate = if ($elapsed -gt 0) { $advanced / $elapsed } else { -1 }
    Add-Step -Id 'P07' -Action 'Playback advances the timecode and redraws the picture' `
        -Observed ("frame {0} -> {1} in {2:0.00} s ({3:0.0} fps); picture changed={4}" -f $before.Index, $during.Index, $elapsed, $rate, ($hashA -ne $hashB)) `
        -Pass ($advanced -gt 0 -and $rate -ge 20 -and $rate -le 40 -and $hashA -ne $hashB) `
        -Note 'The project is 30 fps; the band allows decoder start-up and the time a window capture takes.'

    $pause = Find-ByName $window $CT_BUTTON 'Pause'
    Send-ButtonClick $pause 'Pause'
    $pausedA = Get-FrameFromTimecode $window
    Start-Sleep -Milliseconds 700
    $pausedB = Get-FrameFromTimecode $window
    Add-Step -Id 'P08' -Action 'Pause stops the clock' `
        -Observed ("frame {0} then {1} after 0.7 s" -f $pausedA.Index, $pausedB.Index) `
        -Pass ($pausedA.Index -eq $pausedB.Index)

    # Playing from just before the end must report the end of the sequence rather than freeze silently.
    Set-Seek $window ($duration - 0.5) $duration
    Send-ButtonClick $play 'Play'
    $endLabel = $null
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        $hits = Get-Labels $window 'end of sequence*'
        if (@($hits).Count -gt 0) { $endLabel = $hits[0]; break }
        Start-Sleep -Milliseconds 250
    }
    Add-Step -Id 'P09' -Action 'Playback reports the end of the sequence' `
        -Observed ("status='{0}'" -f $endLabel) -Pass ([bool]$endLabel)

    # The project file must be untouched: the preview opens it read-only.
    $hashAfter = (Get-FileHash -LiteralPath $project -Algorithm SHA256).Hash
    Add-Step -Id 'P10' -Action 'Previewing does not modify the project file' `
        -Observed ("hash unchanged={0}" -f ($hashBefore -eq $hashAfter)) -Pass ($hashBefore -eq $hashAfter)

    $closeHwnd = [IntPtr]$window.Current.NativeWindowHandle
    [void][ReaPreviewNative]::PostMessage($closeHwnd, [ReaPreviewNative]::WM_CLOSE, [IntPtr]::Zero, [IntPtr]::Zero)
    $closed = $app.WaitForExit(10000)
    Start-Sleep -Milliseconds 500
    $left = @(Get-Process ffmpeg -ErrorAction SilentlyContinue)
    Add-Step -Id 'P11' -Action 'Closing the window stops the session and leaves no decoder behind' `
        -Observed ("closed={0}; exit code={1}; ffmpeg left={2}" -f $closed, $app.ExitCode, $left.Count) `
        -Pass ($closed -and $app.ExitCode -eq 0 -and $left.Count -eq 0)
}
catch {
    Add-Step -Id 'P-ABORT' -Action 'Complete all preview acceptance steps' -Observed $_.Exception.Message -Pass $false
    Log ('ABORT: ' + $_.Exception.Message)
}
finally {
    if (-not $app.HasExited) { $app.Kill() }
}

$passed = @($script:steps | Where-Object { $_.pass }).Count
$failed = @($script:steps | Where-Object { -not $_.pass }).Count
$result = if ($failed -eq 0) { 'PASS' } else { 'FAIL' }

Log ''
Log '=================================================================='
Log ("steps passed : {0}" -f $passed)
Log ("steps failed : {0}" -f $failed)
Log ("result       : {0}" -f $result)
Log '=================================================================='

$report = [pscustomobject]@{
    mission   = 'mission002-milestoneB-preview'
    generated = (Get-Date).ToString('o')
    result    = $result
    passed    = $passed
    failed    = $failed
    app       = $exe
    project   = $project
    method    = 'UI Automation for discovery and RangeValue; BM_CLICK for buttons; PrintWindow for pixels'
    steps     = $script:steps
}
$reportPath = Join-Path $reportDir 'preview.json'
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $reportPath -Encoding UTF8
Log ("report : {0}" -f $reportPath)
Log ("log    : {0}" -f $logPath)

exit $(if ($failed -eq 0) { 0 } else { 1 })
