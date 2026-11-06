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

function Clear-DtwCaptureOrphans {
    <#
      Kills ffmpeg capture processes left behind by a failed ddagrab attempt.

      One orphan is enough to break every later capture: it keeps the Desktop Duplication session
      open, so the next attempt fails with 'Too many open duplication sessions'. Only processes whose
      command line contains ddagrab are touched, so encoding work already in flight is never affected.
    #>
    try {
        Get-CimInstance Win32_Process -Filter "Name='ffmpeg.exe'" -ErrorAction Stop |
            Where-Object { $_.CommandLine -like '*ddagrab*' } |
            ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    } catch {
        # Fallback when CIM/WMI access is restricted
    }
}

function ConvertTo-DtwCommandLine {
    <#
      Quotes an argument list for Start-Process.

      Start-Process flattens -ArgumentList by joining the elements with spaces WITHOUT quoting, so a
      value that contains a space is split into several arguments. This repository lives under
      '...\REA VIDEO EDITOR POC\...', so an unquoted --out path reaches the tool as '...\REA' and the
      capture fails with ffmpeg's "Unable to choose an output format". Quoting every argument that
      contains a space or a quote is what keeps the path in one piece.
    #>
    param([Parameter(Mandatory)][string[]]$Arguments)

    ($Arguments | ForEach-Object {
        if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ }
    }) -join ' '
}

