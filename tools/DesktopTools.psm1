# DesktopTools - a thin, documented interface over the two verified desktop tools.
#
#   wdc      compiled physical-pixel input + Desktop Duplication capture (Windows SendInput)
#   uiaprobe Microsoft UI Automation probe (read and act through UIA)
#
# Nothing here re-implements input or automation: each function validates its arguments, calls the
# existing executable with --json, and returns the parsed result object. Every result carries
# `ok` (and every failure carries `error`), so a caller can branch without scraping text.
#
# Conventions enforced by the tools and relied on here:
#   * all coordinates are PHYSICAL pixels of the virtual desktop (both tools are per-monitor-v2
#     DPI aware; a DPI-unaware host would see 1536x864 on this 1920x1080 @125% display)
#   * an action is only reported ok when the tool verified its own effect
#   * exit code 0 = verified, 1 = verification failed, 2 = bad command line

# Both tools are built from the projects that sit beside this module, so the module works wherever the
# tools directory is: <tools>\WindowsDesktopControl and <tools>\uia-probe.
$script:Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$script:Wdc = Join-Path $script:Root 'WindowsDesktopControl\bin\Release\net10.0-windows\wdc.exe'
$script:Uia = Join-Path $script:Root 'uia-probe\bin\Release\net10.0-windows\uiaprobe.exe'

function Get-DtwInfo {
    <#
      Returns the resolved tool paths and whether each exists. Run this first: a missing binary is
      the most common reason every other function fails.
    #>
    $wdc = [System.IO.Path]::GetFullPath($script:Wdc)
    $uia = [System.IO.Path]::GetFullPath($script:Uia)
    [pscustomobject]@{
        Wdc = $wdc
        Uia = $uia
        WdcPresent = Test-Path $wdc
        UiaPresent = Test-Path $uia
        ok = (Test-Path $wdc) -and (Test-Path $uia)
    }
}

function Invoke-DtwTool {
    param(
        [Parameter(Mandatory)][ValidateSet('wdc', 'uia')][string]$Tool,
        [Parameter(Mandatory)][string[]]$Arguments,
        [switch]$Echo
    )

    $exe = if ($Tool -eq 'wdc') { [System.IO.Path]::GetFullPath($script:Wdc) } else { [System.IO.Path]::GetFullPath($script:Uia) }
    if (-not (Test-Path $exe)) {
        return [pscustomobject]@{ ok = $false; error = "tool not found: $exe" }
    }

    # --json is OUR option, so it must go before a '--' passthrough separator; appending it blindly
    # would hand it to the launched program and leave this tool without a JSON result to return.
    $composed = @($Arguments)
    $sep = [Array]::IndexOf($composed, '--')
    $composed = if ($sep -ge 0) {
        @($composed[0..($sep - 1)]) + @('--json') + @($composed[$sep..($composed.Length - 1)])
    } else {
        @($composed + '--json')
    }

    $raw = & $exe @composed 2>&1
    $code = $LASTEXITCODE
    $text = ($raw | Out-String).Trim()
    $data = $null
    try { $data = $text | ConvertFrom-Json } catch { $data = $null }

    if ($null -eq $data) {
        return [pscustomobject]@{ ok = $false; exit_code = $code; error = "unparseable output from $Tool"; raw = $text }
    }

    if ($Echo) { Write-Host $text }
    $data | Add-Member -NotePropertyName exit_code -NotePropertyValue $code -Force
    return $data
}

# ------------------------------------------------------------------ screen and cursor

function Save-DtwCapture {
    <#
      Captures the composited desktop (Desktop Duplication, GPU path) to a PNG.
      -Crop 'x,y,w,h' in physical pixels. The result reports png_size and, for a full-frame capture,
      whether it matches the physical screen.
    #>
    param(
        [Parameter(Mandatory)][string]$Out,
        [string]$Crop,
        [switch]$NoCursor
    )

    $args = @('capture', '--out', $Out)
    if ($Crop) { $args += @('--crop', $Crop) }
    if ($NoCursor) { $args += '--no-cursor' }
    Invoke-DtwTool -Tool wdc -Arguments $args
}

