# Desktop-control health check - one pass, non-destructive, no Blender or Unity required.
#
# Verifies the eight capabilities the tooling is trusted for, using the disposable WinForms target:
#   1 screen capture            5 UI Automation targeting
#   2 window discovery          6 mouse clicking
#   3 DPI / coordinate mapping  7 text input (UIA ValuePattern - see the note in step 7)
#   4 cursor movement           8 before/after state verification
#
# Exit code 0 = every check passed; 1 = at least one failed. Evidence goes to evidence\health-<stamp>\.

param(
    [switch]$KeepTarget
)

$ErrorActionPreference = 'Continue'

# Resolved from this script's own location so the toolchain works from the repository instead of only
# from the folder it was first written in.
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $root
Import-Module (Join-Path $root 'DesktopTools.psm1') -Force

$app = Join-Path $root 'TestApp\bin\Release\net10.0-windows\ReaControlTarget.exe'
$title = 'REA Control Target'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$evidence = Join-Path $repo ('reports\desktop-control\health-' + $stamp)
New-Item -ItemType Directory -Force -Path $evidence | Out-Null
$log = New-Object System.Collections.Generic.List[string]
$results = New-Object System.Collections.Generic.List[object]

function Say([string]$text) {
    Write-Host $text
    $log.Add($text)
}

function Check([string]$name, [bool]$passed, [string]$detail) {
    $results.Add([pscustomobject]@{ Check = $name; Passed = $passed; Detail = $detail })
    Say ("{0,-34} {1}  {2}" -f $name, ($(if ($passed) { 'PASS' } else { 'FAIL' })), $detail)
}

function Point-FromRect([string]$rect) {
    if ($rect -match '^(-?\d+),(-?\d+) (\d+)x(\d+)$') {
        return @{ X = [int]$Matches[1]; Y = [int]$Matches[2]; W = [int]$Matches[3]; H = [int]$Matches[4] }
    }
    return $null
}

function Wait-ForTargetForeground([string]$Hwnd, [int]$TimeoutMs = 4000) {
    # Foreground activation is asynchronous on a busy interactive desktop. Do not measure cursor or
    # mouse delivery until the window manager confirms that this exact HWND owns the foreground.
    $deadline = (Get-Date).AddMilliseconds($TimeoutMs)
    $last = $null
    while ((Get-Date) -lt $deadline) {
        $last = Get-DtwWindow -Hwnd $Hwnd
        if ($last.ok -and $last.is_foreground) { return $last }
        $null = Step-DtwActivate -Hwnd $Hwnd
        Start-Sleep -Milliseconds 125
    }
    return $last
}

Say ('Desktop-control health check - ' + (Get-Date -Format 'u'))

$info = Get-DtwInfo
Say ('wdc  : ' + $info.Wdc + '  present=' + $info.WdcPresent)
Say ('uia  : ' + $info.Uia + '  present=' + $info.UiaPresent)
if (-not $info.ok) {
    Say 'RESULT: FAIL - a tool binary is missing; build tools\WindowsDesktopControl and uia-probe first.'
    exit 1
}

$state = Get-DtwWorkstationState
if ($state.locked) {
    # Fails honestly instead of measuring the lock screen and calling it a tool defect.
    Say ('BLOCKED: ' + $state.reason)
    Say 'RESULT: BLOCKED - unlock the workstation and run this check again.'
    exit 1
}