function Save-DtwCapture {
    <#
      Captures the composited desktop (Desktop Duplication, GPU path) to a PNG.
      -Crop 'x,y,w,h' in physical pixels. The result reports png_size and, for a full-frame capture,
      whether it matches the physical screen.

      Bounded on purpose. wdc launches ffmpeg, and ddagrab only produces a frame while the display is
      presenting: if the monitor is asleep or the workstation is locked, ffmpeg waits forever and so
      would the caller. So the capture is given -TimeoutMs, its output goes to a file instead of a
      pipe (an orphan would otherwise hold the pipe open), and a timeout kills it and reports
      ok = false with a reason a caller can act on.
    #>
    param(
        [Parameter(Mandatory)][string]$Out,
        [string]$Crop,
        [switch]$NoCursor,
        [int]$TimeoutMs = 15000
    )

    $exe = [System.IO.Path]::GetFullPath($script:Wdc)
    if (-not (Test-Path $exe)) {
        return [pscustomobject]@{ ok = $false; error = "tool not found: $exe" }
    }

    Clear-DtwCaptureOrphans

    # A real injected pointer move is what brings a sleeping display back; SetCursorPos alone does not
    # reach the input queue. It is also harmless: the cursor returns to where it already was.
    try {
        $here = Get-DtwCursor
        if ($here.ok -and $here.cursor -match '^(-?\d+),(-?\d+)$') {
            & $exe move $Matches[1] $Matches[2] *> $null
        }
    }
    catch { }

    $args = @('capture', '--out', $Out)
    if ($Crop) { $args += @('--crop', $Crop) }
    if ($NoCursor) { $args += '--no-cursor' }
    $args += '--json'

    $jsonPath = [System.IO.Path]::GetTempFileName()
    try {
        $proc = Start-Process -FilePath $exe -ArgumentList (ConvertTo-DtwCommandLine -Arguments $args) -PassThru -WindowStyle Hidden -RedirectStandardOutput $jsonPath
        if (-not $proc.WaitForExit($TimeoutMs)) {
            try { $proc.Kill() } catch { }
            Clear-DtwCaptureOrphans
            return [pscustomobject]@{
                ok    = $false
                error = "no frame within $TimeoutMs ms: Desktop Duplication is not presenting (display asleep or workstation locked)"
                path  = $Out
            }
        }

        $text = (Get-Content -LiteralPath $jsonPath -Raw -ErrorAction SilentlyContinue)
        $data = $null
        if ($text) { try { $data = $text.Trim() | ConvertFrom-Json } catch { $data = $null } }
        if ($null -eq $data) {
            Clear-DtwCaptureOrphans
            return [pscustomobject]@{ ok = $false; exit_code = $proc.ExitCode; error = 'unparseable output from wdc capture'; raw = $text }
        }

        # A -PassThru process handle keeps its pre-exit state until it is refreshed, which would leave
        # exit_code null in the result.
        $proc.Refresh()
        $data | Add-Member -NotePropertyName exit_code -NotePropertyValue $proc.ExitCode -Force
        if (-not $data.ok) { Clear-DtwCaptureOrphans }
        return $data
    }
    finally {
        Remove-Item -LiteralPath $jsonPath -Force -ErrorAction SilentlyContinue
    }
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

function Get-DtwWorkstationState {
    <#
      Is the interactive desktop actually available to a user right now?

      A locked workstation still lets a process enumerate windows, move the pointer and even inject
      input - the input lands on the lock screen - so every GUI check quietly measures the wrong
      desktop. LogonUI.exe hosts the sign-in UI and only exists while that UI is up, which makes it
      the cheapest reliable signal to test before blaming the tools.
    #>
    $logon = @(Get-Process LogonUI -ErrorAction SilentlyContinue)
    [pscustomobject]@{
        ok        = $true
        locked    = ($logon.Count -gt 0)
        logonui   = $logon.Count
        reason    = if ($logon.Count -gt 0) { 'the workstation is locked (LogonUI is running): injected input goes to the lock screen, not to the application' } else { 'interactive desktop available' }
    }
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

# ------------------------------------------------------------------ measuring responsiveness

function Start-DtwControlWatch {
    <#
      Arms a watch on one control and returns once the watch is actually reading it.

      Measuring how long an application takes to answer a command needs an instrument whose own cost
      is small and does not grow with the command. Re-reading the whole control list does neither:
      each call walks the whole tree (~0.7 s on the workspace, ~6 s when the window is selected by
      name), so a poll loop charges its own cost to the application - it once turned an ordinary
      repaint into an apparent 18-second stall. One process reading a single control every few
      milliseconds costs about a millisecond per sample.

      The returned process must be passed to Wait-DtwControlWatch, which reads the result and the
      timestamps. The watch is armed by the time this function returns, so the caller can send its
      command immediately and trust `changed_utc` to describe that command.
    #>
    param(
        [string]$Title,
        [string]$Hwnd,
        [Parameter(Mandatory)][string]$NamePrefix,
        [int]$TimeoutMs = 8000,
        [int]$IntervalMs = 25
    )

    $exe = [System.IO.Path]::GetFullPath($script:Uia)
    if (-not (Test-Path $exe)) {
        return [pscustomobject]@{ ok = $false; error = "tool not found: $exe" }
    }

    $out = [System.IO.Path]::GetTempFileName()
    $ready = [System.IO.Path]::GetTempFileName()
    Remove-Item -LiteralPath $ready -Force -ErrorAction SilentlyContinue

    $args = @('poll') + (Get-DtwTargetArgs -Title $Title -Hwnd $Hwnd) + @(
        '--name-prefix', $NamePrefix, '--timeout', "$TimeoutMs", '--interval', "$IntervalMs",
        '--ready-file', $ready, '--json')
    $proc = Start-Process -FilePath $exe -ArgumentList (ConvertTo-DtwCommandLine -Arguments $args) -PassThru -WindowStyle Hidden -RedirectStandardOutput $out

    # The watch arms after a tree walk, so waiting for proof beats guessing a delay: acting before it
    # is armed would time the command against an instrument that was not looking yet.
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline -and -not (Test-Path -LiteralPath $ready)) {
        if ($proc.HasExited) { break }
        Start-Sleep -Milliseconds 25
    }

    $armed = Test-Path -LiteralPath $ready
    return [pscustomobject]@{
        ok         = $armed
        Process    = $proc
        OutputPath = $out
        ReadyPath  = $ready
        started_at = if ($armed) { [DateTime]::Parse((Get-Content -LiteralPath $ready -Raw).Trim()).ToUniversalTime() } else { $null }
        error      = if ($armed) { '' } else { 'the watch never armed (the control was not found)' }
    }
}

function Wait-DtwControlWatch {
    <#  Waits for a watch to finish and returns its result: changed, changed_utc, samples. #>
    param(
        [Parameter(Mandatory)]$Watch,
        [int]$TimeoutMs = 20000
    )

    if (-not $Watch.ok) { return [pscustomobject]@{ ok = $false; error = $Watch.error } }
    try { $Watch.Process.WaitForExit($TimeoutMs) | Out-Null } catch { }

    $text = Get-Content -LiteralPath $Watch.OutputPath -Raw -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $Watch.OutputPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $Watch.ReadyPath -Force -ErrorAction SilentlyContinue
    if (-not $text) { return [pscustomobject]@{ ok = $false; error = 'the watch produced no result' } }

    $data = $null
    try { $data = $text.Trim() | ConvertFrom-Json } catch { $data = $null }
    if ($null -eq $data) { return [pscustomobject]@{ ok = $false; error = 'unparseable output from the watch'; raw = $text } }

    if ($data.changed) {
        $data | Add-Member -NotePropertyName changed_at -NotePropertyValue ([DateTime]::Parse($data.changed_utc).ToUniversalTime()) -Force
    }

    return $data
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
    'Save-DtwCapture', 'Compare-DtwCapture', 'Clear-DtwCaptureOrphans', 'Get-DtwWorkstationState',
    'ConvertTo-DtwCommandLine',
    'Get-DtwScreen', 'Get-DtwCursor', 'Move-DtwCursor',
    'Invoke-DtwClick', 'Invoke-DtwDrag', 'Send-DtwKey',
    'Find-DtwWindow', 'Get-DtwWindow', 'Step-DtwActivate', 'Get-DtwWindowAt', 'Start-DtwApp',
    'Get-DtwControls', 'Get-DtwControlValue', 'Set-DtwControlValue', 'Invoke-DtwControl', 'Close-DtwWindow',
    'Start-DtwControlWatch', 'Wait-DtwControlWatch',
    'Get-DtwTargetArgs'
)
