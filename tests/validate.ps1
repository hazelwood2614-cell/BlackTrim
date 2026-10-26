# validate.ps1 - Mission 001 Phase 4 automated validation.
#
# Drives the shipped application through its command-line modes (the same probe / frame-decode /
# export code the window uses), then verifies the results with ffprobe and with independent FFmpeg
# decodes. Writes a machine-readable report and a human-readable log; exits non-zero if any check
# fails.
#
# Usage:  powershell -ExecutionPolicy Bypass -File tests\validate.ps1
#         add -RegenerateMedia to rebuild the 20 s test clip first.
#         add -AppExe <path> to verify a specific binary (e.g. a clean build) instead of the
#         default bin\Release output, and -ReportSuffix <text> to keep its report separate.

param(
    [switch]$RegenerateMedia,
    [string]$AppExe = '',
    [string]$ReportSuffix = ''
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$inv = [System.Globalization.CultureInfo]::InvariantCulture

$root = Split-Path -Parent $PSScriptRoot
$exe = if ($AppExe) { (Resolve-Path -LiteralPath $AppExe).Path } else { Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe' }
$mediaDir = Join-Path $root 'media'
$outDir = Join-Path $mediaDir 'out'
$reportDir = Join-Path $root 'reports'
$frameDir = Join-Path $reportDir 'frames'
$refDir = Join-Path $reportDir 'reference'
$logDir = Join-Path $root 'logs'
$source = Join-Path $mediaDir 'test_20s.mp4'
$output = Join-Path $outDir 'trim_5-12.mp4'

foreach ($d in @($mediaDir, $outDir, $reportDir, $frameDir, $refDir, $logDir)) {
    New-Item -ItemType Directory -Force -Path $d | Out-Null
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logPath = Join-Path $logDir "validate-$stamp$ReportSuffix.log"
$script:checks = @()
$script:logLines = @()

function Log([string]$text) {
    Write-Host $text
    $script:logLines += $text
}

function Add-Check {
    param(
        [string]$Id,
        [string]$Description,
        [string]$Expected,
        [string]$Actual,
        [bool]$Pass,
        [string]$Note = ''
    )
    $script:checks += [pscustomobject]@{
        id          = $Id
        description = $Description
        expected    = $Expected
        actual      = $Actual
        pass        = $Pass
        note        = $Note
    }
    $mark = if ($Pass) { 'PASS' } else { 'FAIL' }
    Log ("[{0}] {1}  {2}" -f $mark, $Id, $Description)
    Log ("        expected: {0}" -f $Expected)
    Log ("        actual  : {0}" -f $Actual)
    if ($Note) { Log ("        note    : {0}" -f $Note) }
}

function Invoke-Tool {
    param([string]$Exe, [string[]]$Arguments)
    # Start-Process is used instead of the call operator on purpose: the application is a GUI
    # subsystem executable, and PowerShell does not wait for those, which made file checks race
    # the process. Redirect files also capture stderr, where FFmpeg writes what we parse.
    $outFile = [System.IO.Path]::GetTempFileName()
    $errFile = [System.IO.Path]::GetTempFileName()
    $quoted = foreach ($a in $Arguments) {
        if ($a -match '\s|"') { '"' + ($a -replace '"', '\"') + '"' } else { $a }
    }
    try {
        $p = Start-Process -FilePath $Exe -ArgumentList $quoted -RedirectStandardOutput $outFile `
            -RedirectStandardError $errFile -NoNewWindow -Wait -PassThru
        $text = ((Get-Content -LiteralPath $outFile -Raw) + "`n" + (Get-Content -LiteralPath $errFile -Raw))
        return [pscustomobject]@{
            ExitCode = $p.ExitCode
            StdOut   = $text
        }
    }
    finally {
        Remove-Item -LiteralPath $outFile, $errFile -Force -ErrorAction SilentlyContinue
    }
}

function Get-ProbeJson([string]$Path) {
    $r = Invoke-Tool 'ffprobe' @('-hide_banner', '-v', 'error', '-print_format', 'json',
        '-show_format', '-show_streams', $Path)
    if ($r.ExitCode -ne 0) { throw "ffprobe failed on $Path" }
    return ($r.StdOut | ConvertFrom-Json)
}

function Get-VideoStream($probe) {
    return ($probe.streams | Where-Object { $_.codec_type -eq 'video' } | Select-Object -First 1)
}

function Get-AudioStream($probe) {
    return ($probe.streams | Where-Object { $_.codec_type -eq 'audio' } | Select-Object -First 1)
}

function Get-Psnr([string]$Reference, [string]$Test) {
    $r = Invoke-Tool 'ffmpeg' @('-hide_banner', '-nostdin', '-v', 'info', '-i', $Reference, '-i', $Test,
        '-lavfi', 'psnr', '-f', 'null', '-')
    $m = [regex]::Match($r.StdOut, 'average:([0-9.]+|inf|nan)')
    if (-not $m.Success) { return $null }
    $value = $m.Groups[1].Value
    if ($value -eq 'inf') { return 999.0 }
    if ($value -eq 'nan') { return $null }
    return [double]::Parse($value, $inv)
}

function Extract-Frame([string]$Video, [double]$At, [string]$Out) {
    # Output-side seek: decodes from the beginning and discards up to the timestamp, so the frame
    # produced is the one at that time. Independent of the application's own seek path.
    $seconds = $At.ToString('0.######', $inv)
    $r = Invoke-Tool 'ffmpeg' @('-hide_banner', '-nostdin', '-v', 'error', '-y', '-i', $Video,
        '-ss', $seconds, '-frames:v', '1', '-an', $Out)
    return (Test-Path $Out) -and ((Get-Item $Out).Length -gt 0)
}

Log "=================================================================="
Log "Mission 001 - automated validation"
Log ("started        : {0}" -f (Get-Date -Format 's'))
Log ("project root   : {0}" -f $root)
Log ("application    : {0}" -f $exe)
Log "=================================================================="

# ---------------------------------------------------------------- 0. tooling + sample media
Log ''
Log '-- 0. Tooling and sample media -----------------------------------'

$haveFfmpeg = [bool](Get-Command ffmpeg -ErrorAction SilentlyContinue)
$haveFfprobe = [bool](Get-Command ffprobe -ErrorAction SilentlyContinue)
$ffmpegVersion = if ($haveFfmpeg) { (Invoke-Tool 'ffmpeg' @('-version')).StdOut.Split("`n")[0] } else { 'not found' }
$ffprobeVersion = if ($haveFfprobe) { (Invoke-Tool 'ffprobe' @('-version')).StdOut.Split("`n")[0] } else { 'not found' }
Log ("ffmpeg  : {0}" -f $ffmpegVersion)
Log ("ffprobe : {0}" -f $ffprobeVersion)

Add-Check -Id 'T01' -Description 'FFmpeg and ffprobe are available' -Expected 'both on PATH' `
    -Actual ("ffmpeg={0} ffprobe={1}" -f $haveFfmpeg, $haveFfprobe) -Pass ($haveFfmpeg -and $haveFfprobe)

if (-not (Test-Path $exe)) {
    if ($AppExe) { throw "The supplied -AppExe does not exist: $AppExe" }
    Log "application not built; running dotnet build"
    & dotnet build (Join-Path $root 'src\ReaVideoTrim') -c Release --nologo | Out-Null
}

Add-Check -Id 'T02' -Description 'Application is built' -Expected 'ReaVideoTrim.exe exists' `
    -Actual $exe -Pass (Test-Path $exe)

if ($RegenerateMedia -or -not (Test-Path $source)) {
    Log 'generating the 20 s test clip (1280x720, 30 fps, frame counter, 1 kHz tone)'
    $vf = "drawtext=fontfile='C\:/Windows/Fonts/arial.ttf':text='FRAME %{n}  T=%{pts\:hms}':fontcolor=white:fontsize=48:x=40:y=40:box=1:boxcolor=black@0.65:boxborderw=12"
    $gen = Invoke-Tool 'ffmpeg' @('-hide_banner', '-loglevel', 'error', '-y',
        '-f', 'lavfi', '-i', 'testsrc2=size=1280x720:rate=30:duration=20',
        '-f', 'lavfi', '-i', 'sine=frequency=1000:sample_rate=48000:duration=20',
        '-vf', $vf, '-c:v', 'libx264', '-preset', 'veryfast', '-crf', '20', '-pix_fmt', 'yuv420p',
        '-g', '60', '-keyint_min', '60', '-sc_threshold', '0',
        '-c:a', 'aac', '-b:a', '192k', '-shortest', $source)
    if ($gen.ExitCode -ne 0) { throw ('Failed to generate the test clip: ' + $gen.StdOut) }
}

$sourceProbe = Get-ProbeJson $source
$sourceVideo = Get-VideoStream $sourceProbe
$sourceAudio = Get-AudioStream $sourceProbe
$sourceDuration = [double]::Parse($sourceProbe.format.duration, $inv)
$sourceRate = $sourceVideo.r_frame_rate

Log ''
Log '-- source video properties ---------------------------------------'
Log ("path      : {0}" -f $source)
Log ("sha256    : {0}" -f (Get-FileHash -Algorithm SHA256 $source).Hash.ToLowerInvariant())
Log ("duration  : {0:0.000} s" -f $sourceDuration)
Log ("video     : {0} {1}x{2} {3} fps, {4} frames" -f $sourceVideo.codec_name, $sourceVideo.width, $sourceVideo.height, $sourceRate, $sourceVideo.nb_frames)
Log ("audio     : {0} {1} Hz, {2} channel(s)" -f $sourceAudio.codec_name, $sourceAudio.sample_rate, $sourceAudio.channels)

Add-Check -Id 'S01' -Description 'Source clip is 20 s, 1280x720, 30 fps, with audio' `
    -Expected 'duration 20.000 s, 1280x720, 30/1 fps, 600 frames, aac audio' `
    -Actual ("{0:0.000} s, {1}x{2}, {3} fps, {4} frames, {5}" -f $sourceDuration, $sourceVideo.width, $sourceVideo.height, $sourceRate, $sourceVideo.nb_frames, $sourceAudio.codec_name) `
    -Pass ([math]::Abs($sourceDuration - 20.0) -lt 0.05 -and $sourceVideo.width -eq 1280 -and $sourceVideo.height -eq 720 -and $sourceRate -eq '30/1' -and $sourceVideo.nb_frames -eq 600 -and $sourceAudio.codec_name -eq 'aac')

# ---------------------------------------------------------------- 1. import (probe)
Log ''
Log '-- 1. Import ------------------------------------------------------'

$probeReport = Join-Path $reportDir 'probe.json'
$r = Invoke-Tool $exe @('--probe', $source, '--report', $probeReport)
$probeExit = $r.ExitCode
$appProbe = if (Test-Path $probeReport) { Get-Content $probeReport -Raw | ConvertFrom-Json } else { $null }

Add-Check -Id 'I01' -Description 'Application imports the clip and reports its properties' `
    -Expected 'exit 0 and matching width/height/duration' `
    -Actual ("exit {0}; {1}x{2}, {3:0.000} s" -f $probeExit, $appProbe.width, $appProbe.height, $appProbe.duration_s) `
    -Pass ($probeExit -eq 0 -and $appProbe.width -eq 1280 -and $appProbe.height -eq 720 -and [math]::Abs($appProbe.duration_s - 20.0) -lt 0.05)

# ---------------------------------------------------------------- 2. preview / seek
Log ''
Log '-- 2. Preview: seek to several timestamps -------------------------'

$seekTimes = @(0.0, 5.0, 8.0, 12.0, 19.9)
$seekFailures = @()
foreach ($t in $seekTimes) {
    $label = $t.ToString('0.000', $inv)
    $png = Join-Path $frameDir ("grab-{0}.png" -f $label)
    $rep = Join-Path $reportDir ("grab-{0}.json" -f $label)
    $res = Invoke-Tool $exe @('--grab', $source, '--at', $label, '--out', $png, '--report', $rep)
    if ($res.ExitCode -ne 0 -or -not (Test-Path $png)) {
        $seekFailures += "$label s: exit $($res.ExitCode)"
        Add-Check -Id ("P{0}" -f $label) -Description ("Seek to {0} s" -f $label) `
            -Expected 'a decoded frame PNG' -Actual ("exit {0}" -f $res.ExitCode) -Pass $false
        continue
    }

    # Independent decode of the same timestamp, then compare the two images.
    $ref = Join-Path $refDir ("ref-{0}.png" -f $label)
    $gotRef = Extract-Frame -Video $source -At $t -Out $ref
    $psnr = if ($gotRef) { Get-Psnr -Reference $ref -Test $png } else { $null }
    $pass = $gotRef -and ($null -ne $psnr) -and ($psnr -ge 30.0)
    if (-not $pass) { $seekFailures += $label }

    Add-Check -Id ("P{0}" -f $label) -Description ("Preview frame at {0} s matches an independent decode" -f $label) `
        -Expected 'PSNR >= 30 dB against ffmpeg output-side seek' `
        -Actual ("PSNR {0} dB, {1} bytes" -f ($(if ($null -eq $psnr) { 'n/a' } else { $psnr.ToString('0.0', $inv) })), (Get-Item $png).Length) `
        -Pass $pass
}

Add-Check -Id 'P00' -Description 'Seeking works at every sampled timestamp' `
    -Expected 'all of 0, 5, 8, 12, 19.9 s decode' -Actual ($(if ($seekFailures.Count -eq 0) { 'all decoded' } else { 'failed: ' + ($seekFailures -join ', ') })) `
    -Pass ($seekFailures.Count -eq 0) -Note 'The 19.9 s probe is the one that would clamp to the last frame if the seek were off by a frame.'

# ---------------------------------------------------------------- 3. trim + export
Log ''
Log '-- 3. Trim 5.000 -> 12.000 s and export --------------------------'

if (Test-Path $output) { Remove-Item -Force $output }
$exportReport = Join-Path $reportDir 'export-5-12.json'
$exportLog = Join-Path $logDir 'export-5-12.ffmpeg.log'
if (Test-Path $exportReport) { Remove-Item -Force $exportReport }

$export = Invoke-Tool $exe @('--export', $source, '--start', '5', '--end', '12', '--out', $output,
    '--log', $exportLog, '--report', $exportReport)
$exportExit = $export.ExitCode
$exportJson = if (Test-Path $exportReport) { Get-Content $exportReport -Raw | ConvertFrom-Json } else { $null }

Add-Check -Id 'E01' -Description 'Export completes with exit code 0' `
    -Expected 'exit 0' -Actual ("exit {0}" -f $exportExit) -Pass ($exportExit -eq 0) `
    -Note 'ffmpeg log: logs\export-5-12.ffmpeg.log'

Add-Check -Id 'E02' -Description 'Export produced a non-empty file' `
    -Expected 'file exists and is > 100 kB' `
    -Actual ($(if (Test-Path $output) { "{0:N0} bytes" -f (Get-Item $output).Length } else { 'missing' })) `
    -Pass ((Test-Path $output) -and ((Get-Item $output).Length -gt 100000))

if (-not (Test-Path $output)) {
    Log ''
    Log 'export produced no file; skipping the remaining checks'
} else {

    $outProbe = Get-ProbeJson $output
    $outVideo = Get-VideoStream $outProbe
    $outAudio = Get-AudioStream $outProbe
    $outDuration = [double]::Parse($outProbe.format.duration, $inv)
    $outFrames = [int]$outVideo.nb_frames

    Log ''
    Log '-- 4. Output verification ----------------------------------------'
    Log ("path      : {0}" -f $output)
    Log ("sha256    : {0}" -f (Get-FileHash -Algorithm SHA256 $output).Hash.ToLowerInvariant())
    Log ("duration  : {0:0.000} s" -f $outDuration)
    Log ("video     : {0} {1}x{2} {3} fps, {4} frames" -f $outVideo.codec_name, $outVideo.width, $outVideo.height, $outVideo.r_frame_rate, $outVideo.nb_frames)
    Log ("audio     : {0} {1} Hz, {2} channel(s)" -f $outAudio.codec_name, $outAudio.sample_rate, $outAudio.channels)
    Log ("size      : {0:N0} bytes" -f (Get-Item $output).Length)

    Add-Check -Id 'V01' -Description 'Output duration is approximately 7 s' `
        -Expected '7.000 s +/- 0.05' -Actual ("{0:0.000} s" -f $outDuration) `
        -Pass ([math]::Abs($outDuration - 7.0) -le 0.05)

    Add-Check -Id 'V02' -Description 'Output frame count equals 7 s at 30 fps' `
        -Expected '210 frames' -Actual ("{0} frames" -f $outFrames) -Pass ($outFrames -eq 210)

    Add-Check -Id 'V03' -Description 'Output resolution and video codec match the source' `
        -Expected 'h264 1280x720' -Actual ("{0} {1}x{2}" -f $outVideo.codec_name, $outVideo.width, $outVideo.height) `
        -Pass ($outVideo.codec_name -eq 'h264' -and $outVideo.width -eq 1280 -and $outVideo.height -eq 720)

    Add-Check -Id 'V04' -Description 'Output has one video stream and one AAC audio stream' `
        -Expected 'video h264 + audio aac 48000 Hz' `
        -Actual ("video {0}; audio {1} {2} Hz {3} ch" -f $outVideo.codec_name, $outAudio.codec_name, $outAudio.sample_rate, $outAudio.channels) `
        -Pass ($null -ne $outAudio -and $outAudio.codec_name -eq 'aac' -and [int]$outAudio.sample_rate -eq 48000)

    # Full decode of every frame: a corrupt or truncated file fails here.
    $decode = Invoke-Tool 'ffmpeg' @('-hide_banner', '-nostdin', '-v', 'error', '-i', $output, '-f', 'null', '-')
    $decodeErrors = ($decode.StdOut | Out-String).Trim()
    Add-Check -Id 'V05' -Description 'Output decodes cleanly, every frame, no errors' `
        -Expected 'ffmpeg exit 0 with empty error output' `
        -Actual ("exit {0}; errors: {1}" -f $decode.ExitCode, $(if ($decodeErrors) { $decodeErrors.Substring(0, [Math]::Min(200, $decodeErrors.Length)) } else { 'none' })) `
        -Pass ($decode.ExitCode -eq 0 -and $decodeErrors.Length -eq 0)

    # Audio is present and is not silence.
    $volume = Invoke-Tool 'ffmpeg' @('-hide_banner', '-nostdin', '-i', $output, '-af', 'volumedetect', '-f', 'null', '-')
    $volText = $volume.StdOut | Out-String
    $meanMatch = [regex]::Match($volText, 'mean_volume:\s*(-?[0-9.]+|-inf) dB')
    $meanVolume = if ($meanMatch.Success) { $meanMatch.Groups[1].Value } else { 'n/a' }
    $hasSignal = $meanMatch.Success -and $meanMatch.Groups[1].Value -ne '-inf' -and
        ([double]::Parse($meanMatch.Groups[1].Value, $inv) -gt -60)
    Add-Check -Id 'V06' -Description 'Output audio carries the 1 kHz tone (not silence)' `
        -Expected 'mean_volume greater than -60 dB' -Actual ("mean_volume {0} dB" -f $meanVolume) -Pass $hasSignal

    # Frame content at the boundaries: the first output frame must be the source frame at 5.000 s
    # and the last output frame the source frame at 11.967 s (frame 359).
    $outFirst = Join-Path $refDir 'out-first.png'
    $outLast = Join-Path $refDir 'out-last.png'
    $srcFirst = Join-Path $refDir 'src-at-5.000.png'
    $srcLast = Join-Path $refDir 'src-at-11.967.png'

    $lastTime = 6.966666
    $srcLastTime = 11.966666
    $okOut = (Extract-Frame -Video $output -At 0.0 -Out $outFirst) -and (Extract-Frame -Video $output -At $lastTime -Out $outLast)
    $okSrc = (Extract-Frame -Video $source -At 5.0 -Out $srcFirst) -and (Extract-Frame -Video $source -At $srcLastTime -Out $srcLast)

    $psnrFirst = if ($okOut -and $okSrc) { Get-Psnr -Reference $srcFirst -Test $outFirst } else { $null }
    $psnrLast = if ($okOut -and $okSrc) { Get-Psnr -Reference $srcLast -Test $outLast } else { $null }

    Add-Check -Id 'C01' -Description 'First output frame is the source frame at 5.000 s' `
        -Expected 'PSNR >= 30 dB (re-encode loss only)' `
        -Actual ("PSNR {0} dB" -f ($(if ($null -eq $psnrFirst) { 'n/a' } else { $psnrFirst.ToString('0.0', $inv) }))) `
        -Pass (($null -ne $psnrFirst) -and ($psnrFirst -ge 30.0)) `
        -Note 'Frame counter in the source reads FRAME 150 at 5.000 s.'

    Add-Check -Id 'C02' -Description 'Last output frame is the source frame at 11.967 s' `
        -Expected 'PSNR >= 30 dB (re-encode loss only)' `
        -Actual ("PSNR {0} dB" -f ($(if ($null -eq $psnrLast) { 'n/a' } else { $psnrLast.ToString('0.0', $inv) }))) `
        -Pass (($null -ne $psnrLast) -and ($psnrLast -ge 30.0)) `
        -Note 'Frame counter in the source reads FRAME 359 at 11.967 s; a keyframe-aligned copy would land on frame 360.'

    # The trim must not have moved the boundary to a keyframe: the source has a 2 s GOP, so a copy
    # would have started at 4.000 s (frame 120) or 6.000 s (frame 180).
    $wrongStart = Join-Path $refDir 'src-at-4.000.png'
    if (Extract-Frame -Video $source -At 4.0 -Out $wrongStart) {
        $psnrWrong = Get-Psnr -Reference $wrongStart -Test $outFirst
        $differs = ($null -eq $psnrWrong) -or ($psnrWrong -lt 25.0)
        Add-Check -Id 'C03' -Description 'Output start is not keyframe-snapped to 4.000 s' `
            -Expected 'PSNR < 25 dB against the 4.000 s frame (i.e. a different frame)' `
            -Actual ("PSNR {0} dB" -f ($(if ($null -eq $psnrWrong) { 'n/a' } else { $psnrWrong.ToString('0.0', $inv) }))) `
            -Pass $differs
    }

    # Application-reported numbers must agree with the independent probe.
    Add-Check -Id 'A01' -Description 'Application-reported output matches ffprobe' `
        -Expected 'duration and dimensions agree within 0.05 s' `
        -Actual ("app {0:0.000} s {1}x{2}; ffprobe {3:0.000} s {4}x{5}" -f $exportJson.actual_duration_s, $exportJson.width, $exportJson.height, $outDuration, $outVideo.width, $outVideo.height) `
        -Pass ([math]::Abs($exportJson.actual_duration_s - $outDuration) -le 0.05 -and $exportJson.width -eq [int]$outVideo.width -and $exportJson.height -eq [int]$outVideo.height)

    Add-Check -Id 'A02' -Description 'Application reported no warnings or errors' `
        -Expected 'error empty, warnings empty' `
        -Actual ("error='{0}' warnings={1}" -f $exportJson.error, @($exportJson.warnings).Count) `
        -Pass ([string]::IsNullOrEmpty($exportJson.error) -and @($exportJson.warnings).Count -eq 0)
}

# ---------------------------------------------------------------- 9. summary
$passed = @($script:checks | Where-Object { $_.pass }).Count
$failed = @($script:checks | Where-Object { -not $_.pass }).Count
$overall = ($failed -eq 0)

Log ''
Log '=================================================================='
Log ("checks passed : {0}" -f $passed)
Log ("checks failed : {0}" -f $failed)
Log ("result        : {0}" -f ($(if ($overall) { 'PASS' } else { 'FAIL' })))
Log '=================================================================='

$report = [pscustomobject]@{
    mission     = 'Mission 001 - CapCut import/trim/preview/export proof of concept'
    generated   = (Get-Date).ToString('o')
    result      = $(if ($overall) { 'PASS' } else { 'FAIL' })
    passed      = $passed
    failed      = $failed
    ffmpeg      = $ffmpegVersion
    ffprobe     = $ffprobeVersion
    source      = $source
    source_sha256 = (Get-FileHash -Algorithm SHA256 $source).Hash.ToLowerInvariant()
    output      = $output
    output_sha256 = $(if (Test-Path $output) { (Get-FileHash -Algorithm SHA256 $output).Hash.ToLowerInvariant() } else { '' })
    log_file    = $logPath
    checks      = $script:checks
}

$reportPath = Join-Path $reportDir "validation$ReportSuffix.json"
$report | ConvertTo-Json -Depth 8 | Set-Content -Path $reportPath -Encoding UTF8
$script:logLines | Set-Content -Path $logPath -Encoding UTF8

Log ''
Log ("report : {0}" -f $reportPath)
Log ("log    : {0}" -f $logPath)

if (-not $overall) { exit 1 }
exit 0