function Compare-DtwCapture {
    <#  Pixel comparison of two same-size captures. Returns mean_delta and changed_percent. #>
    param(
        [Parameter(Mandatory)][string]$Before,
        [Parameter(Mandatory)][string]$After,
        [string]$Crop,
        [int]$Threshold = 24,
        [int]$Step = 1
    )

    $args = @('diff', $Before, $After, '--threshold', $Threshold, '--step', $Step)
    if ($Crop) { $args += @('--crop', $Crop) }
    Invoke-DtwTool -Tool wdc -Arguments $args
}

function Get-DtwScreen { Invoke-DtwTool -Tool wdc -Arguments @('dpi') }

function Get-DtwCursor { Invoke-DtwTool -Tool wdc -Arguments @('cursor') }

function Move-DtwCursor {
    <#  Moves to physical X,Y and reports `exact` after reading the cursor back. #>
    param([Parameter(Mandatory)][int]$X, [Parameter(Mandatory)][int]$Y)
    Invoke-DtwTool -Tool wdc -Arguments @('move', "$X", "$Y")
}

# ------------------------------------------------------------------ input

function Invoke-DtwClick {
    <#
      Physical click at X,Y. The tool refuses to click unless the cursor verified at that point first,
      and reports which window is on top there (`on_top_at_point`).
    #>
    param(
        [Parameter(Mandatory)][int]$X,
        [Parameter(Mandatory)][int]$Y,
        [ValidateSet('left', 'right', 'middle')][string]$Button = 'left',
        [int]$Hold = 60
    )

    Invoke-DtwTool -Tool wdc -Arguments @('click', '--button', $Button, '--hold', "$Hold", "$X", "$Y")
}

function Invoke-DtwDrag {
    param(
        [Parameter(Mandatory)][string]$From,
        [Parameter(Mandatory)][string]$To,
        [ValidateSet('left', 'right', 'middle')][string]$Button = 'middle',
        [int]$Steps = 5,
        [int]$Delay = 90
    )

    Invoke-DtwTool -Tool wdc -Arguments @('drag', '--button', $Button, '--from', $From, '--to', $To, '--steps', "$Steps", '--delay', "$Delay")
}

function Send-DtwKey {
    <#  -Combo 'CTRL+Z' style chords, -Vk '0x1B', or -Text for literal unicode input. #>
    param([string]$Combo, [string]$Vk, [string]$Text)

    $args = @('key')
    if ($Combo) { $args += @('--combo', $Combo) }
    elseif ($Vk) { $args += @('--vk', $Vk) }
    elseif ($Text) { $args += @('--text', $Text) }
    else { return [pscustomobject]@{ ok = $false; error = 'one of -Combo, -Vk or -Text is required' } }

    Invoke-DtwTool -Tool wdc -Arguments $args
}

# ------------------------------------------------------------------ windows

function Find-DtwWindow {
    param([string]$Title, [int]$Pid, [string]$Hwnd)
    $args = @('find')
    if ($Hwnd) { $args += @('--hwnd', $Hwnd) }
    elseif ($Pid) { $args += @('--pid', "$Pid") }
    elseif ($Title) { $args += @('--title', $Title) }
    else { return [pscustomobject]@{ ok = $false; error = 'one of -Title, -Pid or -Hwnd is required' } }
    Invoke-DtwTool -Tool wdc -Arguments $args
}

function Get-DtwWindow {
    <#  Geometry, class, DPI, integrity and `is_foreground` for a window. #>
    param([string]$Title, [int]$Pid, [string]$Hwnd)
    $args = @('rect')
    if ($Hwnd) { $args += @('--hwnd', $Hwnd) }
    elseif ($Pid) { $args += @('--pid', "$Pid") }
    elseif ($Title) { $args += @('--title', $Title) }
    else { return [pscustomobject]@{ ok = $false; error = 'one of -Title, -Pid or -Hwnd is required' } }
    Invoke-DtwTool -Tool wdc -Arguments $args
}

function Step-DtwActivate {
    <#  Raises a window and verifies it actually became foreground before returning. #>
    param([string]$Title, [int]$Pid, [string]$Hwnd)
    $args = @('activate')
    if ($Hwnd) { $args += @('--hwnd', $Hwnd) }
    elseif ($Pid) { $args += @('--pid', "$Pid") }
    elseif ($Title) { $args += @('--title', $Title) }
    else { return [pscustomobject]@{ ok = $false; error = 'one of -Title, -Pid or -Hwnd is required' } }
    Invoke-DtwTool -Tool wdc -Arguments $args
}

