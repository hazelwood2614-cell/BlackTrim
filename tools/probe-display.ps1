# probe-display.ps1 - is the console currently presenting frames?
#
# Answers two questions with evidence instead of inference:
#   1. does Desktop Duplication return a frame at all (bounded wait, no hang)?
#   2. is that frame black (display off / not composited) or real content?
#
# Exit 0 = a real, non-black frame was captured. Exit 1 = the desktop is not presenting.

param([int]$WaitSeconds = 10)

$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
$wdc = Join-Path $root 'tools\WindowsDesktopControl\bin\Release\net10.0-windows\wdc.exe'
$out = Join-Path $env:TEMP ('probe-display-' + (Get-Date -Format 'HHmmss') + '.png')

Add-Type -AssemblyName System.Drawing

function Wait-Capture([string]$path, [int]$seconds) {
    $proc = Start-Process -FilePath $wdc -ArgumentList @('capture', '--out', $path, '--json') -PassThru -WindowStyle Hidden -RedirectStandardOutput ($path + '.json')
    if (-not $proc.WaitForExit($seconds * 1000)) {
        try { $proc.Kill() } catch { }
        return @{ captured = $false; reason = "no frame within $seconds s (Desktop Duplication is not presenting)" }
    }
    if (-not (Test-Path $path)) {
        return @{ captured = $false; reason = "wdc exited $($proc.ExitCode) without writing a png: " + ((Get-Content ($path + '.json') -Raw -ErrorAction SilentlyContinue) -replace '\s+', ' ') }
    }
    return @{ captured = $true; reason = 'frame written' }
}

function Brightness([string]$path) {
    $bmp = [System.Drawing.Bitmap]::FromFile($path)
    try {
        $sum = 0.0; $n = 0
        for ($y = 0; $y -lt $bmp.Height; $y += 16) {
            for ($x = 0; $x -lt $bmp.Width; $x += 16) {
                $c = $bmp.GetPixel($x, $y)
                $sum += ($c.R + $c.G + $c.B) / 3.0
                $n++
            }
        }
        return [Math]::Round($sum / [Math]::Max(1, $n), 1)
    }
    finally { $bmp.Dispose() }
}

Write-Output ('probe-display ' + (Get-Date -Format 'u'))
Write-Output ('session ' + [System.Diagnostics.Process]::GetCurrentProcess().SessionId +
    ', foreground hwnd ' + [bool](Get-Process -Id $PID).MainWindowHandle)

$first = Wait-Capture $out $WaitSeconds
Write-Output ('attempt 1 (as-is): ' + $first.reason)

if (-not $first.captured) {
    # Ask Windows to keep the display on for this process and nudge the pointer: a synthesized
    # input is what normally brings a sleeping display back.
    Write-Output 'waking the display: SetThreadExecutionState + pointer move'
    Add-Type -TypeDefinition @'
using System;using System.Runtime.InteropServices;
public class Wake {
 [DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint f);
 [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
 public static void Now() { SetThreadExecutionState(0x80000000u | 0x00000002u); SetCursorPos(420, 420); SetCursorPos(421, 421); }
}
'@
    [Wake]::Now() | Out-Null
    Start-Sleep -Seconds 2

    $out2 = $out -replace '\.png$', '-after-wake.png'
    $second = Wait-Capture $out2 $WaitSeconds
    Write-Output ('attempt 2 (after wake): ' + $second.reason)
    if ($second.captured) { $out = $out2; $first = $second }
}

if ($first.captured) {
    $size = (Get-Item $out).Length
    $bright = Brightness $out
    Write-Output ("captured {0} bytes, mean brightness {1}" -f $size, $bright)
    if ($bright -lt 2.0) {
        Write-Output 'RESULT: the frame is black - the desktop is not composited (display off or session not shown)'
        exit 1
    }
    Write-Output ("RESULT: live frame at $out")
    exit 0
}

Write-Output 'RESULT: no frames - desktop control cannot verify anything right now'
exit 1