$targetPid = 0
$hwnd = ''
try {
    # ---- 1. screen capture -------------------------------------------------
    $shot0 = Save-DtwCapture -Out (Join-Path $evidence '0-before.png')
    Check '1 screen capture' ([bool]$shot0.ok -and [bool]$shot0.matches_physical_screen) `
        ("png " + $shot0.png_size + ", physical screen " + $shot0.physical_screen)

    $screen = Get-DtwScreen
    $captureSizeOk = ($shot0.png_size -eq $screen.screen_px)
    Check '3 DPI / coordinates' ([bool]$screen.ok -and $screen.dpi_awareness_verified -eq 'per-monitor' -and $captureSizeOk) `
        ("awareness=" + $screen.dpi_awareness_verified + ", screen " + $screen.screen_px + ", dpi " + $screen.system_dpi + ", scale " + $screen.dpi_scale_percent + '%')

    # ---- 2. window discovery ----------------------------------------------
    $launch = Start-DtwApp -Path $app -TimeoutMs 20000
    $targetPid = [int]$launch.launched_pid
    $hwnd = [string]$launch.target_hwnd
    $found = Find-DtwWindow -Title $title
    $rect = Get-DtwWindow -Hwnd $hwnd
    $discoveryOk = [bool]$launch.ok -and [bool]$found.ok -and ($rect.target_pid -eq $targetPid)
    Check '2 window discovery' $discoveryOk ("pid $targetPid, hwnd $hwnd, class " + $rect.target_class)
    if (-not $discoveryOk) { throw 'the target application did not start with a discoverable window' }

    $foreground = Wait-ForTargetForeground -Hwnd $hwnd
    if (-not $foreground.ok -or -not $foreground.is_foreground) {
        throw "the target window did not become foreground before input validation"
    }

    # ---- 4. cursor movement ----------------------------------------------
    # Exactness is the assertion, and it is justified by measurement: tools\diagnose-cursor-position.ps1
    # moves to three coordinates in isolation and gets exact readbacks in the same process and in a
    # separate one, with no drift 400 ms later. So a miss here means something else moved the pointer, not
    # that the tool rounds; relaxing the assertion would hide exactly the case worth knowing about. The
    # message names both readings so an interference event is recognisable from the log.
    $move = Move-DtwCursor -X 600 -Y 400
    $cursor = Get-DtwCursor
    Check '4 cursor movement' ([bool]$move.exact -and $cursor.cursor -eq '600,400') `
        ("requested 600,400 - tool readback " + $move.cursor_after + ", script readback " + $cursor.cursor)

    # ---- 5. UIA targeting -------------------------------------------------
    # Address every UIA operation by the unique handle returned by launch.  A name lookup can bind
    # a transient window while this run's target is being activated.
    $controls = Get-DtwControls -Hwnd $hwnd
    $box = $controls.controls | Where-Object { $_.automation_id -eq 'InputBox' } | Select-Object -First 1
    $button = $controls.controls | Where-Object { $_.automation_id -eq 'VerifyButton' } | Select-Object -First 1
    $counter = $controls.controls | Where-Object { $_.automation_id -eq 'ClickCountBox' } | Select-Object -First 1
    $targetingOk = $null -ne $box -and $null -ne $button -and $null -ne $counter
    Check '5 UIA targeting' $targetingOk ("controls=" + $controls.control_count + ", field center=" + $box.center + ", button center=" + $button.center)
    if (-not $targetingOk) { throw 'the expected controls were not exposed through UI Automation' }

    # ---- 6. mouse click ---------------------------------------------------
    $before = Get-DtwControlValue -Hwnd $hwnd -Id ClickCountBox
    $afterValue = $before.value
    $hit = $null
    $click = $null
    $focusOk = $false
    $attempt = 0

    # A window can lose foreground between discovery and injected input (for example, when the
    # compositor services a capture). Re-focus, re-read the control's physical centre, and retry one
    # time only if the first verified click did not update the disposable target.
    for ($attempt = 1; $attempt -le 2 -and $afterValue -eq $before.value; $attempt++) {
        $foreground = Wait-ForTargetForeground -Hwnd $hwnd
        $focusOk = [bool]$foreground.ok -and [bool]$foreground.is_foreground
        $fresh = Get-DtwControls -Hwnd $hwnd
        $freshButton = $fresh.controls | Where-Object { $_.automation_id -eq 'VerifyButton' } | Select-Object -First 1
        if (-not $focusOk -or -not $freshButton) {
            Start-Sleep -Milliseconds 200
            continue
        }

        $buttonX = [int]$freshButton.center.Split(',')[0]
        $buttonY = [int]$freshButton.center.Split(',')[1]
        $moved = Move-DtwCursor -X $buttonX -Y $buttonY
        $hit = Get-DtwWindowAt -X $buttonX -Y $buttonY
        if ($moved.exact -and $hit.root_pid -eq $targetPid) {
            $click = Invoke-DtwClick -X $buttonX -Y $buttonY -Button left
            $deadline = (Get-Date).AddMilliseconds(1800)
            while ((Get-Date) -lt $deadline) {
                $now = Get-DtwControlValue -Hwnd $hwnd -Id ClickCountBox
                if ($now.value -and $now.value -ne $before.value) { $afterValue = $now.value; break }
                Start-Sleep -Milliseconds 100
            }
        }

        if ($afterValue -eq $before.value) { Start-Sleep -Milliseconds 250 }
    }
    $clickOk = $focusOk -and $null -ne $click -and [bool]$click.ok -and ($hit.root_pid -eq $targetPid) -and ($afterValue -ne $before.value)
    Check '6 mouse clicking' $clickOk ("attempts " + ($attempt - 1) + ", hit pid " + $hit.root_pid + ", click exit " + $click.exit_code + ", counter '" + $before.value + "' -> '" + $afterValue + "'")

    # ---- 7. text input ----------------------------------------------------
    # The verified text path is UI Automation's ValuePattern. Injected unicode typing is NOT part of
    # this check because it was never verified; see FEASIBILITY.md.
    $text = 'health-' + $stamp
    $set = Set-DtwControlValue -Hwnd $hwnd -Id InputBox -Text $text
    $read = Get-DtwControlValue -Hwnd $hwnd -Id InputBox
    Check '7 text input (UIA set)' ([bool]$set.round_trip_matches -and $read.value -eq $text) ("wrote and read back '" + $read.value + "'")

    # ---- 8. before/after verification -------------------------------------
    Start-Sleep -Milliseconds 250
    $shot1 = Save-DtwCapture -Out (Join-Path $evidence '1-after.png')
    $window = Point-FromRect $rect.target_rect
    $diff = Compare-DtwCapture -Before (Join-Path $evidence '0-before.png') -After (Join-Path $evidence '1-after.png') `
        -Crop ("{0},{1},{2},{3}" -f $window.X, $window.Y, $window.W, $window.H) -Threshold 8 -Step 2
    Check '8 before/after verification' ([bool]$shot1.ok -and [double]$diff.changed_percent -gt 1) `
        ("window region changed " + $diff.changed_percent + "% (mean delta " + $diff.mean_delta + ')')
}
catch {
    Say ('ABORTED: ' + $_.Exception.Message)
}
finally {
    if ($targetPid -gt 0 -and -not $KeepTarget) {
        $closed = Close-DtwWindow -Hwnd $hwnd
        $deadline = (Get-Date).AddSeconds(8)
        while ((Get-Date) -lt $deadline -and (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) {
            Start-Sleep -Milliseconds 200
        }
        $alive = [bool](Get-Process -Id $targetPid -ErrorAction SilentlyContinue)
        if (-not $closed.ok -or $alive) {
            Stop-Process -Id $targetPid -Force -ErrorAction SilentlyContinue
            Say 'cleanup: the target did not close normally and was stopped'
        }
    }

    Say ''
    $passed = ($results | Where-Object Passed).Count
    Say ("RESULT: {0} of {1} checks passed" -f $passed, $results.Count)
    foreach ($r in $results | Where-Object { -not $_.Passed }) {
        Say ("  FAILED: {0} - {1}" -f $r.Check, $r.Detail)
    }

    $results | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $evidence 'health.json') -Encoding utf8
    $log | Set-Content -LiteralPath (Join-Path $evidence 'health.log') -Encoding utf8
    Say ('evidence: ' + $evidence)

    if ($passed -ne $results.Count -or $results.Count -lt 8) { exit 1 }
    exit 0
}