function Get-DtwWindowAt {
    <#  Which window is at a physical point - the hit-test to run before any click. #>
    param([Parameter(Mandatory)][int]$X, [Parameter(Mandatory)][int]$Y)
    Invoke-DtwTool -Tool wdc -Arguments @('at', "$X", "$Y")
}

function Start-DtwApp {
    <#  Launches an app and waits for its main window; returns launched_pid and target_hwnd. #>
    param(
        [Parameter(Mandatory)][string]$Path,
        [string[]]$AppArguments,
        [int]$TimeoutMs = 20000
    )

    # '--' separates this tool's own options from the launched program's arguments: without it a
    # switch like --workspace was parsed as an option of wdc and the app started with no arguments.
    $args = @('launch', $Path, '--timeout', "$TimeoutMs", '--')
    if ($AppArguments) { $args += $AppArguments }
    Invoke-DtwTool -Tool wdc -Arguments $args
}

# ------------------------------------------------------------------ UI Automation

# Window selectors: every UI Automation function takes either -Title (a name search) or -Hwnd (a
# direct handle). Handles matter for owned dialogs such as the Win32 file dialog, which window
# enumeration finds but UI Automation's root children do not list.
function Get-DtwTargetArgs {
    param([string]$Title, [string]$Hwnd)
    if ($Hwnd) { return @('--hwnd', $Hwnd) }
    if ($Title) { return @('--title', $Title) }
    throw 'pass -Title or -Hwnd to select a window'
}

function Get-DtwControls {
    <#  Every UIA control in a window: type, automation id, name, value, centre, focus state. #>
    param([string]$Title, [string]$Hwnd)
    Invoke-DtwTool -Tool uia -Arguments (@('controls') + (Get-DtwTargetArgs -Title $Title -Hwnd $Hwnd))
}

function Get-DtwControlValue {
    param([string]$Title, [string]$Hwnd, [Parameter(Mandatory)][string]$Id)
    Invoke-DtwTool -Tool uia -Arguments (@('value') + (Get-DtwTargetArgs -Title $Title -Hwnd $Hwnd) + @('--id', $Id))
}

function Set-DtwControlValue {
    <#  Sets a control's value through ValuePattern and reads it back in the same call. #>
    param(
        [string]$Title,
        [string]$Hwnd,
        [Parameter(Mandatory)][string]$Id,
        [Parameter(Mandatory)][string]$Text
    )

    Invoke-DtwTool -Tool uia -Arguments (@('set') + (Get-DtwTargetArgs -Title $Title -Hwnd $Hwnd) + @('--id', $Id, '--text', $Text))
}

function Invoke-DtwControl {
    <#  Invokes a control through InvokePattern (a UIA click, no injection). #>
    param([string]$Title, [string]$Hwnd, [Parameter(Mandatory)][string]$Id)
    Invoke-DtwTool -Tool uia -Arguments (@('invoke') + (Get-DtwTargetArgs -Title $Title -Hwnd $Hwnd) + @('--id', $Id))
}

function Close-DtwWindow {
    <#  Closes a window normally (WM_CLOSE) and verifies it is gone. #>
    param([string]$Title, [string]$Hwnd, [int]$TimeoutMs = 10000)
    Invoke-DtwTool -Tool uia -Arguments (@('close') + (Get-DtwTargetArgs -Title $Title -Hwnd $Hwnd) + @('--timeout', "$TimeoutMs"))
}

Export-ModuleMember -Function @(
    'Get-DtwInfo', 'Invoke-DtwTool',
    'Save-DtwCapture', 'Compare-DtwCapture', 'Get-DtwScreen', 'Get-DtwCursor', 'Move-DtwCursor',
    'Invoke-DtwClick', 'Invoke-DtwDrag', 'Send-DtwKey',
    'Find-DtwWindow', 'Get-DtwWindow', 'Step-DtwActivate', 'Get-DtwWindowAt', 'Start-DtwApp',
    'Get-DtwControls', 'Get-DtwControlValue', 'Set-DtwControlValue', 'Invoke-DtwControl', 'Close-DtwWindow',
    'Get-DtwTargetArgs'
)
