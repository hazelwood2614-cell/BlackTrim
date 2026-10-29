# diagnose-cursor-position.ps1 - is the cursor readback off by rounding, or is something moving the pointer?
#
# The desktop-control health check asserted an exact landing (600,400). It failed once at 602,399 and, on
# a retry, the follow-up read in a separate process was 771,433 - 171 px away. Two very different
# behaviours, so this measures the mechanism instead of guessing:
#
#   * reads the Windows settings that can move the pointer on their own (Snap To default button, and the
#     mouse acceleration curve) without changing them;
#   * for three coordinates, runs one `wdc move` and records its own in-process readback (120 ms after
#     SendInput, with the SetCursorPos correction and its return value);
#   * immediately reads the position again from a *separate* process, and once more after a pause, so a
#     pointer that keeps moving after the move is visible in the record.
#
# Nothing here clicks, activates a window or opens a dialog: the measurement would contaminate itself.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\diagnose-cursor-position.ps1
param(
    [string]$Out = 'reports\desktop-control\cursor-diagnostic.json'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$wdc = Join-Path $root 'tools\WindowsDesktopControl\bin\Release\net10.0-windows\wdc.exe'
if (-not (Test-Path -LiteralPath $wdc)) {
    $wdc = Join-Path $root 'tools\WindowsDesktopControl\bin\Debug\net10.0-windows\wdc.exe'
}
if (-not (Test-Path -LiteralPath $wdc)) { throw "wdc.exe not found - build tools\WindowsDesktopControl first" }

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class CursorSettings {
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SystemParametersInfo(uint action, uint param, IntPtr data, uint flags);

    public static int SnapToDefaultButton() {
        var buffer = Marshal.AllocHGlobal(4);
        try {
            // SPI_GETSNAPTODEFBUTTON = 0x005F, parameter is a BOOL the API writes into the buffer
            if (!SystemParametersInfo(0x005F, 0, buffer, 0)) { return -1; }
            return Marshal.ReadInt32(buffer);
        } finally { Marshal.FreeHGlobal(buffer); }
    }

    public static int[] Mouse() {
        var buffer = Marshal.AllocHGlobal(12);
        try {
            // SPI_GETMOUSE = 0x0003: threshold1, threshold2, acceleration (an int[3])
            if (!SystemParametersInfo(0x0003, 0, buffer, 0)) { return new[] { -1, -1, -1 }; }
            var values = new int[3];
            Marshal.Copy(buffer, values, 0, 3);
            return values;
        } finally { Marshal.FreeHGlobal(buffer); }
    }
}
'@

function Invoke-Wdc([string[]]$arguments) {
    # --json is what makes the tool's facts readable: without it the tool prints human text, and a
    # diagnostic that cannot read the readback is measuring nothing.
    $raw = & $wdc @arguments '--json' 2>&1
    $text = ($raw | Out-String).Trim()
    try { return ($text | ConvertFrom-Json) } catch { return $null }
}

function Cursor-Now {
    $c = Invoke-Wdc @('cursor')
    if ($c -and $c.cursor) { return $c.cursor }
    return 'unreadable'
}

# Other automation must not be running, or the measurement describes it rather than the tool.
$others = @(Get-Process -Name ReaVideoTrim, ffmpeg, WinFormsTarget, python, pythonw -ErrorAction SilentlyContinue)
$automation = @(Get-CimInstance Win32_Process |
    Where-Object { $_.Name -match 'powershell|pwsh' -and $_.CommandLine -match 'regression\.ps1|mission004a|Test-DesktopControlHealth|gui-verify|milestone-c|mission003' })

$snap = [CursorSettings]::SnapToDefaultButton()
$mouse = [CursorSettings]::Mouse()

$points = @(@(600, 400), @(320, 700), @(940, 240))
$measurements = @()
foreach ($point in $points) {
    $x = $point[0]; $y = $point[1]
    $move = Invoke-Wdc @('move', "$x", "$y")
    $immediate = Cursor-Now
    Start-Sleep -Milliseconds 400
    $afterPause = Cursor-Now
    $steps = @($move.move_steps) | Where-Object { $_ }
    $measurements = @($measurements) + [pscustomobject]@{
        requested        = "$x,$y"
        sendinput        = ($steps | Where-Object { $_ -match 'SendInput returned' } | Select-Object -First 1)
        tool_cursor_after = $move.cursor_after
        tool_exact       = $move.exact
        setcursorpos     = $move.setcursorpos_result
        tool_after_correction = $move.cursor_after_correction
        separate_process_immediate = $immediate
        separate_process_after_400ms = $afterPause
        moved_between_reads = ($immediate -ne $afterPause)
    }
}

$report = [pscustomobject]@{
    measured_at = (Get-Date).ToString('o')
    tool        = $wdc
    settings    = [pscustomobject]@{
        snap_to_default_button = $snap      # 0 = off, 1 = on, -1 = query failed
        mouse_threshold1       = $mouse[0]
        mouse_threshold2       = $mouse[1]
        mouse_acceleration     = $mouse[2]
    }
    concurrent_processes = [pscustomobject]@{
        named      = @($others | ForEach-Object { "$($_.ProcessName):$($_.Id)" })
        automation = @($automation | ForEach-Object { "$($_.ProcessId): $($_.CommandLine.Substring(0, [Math]::Min(70, $_.CommandLine.Length)))" })
    }
    measurements = $measurements
}
$path = Join-Path $root $Out
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $path -Encoding UTF8

$report | ConvertTo-Json -Depth 6
