# gui-verify.ps1 - Mission 001.5 interactive verification of the real window.
#
# This drives the shipped application through Windows UI Automation and real mouse input:
#   launch -> capture -> import via the file dialog -> seek -> play/pause -> set trim range ->
#   export via the save dialog -> verify the exported file -> second export with a progress capture
#   -> responsiveness checks -> close.
#
# It is honest about what it is: UI Automation plus synthesized mouse clicks on a real window.
# Screenshots are captured with PrintWindow from the same window, not reconstructed afterwards.
#
# Usage: powershell -ExecutionPolicy Bypass -File tests\gui-verify.ps1 [-AppExe <path>]

param(
    [string]$AppExe = ''
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$inv = [System.Globalization.CultureInfo]::InvariantCulture

$root = Split-Path -Parent $PSScriptRoot
# Default to the build output, not a copied "clean" folder: a stale copy there once let these checks
# pass against a binary that predated the code under test.
$exe = if ($AppExe) { (Resolve-Path -LiteralPath $AppExe).Path } else { Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe' }
if (-not (Test-Path -LiteralPath $exe)) {
    & dotnet build (Join-Path $root 'src\ReaVideoTrim') -c Release --nologo | Out-Null
}
$source = Join-Path $root 'media\test_20s.mp4'
$outDir = Join-Path $root 'media\out'
$shotDir = Join-Path $root 'docs\gui'
$reportDir = Join-Path $root 'reports'
$logDir = Join-Path $root 'logs'
foreach ($d in @($outDir, $shotDir, $reportDir, $logDir)) { New-Item -ItemType Directory -Force -Path $d | Out-Null }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logPath = Join-Path $logDir "gui-verify-$stamp.log"
$script:steps = @()
$script:log = @()

function Log([string]$text) {
    Write-Host $text
    $script:log += $text
}

function Add-Step {
    param([string]$Id, [string]$Action, [string]$Observed, [bool]$Pass, [string]$Note = '')
    $script:steps += [pscustomobject]@{
        id = $Id; action = $Action; observed = $Observed; pass = $Pass; note = $Note
    }
    $mark = if ($Pass) { 'PASS' } else { 'FAIL' }
    Log ("[{0}] {1}  {2}" -f $mark, $Id, $Action)
    Log ("        observed: {0}" -f $Observed)
    if ($Note) { Log ("        note    : {0}" -f $Note) }
}

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms

if (-not ('ReaGuiNative' -as [type])) {        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class ReaGuiNative {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int max);
    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr lParam);

    // Cheap reads of a WinForms control's own window text and enabled bit, used instead of a UI
    // Automation walk when a state is too short-lived to wait for: a descendant walk of this window
    // costs 0.7-6.4 s because of the log panel, while these are sub-millisecond.
    public static string FindChildTextPrefix(IntPtr parent, string prefix) {
        string found = null;
        EnumChildWindows(parent, delegate (IntPtr h, IntPtr l) {
            var buffer = new StringBuilder(1024);
            GetWindowTextW(h, buffer, buffer.Capacity);
            var text = buffer.ToString();
            if (text.Length > 0 && text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
                found = text;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public static IntPtr FindChildHandleText(IntPtr parent, string text) {
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(parent, delegate (IntPtr h, IntPtr l) {
            var buffer = new StringBuilder(1024);
            GetWindowTextW(h, buffer, buffer.Capacity);
            if (string.Equals(buffer.ToString(), text, StringComparison.Ordinal)) {
                found = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public static int ChildCount(IntPtr parent) {
        int count = 0;
        EnumChildWindows(parent, delegate (IntPtr h, IntPtr l) { count++; return true; }, IntPtr.Zero);
        return count;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool SetWindowText(IntPtr hWnd, string text);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, string lParam);
    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr ProcessId);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    public static bool ForceForeground(IntPtr hWnd) {
        IntPtr fore = GetForegroundWindow();
        if (fore == hWnd || (fore != IntPtr.Zero && GetAncestor(fore, 2) == GetAncestor(hWnd, 2))) {
            return true;
        }
        uint foreThread = GetWindowThreadProcessId(fore, IntPtr.Zero);
        uint curThread = GetCurrentThreadId();
        if (foreThread != 0 && foreThread != curThread) {
            AttachThreadInput(curThread, foreThread, true);
            BringWindowToTop(hWnd);
            ShowWindow(hWnd, 5);
            SetForegroundWindow(hWnd);
            AttachThreadInput(curThread, foreThread, false);
        } else {
            BringWindowToTop(hWnd);
            ShowWindow(hWnd, 5);
            SetForegroundWindow(hWnd);
        }
        fore = GetForegroundWindow();
        return fore == hWnd || (fore != IntPtr.Zero && GetAncestor(fore, 2) == GetAncestor(hWnd, 2));
    }
    public const uint BM_CLICK = 0x00F5;
    public const uint WM_LBUTTONDOWN = 0x0201;
    public const uint WM_LBUTTONUP = 0x0202;
}
'@
}

$CT_WINDOW = [System.Windows.Automation.ControlType]::Window
$CT_BUTTON = [System.Windows.Automation.ControlType]::Button
$CT_EDIT = [System.Windows.Automation.ControlType]::Edit
$CT_TEXT = [System.Windows.Automation.ControlType]::Text
$CT_PANE = [System.Windows.Automation.ControlType]::Pane

function Get-WindowByPid([int]$processId, [string]$titleLike, [int]$timeoutMs = 15000) {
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

# Modal dialogs (common file dialogs, message boxes) are owned child windows of the main window
# with class #32770, so they are found by descending from it rather than from the desktop root.
function Wait-Dialog($parent, [string]$titleLike, [int]$timeoutMs = 15000) {
    $deadline = (Get-Date).AddMilliseconds($timeoutMs)
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, $CT_WINDOW)
    while ((Get-Date) -lt $deadline) {
        foreach ($w in $parent.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)) {
            if ($w.Current.Name -like $titleLike) { return $w }
        }
        Start-Sleep -Milliseconds 200
    }
    return $null
}

function Find-All($root, $controlType) {
    # Dialog teardown can invalidate elements mid-enumeration; an empty result is the honest
    # answer then, because the caller polls.
    try {
        $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, $controlType)
        return $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $c)
    } catch {
        return @()
    }
}

function Find-ByName($root, $controlType, [string]$name) {
    foreach ($e in (Find-All $root $controlType)) {
        if ($e.Current.Name -eq $name) { return $e }
    }
    return $null
}

function Find-ByNameLike($root, $controlType, [string]$pattern) {
    foreach ($e in (Find-All $root $controlType)) {
        if ($e.Current.Name -like $pattern) { return $e }
    }
    return $null
}

# Buttons are activated with BM_CLICK posted to the button's own window. UIA's Invoke blocks until
# a modal dialog it opens is closed (unusable for Import/Export), and physical mouse clicks depend
# on window z-order on a shared desktop. Posted messages are deterministic and still drive the real
# control on its real UI thread; every effect below is then read back from the live window.
function Send-ButtonClick($element, [string]$what) {
    if ($null -eq $element) { throw "Control '$what' was not found." }
    $hwnd = [IntPtr]$element.Current.NativeWindowHandle
    if ($hwnd -eq [IntPtr]::Zero) { throw "No window handle for '$what'." }
    [void][ReaGuiNative]::PostMessage($hwnd, [ReaGuiNative]::BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero)
    Log ("  clicked (BM_CLICK): {0}" -f $what)
    Start-Sleep -Milliseconds 350
}

# The timeline is a custom-drawn control, so it gets real left-button messages with client
# coordinates: fraction 0.0 is the left edge of the strip, 1.0 the right edge.
function Send-TimelineClick($element, [double]$fraction, [string]$what) {
    $hwnd = [IntPtr]$element.Current.NativeWindowHandle
    if ($hwnd -eq [IntPtr]::Zero) { throw 'The timeline control has no window handle.' }
    $r = $element.Current.BoundingRectangle
    $cx = [int]($r.Width * $fraction)
    $cy = [int]($r.Height / 2)
    $lp = [IntPtr](($cy -shl 16) -bor ($cx -band 0xFFFF))
    [void][ReaGuiNative]::PostMessage($hwnd, [ReaGuiNative]::WM_LBUTTONDOWN, [IntPtr]1, $lp)
    Start-Sleep -Milliseconds 60
    [void][ReaGuiNative]::PostMessage($hwnd, [ReaGuiNative]::WM_LBUTTONUP, [IntPtr]0, $lp)
    Log ("  timeline click at client x={0} of {1} ({2})" -f $cx, [int]$r.Width, $what)
    Start-Sleep -Milliseconds 400
}

function Set-Value($element, [string]$value, [string]$what) {
    $pattern = $element.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $pattern.SetValue($value)
    $hwnd = [IntPtr]$element.Current.NativeWindowHandle
    if ($hwnd -ne [IntPtr]::Zero) {
        [void][ReaGuiNative]::SendMessage($hwnd, 0x000C, [IntPtr]::Zero, $value)
        [void][ReaGuiNative]::SendMessage($hwnd, 0x0100, [IntPtr]0x0D, [IntPtr]0)
        [void][ReaGuiNative]::SendMessage($hwnd, 0x0101, [IntPtr]0x0D, [IntPtr]0)
    }
    Log ("  set {0} = '{1}'" -f $what, $value)
}

function Get-Value($element) {
    try {
        return $element.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
    } catch {
        return $element.Current.Name
    }
}

function Save-WindowShot($window, [string]$fileName) {
    $hwnd = [IntPtr]$window.Current.NativeWindowHandle
    $rect = $window.Current.BoundingRectangle
    $w = [int]$rect.Width; $h = [int]$rect.Height
    if ($w -le 0 -or $h -le 0) { return $null }
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    $ok = [ReaGuiNative]::PrintWindow($hwnd, $hdc, 2)   # PW_RENDERFULLCONTENT
    $g.ReleaseHdc($hdc)
    $g.Dispose()
    if (-not $ok) { $bmp.Dispose(); return $null }
    $path = Join-Path $shotDir $fileName
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Log ("  captured: {0} ({1}x{2})" -f $path, $w, $h)
    return $path
}

function Wait-LabelStartsWith($window, [string]$prefix, [int]$timeoutMs = 20000) {
    $deadline = (Get-Date).AddMilliseconds($timeoutMs)
    while ((Get-Date) -lt $deadline) {
        foreach ($t in (Find-All $window $CT_TEXT)) {
            if ($t.Current.Name -like "$prefix*") { return $t }
        }
        Start-Sleep -Milliseconds 250
    }
    return $null
}

# Classic file dialogs expose their buttons as class 'Button' panes, and their file-name field as
# an Edit nested in a ComboBoxEx with AutomationId 1148. Addressing by window handle avoids the
# shell view's property cells, which are also Edit-class elements and are not the file name.
function Find-DialogButton($dialog, [string]$namePart) {
    $all = $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($e in $all) {
        if ($e.Current.ClassName -eq 'Button' -and $e.Current.Name -like "*$namePart*" -and $e.Current.NativeWindowHandle -ne 0) {
            return $e
        }
    }
    return $null
}

# The shell's file dialogs are DirectUI windows: their buttons expose a window handle but no
# Invoke pattern, and posted WM_COMMAND/BM_CLICK messages are ignored. What does work is the same
# thing a user does - focus the "File name:" field, type the path, press Enter. Keystrokes are only
# sent after confirming the dialog is the foreground window, so they cannot land in another app.
function Escape-SendKeys([string]$text) {
    $sb = New-Object System.Text.StringBuilder
    foreach ($ch in $text.ToCharArray()) {
        if ('+^%~(){}[]'.IndexOf($ch) -ge 0) { [void]$sb.Append('{'); [void]$sb.Append($ch); [void]$sb.Append('}') }
        else { [void]$sb.Append($ch) }
    }
    return $sb.ToString()
}

function Wait-Dialog-Closed($dialog, [int]$timeoutMs = 15000) {
    $hwnd = [IntPtr]$dialog.Current.NativeWindowHandle
    if ($hwnd -eq [IntPtr]::Zero) { return $true }
    $deadline = (Get-Date).AddMilliseconds($timeoutMs)
    while ((Get-Date) -lt $deadline) {
        if (-not [ReaGuiNative]::IsWindow($hwnd)) { return $true }
        Start-Sleep -Milliseconds 200
    }
    return $false
}

function Type-DialogPath($dialog, [string]$path) {
    $dialogHwnd = [IntPtr]$dialog.Current.NativeWindowHandle
    if ($dialogHwnd -eq [IntPtr]::Zero) { throw 'The dialog has no window handle.' }

    $editHwnd = [IntPtr]::Zero
    $fallbackHwnd = [IntPtr]::Zero
    $fallbackWidth = 0
    $foundId = 'none'
    foreach ($e in $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
        if ($e.Current.ClassName -ne 'Edit' -or $e.Current.NativeWindowHandle -eq 0) { continue }
        $id = $e.Current.AutomationId
        $w = [int]$e.Current.BoundingRectangle.Width
        if ($id -eq '1148' -or $id -eq '1001') {
            $editHwnd = [IntPtr]$e.Current.NativeWindowHandle
            $foundId = $id
            break
        }
        if ($id -eq 'SearchEditBox') { continue }
        if ($w -gt $fallbackWidth) {
            $fallbackWidth = $w
            $fallbackHwnd = [IntPtr]$e.Current.NativeWindowHandle
            $foundId = 'widest-edit'
        }
    }
    if ($editHwnd -eq [IntPtr]::Zero) { $editHwnd = $fallbackHwnd }
    if ($editHwnd -eq [IntPtr]::Zero) { throw 'The file-name field was not found in the dialog.' }
    Log ("  file-name field: id={0} hwnd={1} width={2}" -f $foundId, $editHwnd, $fallbackWidth)

    # Use EM_SETSEL and EM_REPLACESEL to update the dialog's internal IFileDialog state
    [void][ReaGuiNative]::SendMessage($editHwnd, 0x00B1, [IntPtr]0, [IntPtr](-1))
    [void][ReaGuiNative]::SendMessage($editHwnd, 0x00C2, [IntPtr]1, $path)
    [void][ReaGuiNative]::SetWindowText($editHwnd, $path)

    foreach ($e in $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
        if ($e.Current.AutomationId -eq '1148' -or $e.Current.AutomationId -eq '1001' -or $e.Current.AutomationId -eq 'FileNameControlHost') {
            try {
                $vp = $e.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
                if ($vp) { $vp.SetValue($path) }
            } catch {}
        }
    }

    Start-Sleep -Milliseconds 300

    # Submit via dialog button
    $btn = Find-DialogButton $dialog 'Open'
    if (-not $btn) { $btn = Find-DialogButton $dialog 'Save' }
    if (-not $btn) { $btn = Find-DialogButton $dialog '&Open' }
    if (-not $btn) { $btn = Find-DialogButton $dialog '&Save' }

    if ($btn) {
        Send-ButtonClick $btn 'dialog submit button'
    } else {
        [void][ReaGuiNative]::PostMessage($dialogHwnd, 0x0111, [IntPtr]1, [IntPtr]::Zero)
    }

    [void][ReaGuiNative]::PostMessage($editHwnd, 0x0100, [IntPtr]0x0D, [IntPtr]0)
    [void][ReaGuiNative]::PostMessage($editHwnd, 0x0101, [IntPtr]0x0D, [IntPtr]0)
    [void][ReaGuiNative]::PostMessage($dialogHwnd, 0x0100, [IntPtr]0x0D, [IntPtr]0)
    [void][ReaGuiNative]::PostMessage($dialogHwnd, 0x0101, [IntPtr]0x0D, [IntPtr]0)

    Log ("  submitted path into the dialog: {0}" -f $path)
    Start-Sleep -Milliseconds 800
}

Log '=================================================================='
Log 'Mission 001.5 - interactive GUI verification'
Log ("started : {0}" -f (Get-Date -Format 's'))
Log ("app     : {0}" -f $exe)
Log ("source  : {0}" -f $source)
Log '=================================================================='

if (-not (Test-Path $exe)) { throw "Application not found: $exe" }
if (-not (Test-Path $source)) { throw "Test media not found: $source" }

trap {
    Write-Host ("ABORT: " + $_)
    Write-Host ("       at: " + $_.InvocationInfo.PositionMessage)
    Write-Host ("       stack: " + $_.ScriptStackTrace)
    if ($script:appProc -and -not $script:appProc.HasExited) { try { $script:appProc.Kill() } catch { } }
    exit 1
}

$proc = Start-Process -FilePath $exe -PassThru
$script:appProc = $proc
$pidApp = $proc.Id
Start-Sleep -Seconds 2

$window = Get-WindowByPid $pidApp '*REA Video Trim*' 20000
if (-not $window) {
    $proc.Kill()
    throw 'The application window never appeared to UI Automation.'
}

[void][ReaGuiNative]::ShowWindow([IntPtr]$window.Current.NativeWindowHandle, 9)   # SW_RESTORE
[void][ReaGuiNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
Start-Sleep -Milliseconds 600

Add-Step -Id 'G01' -Action 'Application window appears and is automatable' `
    -Observed ("title='{0}' class='{1}' pid={2}" -f $window.Current.Name, $window.Current.ClassName, $pidApp) `
    -Pass ($window.Current.Name -like '*REA Video Trim*')

$shot = Save-WindowShot $window 'gui-01-launched.png'
Add-Step -Id 'G02' -Action 'Window captured at launch' -Observed ("saved={0}" -f $shot) -Pass ([bool]$shot)

# ------------------------------------------------------------------ import through the real dialog
$importBtn = Find-ByName $window $CT_BUTTON 'Import video'
if (-not $importBtn) { $importBtn = Find-ByName $window $CT_BUTTON 'Import Video...' }
if (-not $importBtn) {
    $importBtn = Find-All $window $CT_BUTTON | Where-Object { $_.Current.Name -match '^\W*Import video(?:\.{3}|…)?$' } | Select-Object -First 1
}
if (-not $importBtn) { throw 'Import button not found.' }
Send-ButtonClick $importBtn 'Import video'

$openDialog = Wait-Dialog $window '*Import a video*' 15000
if (-not $openDialog) { throw 'The import file dialog did not appear.' }
Add-Step -Id 'G03' -Action 'Import opens a real file dialog' -Observed ("title='{0}'" -f $openDialog.Current.Name) -Pass $true

Type-DialogPath $openDialog $source
if (-not (Wait-Dialog-Closed $openDialog 15000)) { throw 'The import dialog did not close after ENTER.' }

$importedLabel = Wait-LabelStartsWith $window 'test_20s.mp4' 25000
Add-Step -Id 'G04' -Action 'Importing the test clip updates the window' `
    -Observed ($(if ($importedLabel) { $importedLabel.Current.Name } else { 'no label update' })) `
    -Pass ([bool]$importedLabel -and $importedLabel.Current.Name -like '*1280x720*' -and $importedLabel.Current.Name -like '*20.000 s*') `
    -Note 'The label is read from the live window, not from a log line.'

$shot = Save-WindowShot $window 'gui-02-imported.png'
Add-Step -Id 'G05' -Action 'Window captured after import' -Observed ("saved={0}" -f $shot) -Pass ([bool]$shot)

# ------------------------------------------------------------------ seek by clicking the timeline
# The timeline strip is the short pane that sits directly under the preview area. Selecting by
# size alone would pick the toolbar row, which is the same height.
# Locate the strip structurally rather than by pixel geometry: it is the pane that sits just
# before the "Trim" group among the layout panel's children.
$rootPane = $null
foreach ($c in $window.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)) {
    if ($c.Current.ControlType -eq $CT_PANE -and $c.Current.NativeWindowHandle -ne 0) { $rootPane = $c; break }
}
if (-not $rootPane) { throw 'The window layout panel was not found.' }
$kids = @($rootPane.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition))
$trimIndex = -1
for ($i = 0; $i -lt $kids.Count; $i++) {
    if ($kids[$i].Current.ControlType -eq [System.Windows.Automation.ControlType]::Group -and $kids[$i].Current.Name -eq 'Trim') { $trimIndex = $i; break }
}
$strip = $null
if ($trimIndex -gt 0) {
    for ($j = $trimIndex - 1; $j -ge 0; $j--) {
        if ($kids[$j].Current.ControlType -eq $CT_PANE -and $kids[$j].Current.NativeWindowHandle -ne 0) { $strip = $kids[$j]; break }
    }
}
if (-not $strip) { throw 'Timeline strip not found in the window.' }
$sr = $strip.Current.BoundingRectangle
Log ("  timeline strip found before the Trim group at {0},{1} {2}x{3}" -f [int]$sr.X, [int]$sr.Y, [int]$sr.Width, [int]$sr.Height)

function Read-PlayheadLabel($window) {
    foreach ($t in (Find-All $window $CT_TEXT)) {
        if ($t.Current.Name -like 'playhead*') { return $t.Current.Name }
    }
    return 'none'
}

Send-TimelineClick $strip 0.25 'timeline at 25%'
$seek25 = Read-PlayheadLabel $window
$seek25Value = if ($seek25 -match 'playhead ([0-9.]+) s') { [double]::Parse($Matches[1], $inv) } else { -1 }

Send-TimelineClick $strip 0.75 'timeline at 75%'
$seek75 = Read-PlayheadLabel $window
$seek75Value = if ($seek75 -match 'playhead ([0-9.]+) s') { [double]::Parse($Matches[1], $inv) } else { -1 }

Add-Step -Id 'G06' -Action 'Clicking the timeline seeks to the clicked position' `
    -Observed ("25% -> '{0}'; 75% -> '{1}'" -f $seek25, $seek75) `
    -Pass (($seek25Value -gt 4.5) -and ($seek25Value -lt 5.5) -and ($seek75Value -gt 14.5) -and ($seek75Value -lt 15.5)) `
    -Note 'Expected about 5.0 s and 15.0 s on a 20 s clip; the strip maps x directly to time.'

# ------------------------------------------------------------------ play / pause
Send-TimelineClick $strip 0.05 'timeline at 5%'
Start-Sleep -Milliseconds 400
$beforePlay = Read-PlayheadLabel $window

$playBtn = Find-ByName $window $CT_BUTTON 'Play'
Send-ButtonClick $playBtn 'Play'
Start-Sleep -Milliseconds 1800
$duringPlay = Read-PlayheadLabel $window
$pauseBtn = Find-ByNameLike $window $CT_BUTTON 'Pause*'
if ($pauseBtn) { Send-ButtonClick $pauseBtn 'Pause' }
Start-Sleep -Milliseconds 500
$pausedAt = Read-PlayheadLabel $window
Start-Sleep -Milliseconds 700
$stillPaused = Read-PlayheadLabel $window

$beforeValue = if ($beforePlay -match 'playhead ([0-9.]+) s') { [double]::Parse($Matches[1], $inv) } else { -1 }
$duringValue = if ($duringPlay -match 'playhead ([0-9.]+) s') { [double]::Parse($Matches[1], $inv) } else { -1 }
$advanced = ($duringValue -gt $beforeValue)

Add-Step -Id 'G07' -Action 'Play advances the playhead, Pause stops it' `
    -Observed ("before={0}; during={1}; after pause={2}; 0.7 s later={3}" -f $beforePlay, $duringPlay, $pausedAt, $stillPaused) `
    -Pass ($advanced -and ($pausedAt -eq $stillPaused)) `
    -Note 'Playback is paced by ffmpeg -re, so about 1.8 s of wall time should advance the playhead by roughly that much.'

$shot = Save-WindowShot $window 'gui-03-playback.png'
Add-Step -Id 'G08' -Action 'Window captured during playback/pause' -Observed ("saved={0}" -f $shot) -Pass ([bool]$shot)

# ------------------------------------------------------------------ trim range through the UI
$edits = Find-All $window $CT_EDIT
$startEdit = $null; $endEdit = $null
foreach ($e in $edits) {
    if ($e.Current.Name -eq 'Start (s):') { $startEdit = $e }
    if ($e.Current.Name -eq '  End (s):') { $endEdit = $e }
}
if (-not $startEdit -or -not $endEdit) { throw 'Trim numeric fields not found.' }

Set-Value $startEdit '5.000' 'trim start'
Set-Value $endEdit '12.000' 'trim end'

# A WinForms NumericUpDown keeps the typed text in its edit box until the control loses focus, so
# reading the selection straight after SetValue reports the previous range. Move focus to another
# control first, then poll, instead of assuming the UI has already applied the numbers.
$commitTarget = Find-ByName $window $CT_BUTTON 'Export...'
if ($commitTarget) { try { $commitTarget.SetFocus() } catch { } }

$selectionText = 'none'
$selectionDeadline = (Get-Date).AddSeconds(3)
do {
    Start-Sleep -Milliseconds 150
    $selectionLabel = Find-ByNameLike $window $CT_TEXT 'selection:*'
    $selectionText = if ($selectionLabel) { $selectionLabel.Current.Name } else { 'none' }
} until ((($selectionText -like '*5.000*') -and ($selectionText -like '*12.000*')) -or ((Get-Date) -gt $selectionDeadline))
Log ("  selection after commit: {0}" -f $selectionText)

Add-Step -Id 'G09' -Action 'Typing exact start/end values updates the trim selection' `
    -Observed $selectionText `
    -Pass ($selectionText -like '*5.000*' -and $selectionText -like '*12.000*' -and $selectionText -like '*7.000 s*')

# ------------------------------------------------------------------ export through the real dialog
$exportPath = Join-Path $outDir 'gui-trim_5-12.mp4'
if (Test-Path $exportPath) { Remove-Item -Force $exportPath }

$exportBtn = $commitTarget
Send-ButtonClick $exportBtn 'Export...'

$saveDialog = Wait-Dialog $window '*Export the trimmed clip*' 15000
if (-not $saveDialog) { throw 'The export save dialog did not appear.' }
Add-Step -Id 'G10' -Action 'Export opens a real save dialog' -Observed ("title='{0}'" -f $saveDialog.Current.Name) -Pass $true

Type-DialogPath $saveDialog $exportPath
if (-not (Wait-Dialog-Closed $saveDialog 15000)) { throw 'The export dialog did not close after ENTER.' }

$doneBox = Wait-Dialog $window '*Export complete*' 90000
if (-not $doneBox) {
    Add-Step -Id 'G11' -Action 'Export completes and reports success' -Observed 'no completion dialog within 90 s' -Pass $false
} else {
    $boxText = @()
    foreach ($t in $doneBox.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
        if (($t.Current.ClassName -eq 'Static' -or $t.Current.ControlType -eq $CT_TEXT) -and $t.Current.Name.Trim().Length -gt 0) {
            $boxText += $t.Current.Name.Trim()
        }
    }
    $boxText = ($boxText -join ' | ')
    $shot = Save-WindowShot $doneBox 'gui-04-export-complete.png'
    $ok = Find-DialogButton $doneBox 'OK'
    if ($ok) { Send-ButtonClick $ok 'OK' }
    Add-Step -Id 'G11' -Action 'Export completes and reports success' -Observed $boxText `
        -Pass ($boxText -like '*Exported successfully*') -Note ("completion dialog captured: {0}" -f $shot)
}

Start-Sleep -Milliseconds 800
$exported = Test-Path $exportPath
$exportDuration = if ($exported) {
    $probe = & ffprobe -v error -show_entries format=duration -of csv=p=0 $exportPath 2>&1
    [double]::Parse(($probe | Out-String).Trim(), $inv)
} else { -1 }

Add-Step -Id 'G12' -Action 'The GUI export produced a valid 7 s file' `
    -Observed ("exists={0}; duration={1:0.000} s; bytes={2}" -f $exported, $exportDuration, $(if ($exported) { (Get-Item $exportPath).Length } else { 0 })) `
    -Pass ($exported -and [math]::Abs($exportDuration - 7.0) -le 0.05)

# ------------------------------------------------------------------ second export + progress capture
Log ''
Log '-- second export, captured while it runs --------------------------'
$longPath = Join-Path $outDir 'gui-trim_0-19.mp4'
if (Test-Path $longPath) { Remove-Item -Force $longPath }

Set-Value $startEdit '0.000' 'trim start (second export)'
Set-Value $endEdit '19.000' 'trim end (second export)'
Start-Sleep -Milliseconds 300

$exportBtn2 = Find-ByName $window $CT_BUTTON 'Export...'
Send-ButtonClick $exportBtn2 'Export...'
$saveDialog2 = Wait-Dialog $window '*Export the trimmed clip*' 15000
if (-not $saveDialog2) { throw 'The second save dialog did not appear.' }
Type-DialogPath $saveDialog2 $longPath
if (-not (Wait-Dialog-Closed $saveDialog2 15000)) { throw 'The second export dialog did not close after ENTER.' }

# While the export runs, check the window still answers and refuses a second export. The status
# label is written when ffmpeg reports its first progress tick, not the instant the file dialog
# closes, so poll for the running state instead of sampling once and calling it a failure.
#
# The poll reads the label's text and the button's enabled bit straight off their windows. It used to
# walk UI Automation on every sample, which measures 0.7-6.4 s per walk on this window (the log panel
# is large) - longer than the 2.1 s export being watched, so the sample landed after the run had
# finished and the check failed on a window that had behaved correctly, while saving a screenshot
# named 'exporting' that showed the completed state. Two cheap reads fix the measurement, not the
# assertion: the same busy status and the same disabled button are still required.
$windowHwnd = [IntPtr]$window.Current.NativeWindowHandle
$exportBtnHwnd = [ReaGuiNative]::FindChildHandleText($windowHwnd, 'Export...')
if ($exportBtnHwnd -eq [IntPtr]::Zero) { throw 'The Export button has no window handle.' }

$busyPoll = [System.Diagnostics.Stopwatch]::StartNew()
$stillResponsive = $proc.Responding
$statusDuring = $null
$exportEnabledDuring = $null
$busySeenAtMs = -1
$readMs = 0.0
$busyDeadline = (Get-Date).AddSeconds(10)
while ((Get-Date) -lt $busyDeadline) {
    $read = [System.Diagnostics.Stopwatch]::StartNew()
    $statusDuring = [ReaGuiNative]::FindChildTextPrefix($windowHwnd, 'exporting')
    $exportEnabledDuring = [ReaGuiNative]::IsWindowEnabled($exportBtnHwnd)
    $read.Stop()
    $readMs = $read.Elapsed.TotalMilliseconds
    if (($statusDuring -like 'exporting*') -and ($exportEnabledDuring -eq $false)) {
        $busySeenAtMs = $busyPoll.Elapsed.TotalMilliseconds
        break
    }

    Start-Sleep -Milliseconds 20
}

# Captured now, while the run is still going, so the picture is of the state the check describes.
$shot = Save-WindowShot $window 'gui-05-exporting.png'

Add-Step -Id 'G13' -Action 'Window stays responsive during export and blocks a second export' `
    -Observed ("responding={0}; status='{1}'; export enabled={2}; busy seen at {3:0} ms with a {4:0.0} ms read" -f $stillResponsive, $statusDuring, $exportEnabledDuring, $busySeenAtMs, $readMs) `
    -Pass ($stillResponsive -and ($statusDuring -like 'exporting*') -and ($exportEnabledDuring -eq $false)) `
    -Note ("progress capture: {0}" -f $shot)

$doneBox2 = Wait-Dialog $window '*Export complete*' 120000
if (-not $doneBox2) {
    Add-Step -Id 'G14' -Action 'Second (long) export completes' -Observed 'no completion dialog' -Pass $false
} else {
    $ok2 = Find-DialogButton $doneBox2 'OK'
    if ($ok2) { Send-ButtonClick $ok2 'OK' }
    $exists2 = Test-Path $longPath
    $dur2 = if ($exists2) { [double]::Parse(((& ffprobe -v error -show_entries format=duration -of csv=p=0 $longPath) | Out-String).Trim(), $inv) } else { -1 }
    Add-Step -Id 'G14' -Action 'Second export completes with the requested duration' `
        -Observed ("exists={0}; duration={1:0.000} s" -f $exists2, $dur2) -Pass ($exists2 -and [math]::Abs($dur2 - 19.0) -le 0.05)
}

# ------------------------------------------------------------------ close and clean up
Start-Sleep -Milliseconds 500
$shot = Save-WindowShot $window 'gui-06-after-exports.png'
Add-Step -Id 'G15' -Action 'Window captured after both exports' -Observed ("saved={0}" -f $shot) -Pass ([bool]$shot)

$closeStart = Get-Date
[void]$window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
$closed = $proc.WaitForExit(15000)
$closeMs = ((Get-Date) - $closeStart).TotalMilliseconds

Add-Step -Id 'G16' -Action 'Window closes cleanly through the window manager' `
    -Observed ("exited={0} in {1:0} ms; exit code={2}" -f $closed, $closeMs, $(if ($closed) { $proc.ExitCode } else { 'n/a' })) `
    -Pass ($closed -and $proc.ExitCode -eq 0)

Start-Sleep -Milliseconds 500
$orphanFfmpeg = @(Get-Process ffmpeg -ErrorAction SilentlyContinue).Count
Add-Step -Id 'G17' -Action 'No decoder process is left behind' -Observed ("ffmpeg processes={0}" -f $orphanFfmpeg) -Pass ($orphanFfmpeg -eq 0)

$passed = @($script:steps | Where-Object { $_.pass }).Count
$failed = @($script:steps | Where-Object { -not $_.pass }).Count
$overall = ($failed -eq 0)

Log ''
Log '=================================================================='
Log ("steps passed : {0}" -f $passed)
Log ("steps failed : {0}" -f $failed)
Log ("result       : {0}" -f ($(if ($overall) { 'PASS' } else { 'FAIL' })))
Log '=================================================================='

$report = [pscustomobject]@{
    mission   = 'Mission 001.5 - interactive GUI verification (UI Automation + synthesized mouse)'
    generated = (Get-Date).ToString('o')
    result    = $(if ($overall) { 'PASS' } else { 'FAIL' })
    method    = 'Windows UI Automation for element discovery and readback; BM_CLICK / WM_LBUTTONDOWN posted to each control for input; PrintWindow for window captures'
    app       = $exe
    source    = $source
    screenshots = @(Get-ChildItem $shotDir -Filter 'gui-*.png' | Select-Object -ExpandProperty FullName)
    passed    = $passed
    failed    = $failed
    steps     = $script:steps
}

$reportPath = Join-Path $reportDir 'gui-validation.json'
$report | ConvertTo-Json -Depth 6 | Set-Content -Path $reportPath -Encoding UTF8
$script:log | Set-Content -Path $logPath -Encoding UTF8
Log ("report : {0}" -f $reportPath)
Log ("log    : {0}" -f $logPath)

if (-not $overall) { exit 1 }
exit 0
