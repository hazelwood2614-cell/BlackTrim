<#
sequence.ps1 - Milestone B validation (sequence playback, compositing, audio, export).

Generates its own test media, builds the fixture project, renders it, and then checks decoded output
rather than trusting ffmpeg's exit code:

  frame identity at the first and last frame, at each cut, inside the overlap, in the gap, and in the
  letterboxed single-layer window; layer precedence; the hidden track's absence; audio per tone,
  mixing and silence; duration and frame count; seeking at boundaries; missing media and invalid
  projects; cancellation; atomic destination protection; repeated-export consistency; and preview
  versus export consistency.

Measurement notes, because both of these bit an earlier run:
  * Black is checked in RGB after decoding to PNG. Limited-range YUV puts "black" at Y=16, so a
    luma threshold of 8 can never be satisfied by a correct render.
  * ffmpeg's drawbox evaluates its x expression once, at filter configuration time, so a drawbox
    "moving marker" is static. The fixtures use overlay (per-frame x) plus drawtext %{n} instead.
  * Band levels are compared against a positive control measured on the source media: AAC leaks a
    little energy into neighbouring bands, so an absolute threshold alone is misleading.

Usage: powershell -ExecutionPolicy Bypass -File tests\sequence.ps1 [-AppExe <path>] [-RegenerateMedia] [-KeepMedia]
#>

param(
    [string]$AppExe = '',
    [switch]$RegenerateMedia,
    [switch]$KeepMedia
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$inv = [System.Globalization.CultureInfo]::InvariantCulture

Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$exe = if ($AppExe) { (Resolve-Path -LiteralPath $AppExe).Path } else { Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe' }
$mediaDir = Join-Path $root 'media\sequence'
$outDir = Join-Path $root 'media\out'
$reportDir = Join-Path $root 'reports'
$logDir = Join-Path $root 'logs'
$frameDir = Join-Path $reportDir 'sequence-frames'
$projectPath = Join-Path $root 'samples\milestone-B-sequence.reatl'
$exportPath = Join-Path $outDir 'sequence-b-export.mp4'
$proxyPath = Join-Path $outDir 'sequence-b-proxy.mp4'
$stampPath = Join-Path $mediaDir '.fixtures-v3'
$fontPath = 'C\:/Windows/Fonts/consola.ttf'

foreach ($d in @($mediaDir, $outDir, $reportDir, $logDir, $frameDir)) {
    New-Item -ItemType Directory -Force -Path $d | Out-Null
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logPath = Join-Path $logDir "sequence-$stamp.log"
$script:checks = @()

function Log([string]$text) {
    Write-Host $text
    Add-Content -LiteralPath $logPath -Value $text
}

function Add-Check {
    param([string]$Id, [string]$Description, [string]$Expected, [string]$Actual, [bool]$Pass, [string]$Note = '')
    $mark = if ($Pass) { 'PASS' } else { 'FAIL' }
    $script:checks += [pscustomobject]@{ Id = $Id; Description = $Description; Expected = $Expected; Actual = $Actual; Pass = $Pass }
    Log ("[{0}] {1}  {2}" -f $mark, $Id, $Description)
    Log ("        expected: {0}" -f $Expected)
    Log ("        actual  : {0}" -f $Actual)
    if ($Note) { Log ("        note    : {0}" -f $Note) }
}

function Invoke-Tool {
    param([string]$Exe, [string[]]$Arguments)
    # Start-Process, not the call operator: the app is a GUI-subsystem executable and PowerShell does
    # not wait for those, which made file checks race the process.
    $outFile = [System.IO.Path]::GetTempFileName()
    $errFile = [System.IO.Path]::GetTempFileName()
    $quoted = foreach ($a in $Arguments) {
        if ($a -match '\s|"') { '"' + ($a -replace '"', '\"') + '"' } else { $a }
    }
    try {
        $p = Start-Process -FilePath $Exe -ArgumentList $quoted -RedirectStandardOutput $outFile `
            -RedirectStandardError $errFile -NoNewWindow -Wait -PassThru -WorkingDirectory $root
        $text = ((Get-Content -LiteralPath $outFile -Raw) + "`n" + (Get-Content -LiteralPath $errFile -Raw))
        return [pscustomobject]@{ ExitCode = $p.ExitCode; StdOut = $text }
    }
    finally {
        Remove-Item -LiteralPath $outFile, $errFile -Force -ErrorAction SilentlyContinue
    }
}

function Invoke-App([string[]]$Arguments) { return Invoke-Tool $exe $Arguments }

function Get-ProbeJson([string]$Path) {
    $r = Invoke-Tool 'ffprobe' @('-hide_banner', '-v', 'error', '-print_format', 'json',
        '-show_format', '-show_streams', $Path)
    if ($r.ExitCode -ne 0) { throw "ffprobe failed on $Path" }
    return ($r.StdOut | ConvertFrom-Json)
}

function Get-Duration([string]$Path) {
    $probe = Get-ProbeJson $Path
    return [double]::Parse($probe.format.duration, $inv)
}

function Get-FrameCount([string]$Path) {
    $r = Invoke-Tool 'ffprobe' @('-v', 'error', '-count_frames', '-select_streams', 'v:0',
        '-show_entries', 'stream=nb_read_frames', '-of', 'csv=p=0', $Path)
    return [int]::Parse(($r.StdOut.Trim() -split "`n")[0], $inv)
}

# The final frame cannot be addressed by timestamp without rounding into the one before it, so it is
# read from the end of the file instead.
function Grab-LastFrame([string]$Video, [string]$Out) {
    $r = Invoke-Tool 'ffmpeg' @('-hide_banner', '-v', 'error', '-y', '-sseof', '-0.05', '-i', $Video,
        '-frames:v', '1', '-update', '1', $Out)
    if ($r.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $Out)) { throw "could not grab the last frame of $Video" }
    return $Out
}

function Grab-Frame([string]$Video, [double]$Seconds, [string]$Out) {
    $r = Invoke-Tool 'ffmpeg' @('-hide_banner', '-v', 'error', '-y', '-ss', $Seconds.ToString('0.000000', $inv),
        '-i', $Video, '-frames:v', '1', $Out)
    if ($r.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $Out)) { throw "could not grab $Seconds s from $Video" }
    return $Out
}

# PSNR between two images, both scaled to the same size first.
function Get-Psnr([string]$Reference, [string]$Test, [int]$Width = 640, [int]$Height = 360) {
    $filter = "[0:v]scale=${Width}:${Height}:flags=bicubic[a];[1:v]scale=${Width}:${Height}:flags=bicubic[b];[a][b]psnr"
    $r = Invoke-Tool 'ffmpeg' @('-hide_banner', '-nostats', '-i', $Reference, '-i', $Test, '-lavfi', $filter, '-f', 'null', '-')
    if ($r.StdOut -match 'average:([0-9.]+|inf)') {
        if ($Matches[1] -eq 'inf') { return 99.0 }
        return [double]::Parse($Matches[1], $inv)
    }
    return -1.0
}

function Sample-Pixel([string]$Image, [int]$X, [int]$Y) {
    $bmp = [System.Drawing.Bitmap]::FromFile($Image)
    try { return $bmp.GetPixel($X, $Y) } finally { $bmp.Dispose() }
}

# Mean RGB over a coarse grid of a decoded frame. Range-independent: a black frame is (0,0,0).
function Get-MeanRgb([string]$Video, [double]$Seconds) {
    $png = Join-Path $frameDir ("mean-{0:0.000}.png" -f $Seconds)
    Grab-Frame $Video $Seconds $png | Out-Null
    $bmp = [System.Drawing.Bitmap]::FromFile($png)
    try {
        $sumR = 0; $sumG = 0; $sumB = 0; $n = 0
        for ($y = 4; $y -lt $bmp.Height; $y += 16) {
            for ($x = 4; $x -lt $bmp.Width; $x += 16) {
                $p = $bmp.GetPixel($x, $y)
                $sumR += $p.R; $sumG += $p.G; $sumB += $p.B; $n++
            }
        }
        return [pscustomobject]@{ R = $sumR / $n; G = $sumG / $n; B = $sumB / $n }
    }
    finally { $bmp.Dispose() }
}

# Mean level of one narrow frequency band over a time window. A tone that is present sits near
# -20 dB; a band with nothing in it sits far below that.
function Get-BandLevel([string]$Video, [double]$Start, [double]$Duration, [int]$Frequency) {
    $filter = "bandpass=f=${Frequency}:width_type=h:w=60,volumedetect"
    $r = Invoke-Tool 'ffmpeg' @('-hide_banner', '-nostats', '-ss', $Start.ToString('0.000000', $inv),
        '-t', $Duration.ToString('0.000000', $inv), '-i', $Video, '-af', $filter, '-f', 'null', '-')
    if ($r.StdOut -match 'mean_volume:\s*(-?[0-9.]+) dB') { return [double]::Parse($Matches[1], $inv) }
    return -120.0
}

Log '=================================================================='
Log 'Mission 002 / Milestone B - sequence playback, rendering and export'
Log ("started : {0}" -f (Get-Date -Format 's'))
Log ("app     : {0}" -f $exe)
Log '=================================================================='

if (-not (Test-Path -LiteralPath $exe)) { throw "Application not found: $exe" }

# ------------------------------------------------------------------ media

# One fixture clip: a flat distinctive colour, a marker that moves with time and a frame counter
# burned into every frame, plus an optional tone. Both visuals are per-frame, so a frozen or
# misordered render is visible in the pixels.
function New-Fixture {
    param(
        [string]$Out,
        [string]$Color,
        [int]$Width,
        [int]$Height,
        [int]$Fps,
        [double]$Seconds,
        [int]$ToneHz = 0
    )

    $box = [int]([math]::Round($Width / 8.0))
    if ($box -lt 32) { $box = 32 }
    $travel = $Width - $box - 24
    if ($travel -lt 8) { $travel = 8 }
    $fontSize = [int]([math]::Max(14, [math]::Round($Height / 16.0)))
    $counterY = [int]($Height - $fontSize - 16)

    # Braces on every variable: PowerShell reads "$fontSize:fontcolor" as a drive-qualified variable
    # name, which silently produced "fontsize=:fontcolor=white" and an unreadable ffmpeg error.
    $graph = "[1:v]format=rgba,colorchannelmixer=aa=0.92[box];" +
        "[0:v][box]overlay=x='mod(t*${travel},${travel})':y=24:shortest=1," +
        "drawtext=fontfile='${fontPath}':text='%{n}':x=12:y=${counterY}" +
        ":fontsize=${fontSize}:fontcolor=white:box=1:boxcolor=black@0.55:boxborderw=4[vout]"

    $args = @('-hide_banner', '-v', 'error', '-y',
        '-f', 'lavfi', '-i', "color=c=${Color}:s=${Width}x${Height}:r=${Fps}:d=${Seconds}",
        '-f', 'lavfi', '-i', "color=c=white:s=${box}x${box}:r=${Fps}:d=${Seconds}")

    if ($ToneHz -gt 0) {
        $args += @('-f', 'lavfi', '-i', "sine=frequency=${ToneHz}:sample_rate=48000:duration=${Seconds}")
    }

    $args += @('-filter_complex', $graph, '-map', '[vout]', '-c:v', 'libx264', '-preset', 'veryfast',
        '-crf', '18', '-pix_fmt', 'yuv420p')

    if ($ToneHz -gt 0) {
        $args += @('-map', '2:a', '-c:a', 'aac', '-b:a', '192k', '-ar', '48000', '-ac', '2', '-shortest')
    }
    else {
        $args += @('-an')
    }

    $args += @($Out)
    $r = Invoke-Tool 'ffmpeg' $args
    if ($r.ExitCode -ne 0) { throw ("ffmpeg could not create {0}: {1}" -f $Out, $r.StdOut) }
}

function Ensure-Media {
    $fresh = (Test-Path -LiteralPath $stampPath) -and -not $RegenerateMedia
    if ($fresh) {
        Log 'media   : reusing the generated fixtures'
        return
    }

    Log 'media   : generating fixtures with ffmpeg (marker + frame counter)'
    Get-ChildItem -LiteralPath $mediaDir -File | Remove-Item -Force

    New-Fixture -Out (Join-Path $mediaDir 'seqA_1280x720_red.mp4') -Color 'red' -Width 1280 -Height 720 -Fps 30 -Seconds 6 -ToneHz 440
    New-Fixture -Out (Join-Path $mediaDir 'seqB_854x480_blue.mp4') -Color 'blue' -Width 854 -Height 480 -Fps 30 -Seconds 6 -ToneHz 880
    New-Fixture -Out (Join-Path $mediaDir 'seqC_480x640_green.mp4') -Color 'green' -Width 480 -Height 640 -Fps 25 -Seconds 6
    New-Fixture -Out (Join-Path $mediaDir 'seqD_640x360_magenta.mp4') -Color 'magenta' -Width 640 -Height 360 -Fps 30 -Seconds 10 -ToneHz 2000

    foreach ($tone in @(@{ Hz = 1000; Name = 'tone1_1000hz.wav' }, @{ Hz = 1200; Name = 'tone2_1200hz.wav' })) {
        $r = Invoke-Tool 'ffmpeg' @('-hide_banner', '-v', 'error', '-y', '-f', 'lavfi',
            '-i', "sine=frequency=$($tone.Hz):sample_rate=48000:duration=4", '-ac', '2',
            (Join-Path $mediaDir $tone.Name))
        if ($r.ExitCode -ne 0) { throw ("ffmpeg could not create {0}: {1}" -f $tone.Name, $r.StdOut) }
    }

    Set-Content -LiteralPath $stampPath -Value ("fixtures generated " + (Get-Date).ToString('o')) -Encoding UTF8
}

Ensure-Media

# The marker must actually move: prove the fixture animates before relying on it for frame identity.
$m0 = Grab-Frame (Join-Path $mediaDir 'seqA_1280x720_red.mp4') 0.0 (Join-Path $frameDir 'fixture-A-0.000.png')
$m2 = Grab-Frame (Join-Path $mediaDir 'seqA_1280x720_red.mp4') 2.0 (Join-Path $frameDir 'fixture-A-2.000.png')
$fixtureMotion = Get-Psnr $m0 $m2
Add-Check -Id 'B00' -Description 'The fixture media animates (marker and frame counter change over time)' `
    -Expected 'PSNR between 0.0 s and 2.0 s below 35 dB' -Actual ("{0:0.0} dB" -f $fixtureMotion) `
    -Pass ($fixtureMotion -lt 35.0)

# ------------------------------------------------------------------ fixture project

$demo = Invoke-App @('--sequence-demo', $projectPath, '--media-dir', $mediaDir, '--report', (Join-Path $reportDir 'sequence-demo.json'))
if ($demo.ExitCode -ne 0) { throw ("--sequence-demo failed: " + $demo.StdOut) }

$infoRun = Invoke-App @('--sequence-info', $projectPath, '--report', (Join-Path $reportDir 'sequence-info.json'))
if ($infoRun.ExitCode -ne 0) { throw ("--sequence-info failed: " + $infoRun.StdOut) }
$info = Get-Content -LiteralPath (Join-Path $reportDir 'sequence-info.json') -Raw | ConvertFrom-Json

Add-Check -Id 'B01' -Description 'The fixture project evaluates to the planned timeline' `
    -Expected '300 frames, 10.000 s, 8 segments, 1 gap segment, no missing media' `
    -Actual ("frames={0} duration_us={1} segments={2} gaps={3} missing={4}" -f $info.total_frames, $info.duration_us, $info.segment_count, $info.gap_segments, @($info.missing_media).Count) `
    -Pass ($info.total_frames -eq 300 -and $info.duration_us -eq 10000000 -and $info.segment_count -eq 8 -and $info.gap_segments -eq 1 -and @($info.missing_media).Count -eq 0)

$frameSum = ($info.segments | Measure-Object -Property frames -Sum).Sum
Add-Check -Id 'B02' -Description 'Segment frame counts partition the sequence exactly' `
    -Expected 'sum of segment frames = 300' -Actual ("sum = {0}" -f $frameSum) -Pass ($frameSum -eq 300)

# ------------------------------------------------------------------ evaluator at boundaries

function Get-Eval([double]$Seconds) {
    $r = Invoke-App @('--sequence-eval', $projectPath, '--at', $Seconds.ToString('0.000000', $inv))
    if ($r.ExitCode -ne 0) { throw ("--sequence-eval failed at $Seconds s: " + $r.StdOut) }
    return ($r.StdOut | ConvertFrom-Json)
}

$e0 = Get-Eval 0.0
$e3999 = Get-Eval 3.999
$e4000 = Get-Eval 4.000
$e4999 = Get-Eval 4.999
$e5000 = Get-Eval 5.000
$e5999 = Get-Eval 5.999
$e6000 = Get-Eval 6.000
$e9999 = Get-Eval 9.999

$firstClips = ($e0.video | ForEach-Object { $_.clip }) -join ','
$at4 = ($e4000.video | ForEach-Object { $_.clip }) -join ','
$before5 = ($e4999.video | ForEach-Object { $_.clip }) -join ','
$at5 = ($e5000.video | ForEach-Object { $_.clip }) -join ','
$at6 = ($e6000.video | ForEach-Object { $_.clip }) -join ','
$lastClips = ($e9999.video | ForEach-Object { $_.clip }) -join ','

Add-Check -Id 'B03' -Description 'First frame belongs to the first clip' `
    -Expected 'c-a at frame 0' -Actual ("{0} at frame {1}" -f $firstClips, $e0.frame_index) `
    -Pass ($e0.frame_index -eq 0 -and $firstClips -eq 'c-a')
Add-Check -Id 'B04' -Description 'At 4.000 s the upper portrait clip survives the lower track ending' `
    -Expected 'c-c' -Actual $at4 -Pass ($at4 -eq 'c-c')
Add-Check -Id 'B05' -Description 'At 4.999 s the clip is still present, at 5.000 s the gap begins' `
    -Expected 'before=c-c; at 5.000 s no video; gap=True' `
    -Actual ("before={0}; at5='{1}'; gap5={2}" -f $before5, $at5, [string]$e5000.gap) `
    -Pass ($before5 -eq 'c-c' -and $at5 -eq '' -and [bool]$e5000.gap)
Add-Check -Id 'B06' -Description 'At 6.000 s the second clip starts' `
    -Expected 'c-b' -Actual $at6 -Pass ($at6 -eq 'c-b')
Add-Check -Id 'B07' -Description 'The last evaluated instant still belongs to the second clip' `
    -Expected 'c-b at frame 299' -Actual ("{0} at frame {1}" -f $lastClips, $e9999.frame_index) `
    -Pass ($lastClips -eq 'c-b' -and $e9999.frame_index -eq 299)

$allEvals = @($e0, $e3999, $e4000, $e4999, $e5000, $e5999, $e6000, $e9999)
$hiddenVideo = @($allEvals | Where-Object { $_.video | Where-Object { $_.clip -eq 'c-d' } }).Count
$hiddenAudio = @($allEvals | Where-Object { $_.audio | Where-Object { $_.clip -eq 'c-d' } }).Count
Add-Check -Id 'B08' -Description 'The hidden and muted track contributes neither video nor audio' `
    -Expected '0 compositions contain c-d, as picture or as sound' `
    -Actual ("{0} video hit(s), {1} audio hit(s)" -f $hiddenVideo, $hiddenAudio) `
    -Pass ($hiddenVideo -eq 0 -and $hiddenAudio -eq 0)

# ------------------------------------------------------------------ export

if (Test-Path $exportPath) { Remove-Item -Force $exportPath }

$exportLog = Join-Path $logDir "sequence-export-$stamp.ffmpeg.log"
$exportRun = Invoke-App @('--sequence-export', $projectPath, '--out', $exportPath,
    '--report', (Join-Path $reportDir 'sequence-export.json'), '--log', $exportLog)
$export = Get-Content -LiteralPath (Join-Path $reportDir 'sequence-export.json') -Raw | ConvertFrom-Json

Add-Check -Id 'B09' -Description 'The sequence exports successfully' `
    -Expected 'exit 0, success=true, validated=true' -Actual ("exit={0}; success={1}; validated={2}; error={3}" -f $exportRun.ExitCode, $export.success, $export.validated, $export.error) `
    -Pass ($exportRun.ExitCode -eq 0 -and $export.success -and $export.validated)

$probe = Get-ProbeJson $exportPath
$duration = [double]::Parse($probe.format.duration, $inv)
$videoStream = $probe.streams | Where-Object { $_.codec_type -eq 'video' } | Select-Object -First 1
$audioStream = $probe.streams | Where-Object { $_.codec_type -eq 'audio' } | Select-Object -First 1
$frames = Get-FrameCount $exportPath

Add-Check -Id 'B10' -Description 'Output duration matches the planned duration' `
    -Expected '10.000 s +/- 0.05 s' -Actual ("{0:0.000} s" -f $duration) -Pass ([math]::Abs($duration - 10.0) -le 0.05)
Add-Check -Id 'B11' -Description 'Output frame count is exact' `
    -Expected '300 frames' -Actual ("{0} frames" -f $frames) -Pass ($frames -eq 300)
Add-Check -Id 'B12' -Description 'Output resolution, video and audio codecs are as planned' `
    -Expected '1920x1080, h264, aac' -Actual ("{0}x{1}, {2}, {3}" -f $videoStream.width, $videoStream.height, $videoStream.codec_name, $audioStream.codec_name) `
    -Pass ($videoStream.width -eq 1920 -and $videoStream.height -eq 1080 -and $videoStream.codec_name -eq 'h264' -and $audioStream.codec_name -eq 'aac')

# ------------------------------------------------------------------ decoded frame content

$refA0 = Grab-Frame (Join-Path $mediaDir 'seqA_1280x720_red.mp4') 0.0 (Join-Path $frameDir 'ref-A-0.000.png')
$refA2 = Grab-Frame (Join-Path $mediaDir 'seqA_1280x720_red.mp4') 2.0 (Join-Path $frameDir 'ref-A-2.000.png')

$out0 = Grab-Frame $exportPath 0.0 (Join-Path $frameDir 'out-0.000.png')
$out99 = Grab-LastFrame $exportPath (Join-Path $frameDir 'out-last.png')

$psnrFirst = Get-Psnr $refA0 $out0
$psnrWrongFirst = Get-Psnr $refA2 $out0
Add-Check -Id 'B13' -Description 'First output frame is the source first frame, not a later one' `
    -Expected 'PSNR >= 32 dB against source 0.0 s, clearly lower against source 2.0 s' `
    -Actual ("{0:0.0} dB / {1:0.0} dB" -f $psnrFirst, $psnrWrongFirst) `
    -Pass ($psnrFirst -ge 32.0 -and ($psnrFirst - $psnrWrongFirst) -ge 10.0)

# The final output frame is clip B at its own 3.9667 s. Two comparisons: the right instant must match
# closely, and an instant a second earlier must not, so a "close enough" match cannot pass by accident.
$refBLast = Grab-Frame (Join-Path $mediaDir 'seqB_854x480_blue.mp4') 3.966 (Join-Path $frameDir 'ref-B-3.966.png')
$refBWrong = Grab-Frame (Join-Path $mediaDir 'seqB_854x480_blue.mp4') 2.966 (Join-Path $frameDir 'ref-B-2.966.png')
$psnrLast = Get-Psnr $refBLast $out99
$psnrLastWrong = Get-Psnr $refBWrong $out99
Add-Check -Id 'B14' -Description 'Last output frame is the last frame of the final clip' `
    -Expected 'PSNR >= 28 dB against clip B at 3.966 s, and >= 10 dB better than clip B at 2.966 s' `
    -Actual ("{0:0.0} dB / {1:0.0} dB" -f $psnrLast, $psnrLastWrong) `
    -Pass ($psnrLast -ge 28.0 -and ($psnrLast - $psnrLastWrong) -ge 10.0)

# Overlap at 3.0 s: portrait green clip on top of red. Centre green, edges red.
$overlap = Grab-Frame $exportPath 3.0 (Join-Path $frameDir 'out-3.000.png')
$centre = Sample-Pixel $overlap 960 540
$left = Sample-Pixel $overlap 60 540
$centreGreen = $centre.G -gt 70 -and $centre.G -gt ($centre.R + 25) -and $centre.G -gt ($centre.B + 25)
$leftRed = $left.R -gt 140 -and $left.R -gt ($left.G + 60) -and $left.R -gt ($left.B + 60)
Add-Check -Id 'B15' -Description 'The upper layer is composited over the lower layer, which shows through beside it' `
    -Expected 'centre green (G dominant), left edge red (R dominant)' `
    -Actual ("centre=({0},{1},{2}) left=({3},{4},{5})" -f $centre.R, $centre.G, $centre.B, $left.R, $left.G, $left.B) `
    -Pass ($centreGreen -and $leftRed)

# Letterbox at 4.2 s: only the portrait clip, black where nothing contributes.
$letterbox = Grab-Frame $exportPath 4.2 (Join-Path $frameDir 'out-4.200.png')
$lbCentre = Sample-Pixel $letterbox 960 540
$lbLeft = Sample-Pixel $letterbox 60 540
$lbGreen = $lbCentre.G -gt 70 -and $lbCentre.G -gt ($lbCentre.R + 25)
$lbBlack = ($lbLeft.R + $lbLeft.G + $lbLeft.B) -lt 90
Add-Check -Id 'B16' -Description 'A portrait clip is letterboxed and the uncovered area is black' `
    -Expected 'centre green, side pixels near black' `
    -Actual ("centre=({0},{1},{2}) side=({3},{4},{5})" -f $lbCentre.R, $lbCentre.G, $lbCentre.B, $lbLeft.R, $lbLeft.G, $lbLeft.B) `
    -Pass ($lbGreen -and $lbBlack)

# Hidden magenta track: sample a grid; no cell may be magenta.
$magentaCells = 0
foreach ($x in @(120, 480, 960, 1440, 1800)) {
    foreach ($y in @(120, 540, 960)) {
        $px = Sample-Pixel $overlap $x $y
        if ($px.R -gt 150 -and $px.B -gt 150 -and $px.G -lt 90) { $magentaCells++ }
    }
}
Add-Check -Id 'B17' -Description 'The hidden track contributes no pixels' `
    -Expected '0 magenta samples in a 15-point grid' -Actual ("{0} magenta sample(s)" -f $magentaCells) -Pass ($magentaCells -eq 0)

# Gap at 5.5 s: a black frame, measured in RGB.
$gapMean = Get-MeanRgb $exportPath 5.5
$gapIsBlack = ($gapMean.R -lt 10) -and ($gapMean.G -lt 10) -and ($gapMean.B -lt 10)
Add-Check -Id 'B18' -Description 'A timeline gap renders as a black frame' `
    -Expected 'mean RGB < 10 on every channel' `
    -Actual ("({0:0.0},{1:0.0},{2:0.0})" -f $gapMean.R, $gapMean.G, $gapMean.B) -Pass $gapIsBlack

# Cut at 4.0 s: the frame before shows the red layer beside the portrait clip, the frame after does not.
$beforeCut = Grab-Frame $exportPath 3.966 (Join-Path $frameDir 'out-3.966.png')
$afterCut = Grab-Frame $exportPath 4.033 (Join-Path $frameDir 'out-4.033.png')
$beforeEdge = Sample-Pixel $beforeCut 60 540
$afterEdge = Sample-Pixel $afterCut 60 540
$cutOk = ($beforeEdge.R -gt 140) -and (($afterEdge.R + $afterEdge.G + $afterEdge.B) -lt 90)
Add-Check -Id 'B19' -Description 'The cut at 4.000 s lands on the right frame' `
    -Expected 'frame before: red at the left edge; frame after: black there' `
    -Actual ("before=({0},{1},{2}) after=({3},{4},{5})" -f $beforeEdge.R, $beforeEdge.G, $beforeEdge.B, $afterEdge.R, $afterEdge.G, $afterEdge.B) `
    -Pass $cutOk

# Cut at 6.0 s: before is the portrait clip on black, after is the blue clip.
$after6 = Grab-Frame $exportPath 6.033 (Join-Path $frameDir 'out-6.033.png')
$after6px = Sample-Pixel $after6 960 540
$blueOk = $after6px.B -gt 140 -and $after6px.B -gt ($after6px.R + 60)
$before6Mean = Get-MeanRgb $exportPath 5.966
$blackBefore = ($before6Mean.R -lt 10) -and ($before6Mean.G -lt 10) -and ($before6Mean.B -lt 10)
Add-Check -Id 'B20' -Description 'The cut at 6.000 s changes from black to the second clip' `
    -Expected '5.966 s black; 6.033 s centre blue' `
    -Actual ("mean before=({0:0.0},{1:0.0},{2:0.0}); centre after=({3},{4},{5})" -f $before6Mean.R, $before6Mean.G, $before6Mean.B, $after6px.R, $after6px.G, $after6px.B) `
    -Pass ($blackBefore -and $blueOk)

# ------------------------------------------------------------------ audio

$level440 = Get-BandLevel $exportPath 0.4 0.4 440
$level880 = Get-BandLevel $exportPath 7.0 0.4 880
$level1000 = Get-BandLevel $exportPath 1.4 0.4 1000
$level1200 = Get-BandLevel $exportPath 6.4 0.4 1200

Add-Check -Id 'B21' -Description 'Each clip carries its own tone at the right place' `
    -Expected '440 Hz at 0.4 s, 880 Hz at 7.0 s (all > -45 dB)' `
    -Actual ("440={0:0.0} dB, 880={1:0.0} dB" -f $level440, $level880) `
    -Pass ($level440 -gt -45 -and $level880 -gt -45)
Add-Check -Id 'B22' -Description 'Standalone audio-track clips are aligned to the timeline' `
    -Expected '1000 Hz at 1.4 s and 1200 Hz at 6.4 s (all > -45 dB)' `
    -Actual ("1000={0:0.0} dB, 1200={1:0.0} dB" -f $level1000, $level1200) `
    -Pass ($level1000 -gt -45 -and $level1200 -gt -45)

# The muted track's 2 kHz tone. The band measurement is first proved capable: the same filter on the
# source clip must find the 2 kHz tone. Then the export must be far below it - the residual is AAC
# leakage into neighbouring bands, not the track.
$level2000Source = Get-BandLevel (Join-Path $mediaDir 'seqD_640x360_magenta.mp4') 1.0 0.4 2000
$level2000 = Get-BandLevel $exportPath 2.5 0.4 2000
$muteGap = if ($level2000Source -gt -90) { $level2000Source - $level2000 } else { 0 }
Add-Check -Id 'B23' -Description 'The muted track contributes no audio' `
    -Expected '2 kHz >= 25 dB below the same tone in the source clip, and below -45 dB' `
    -Actual ("source={0:0.0} dB, export={1:0.0} dB, separation={2:0.0} dB" -f $level2000Source, $level2000, $muteGap) `
    -Pass ($level2000Source -gt -45 -and $level2000 -lt -45 -and $muteGap -ge 25)

$levelGap = Get-BandLevel $exportPath 5.2 0.4 1000
Add-Check -Id 'B24' -Description 'A gap is silent' `
    -Expected '1000 Hz band below -60 dB inside 5.2-5.6 s' -Actual ("{0:0.0} dB" -f $levelGap) -Pass ($levelGap -lt -60)

# Mixing: at 2.5 s the clip's own 440 Hz and the audio track's 1000 Hz must both be present.
$mix440 = Get-BandLevel $exportPath 2.4 0.3 440
$mix1000 = Get-BandLevel $exportPath 2.4 0.3 1000
Add-Check -Id 'B25' -Description 'Two audible sources are mixed, not switched' `
    -Expected 'both 440 Hz and 1000 Hz above -45 dB at 2.4 s' `
    -Actual ("440={0:0.0} dB, 1000={1:0.0} dB" -f $mix440, $mix1000) `
    -Pass ($mix440 -gt -45 -and $mix1000 -gt -45)

# Synchronisation: the 1000 Hz tone starts at 1.000 s. Just before it, that band must be far below the
# level it reaches once the tone is playing.
$preTone = Get-BandLevel $exportPath 0.85 0.12 1000
$syncGap = $level1000 - $preTone
Add-Check -Id 'B26' -Description 'Audio starts where the timeline says it does' `
    -Expected '1000 Hz at least 20 dB lower before 1.000 s than after it' `
    -Actual ("before={0:0.0} dB, after={1:0.0} dB, separation={2:0.0} dB" -f $preTone, $level1000, $syncGap) `
    -Pass ($preTone -lt -40 -and $syncGap -ge 20)

# ------------------------------------------------------------------ seeking across boundaries

$seekFrames = @(3.966, 4.000, 5.966, 6.000)
$seekGood = $true
$seekDetail = @()
foreach ($t in $seekFrames) {
    $png = Join-Path $frameDir ("seek-{0:0.000}.png" -f $t)
    $r = Invoke-App @('--sequence-frame', $projectPath, '--at', $t.ToString('0.000000', $inv), '--out', $png,
        '--width', '480', '--height', '270')
    if ($r.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $png)) { $seekGood = $false; $seekDetail += "frame at $t failed" }
    else { $seekDetail += ("{0}=ok" -f $t) }
}
Add-Check -Id 'B27' -Description 'Seeking to a boundary with the export graph produces a frame' `
    -Expected 'all of 3.966, 4.000, 5.966, 6.000 s render' -Actual ($seekDetail -join ', ') -Pass $seekGood

# The single-frame render and the video must agree at the same instant (same graph, different encode).
$frameAt3 = Join-Path $frameDir 'seek-3.000.png'
$r = Invoke-App @('--sequence-frame', $projectPath, '--at', '3.000000', '--out', $frameAt3, '--width', '1920', '--height', '1080')
$psnrFrameVsVideo = if ($r.ExitCode -eq 0) { Get-Psnr $overlap $frameAt3 } else { -1 }
Add-Check -Id 'B28' -Description 'The single-frame render matches the exported video at the same instant' `
    -Expected 'PSNR >= 30 dB' -Actual ("{0:0.0} dB" -f $psnrFrameVsVideo) -Pass ($psnrFrameVsVideo -ge 30.0)

# ------------------------------------------------------------------ repetition and determinism

$exportPath2 = Join-Path $outDir 'sequence-b-export-2.mp4'
if (Test-Path $exportPath2) { Remove-Item -Force $exportPath2 }
$log2 = Join-Path $logDir "sequence-export-2-$stamp.ffmpeg.log"
$run2 = Invoke-App @('--sequence-export', $projectPath, '--out', $exportPath2, '--log', $log2,
    '--report', (Join-Path $reportDir 'sequence-export-2.json'))
$duration2 = if ($run2.ExitCode -eq 0) { Get-Duration $exportPath2 } else { -1 }
$frames2 = if ($run2.ExitCode -eq 0) { Get-FrameCount $exportPath2 } else { -1 }
Add-Check -Id 'B29' -Description 'A second export produces the same duration and frame count' `
    -Expected '10.000 s and 300 frames again' -Actual ("{0:0.000} s, {1} frames" -f $duration2, $frames2) `
    -Pass ([math]::Abs($duration2 - $duration) -le 0.001 -and $frames2 -eq $frames)

$out2At3 = Grab-Frame $exportPath2 3.0 (Join-Path $frameDir 'out2-3.000.png')
$psnrRepeat = Get-Psnr $overlap $out2At3
Add-Check -Id 'B30' -Description 'Repeated exports are visually identical' `
    -Expected 'PSNR >= 40 dB between the two renders at 3.0 s' -Actual ("{0:0.0} dB" -f $psnrRepeat) -Pass ($psnrRepeat -ge 40.0)

# The graph itself must be identical between runs, not merely equivalent: compare the logged command.
# The destination file name is allowed to differ between runs; everything before it is not.
function Get-LoggedCommand([string]$Path) {
    $line = (Get-Content -LiteralPath $Path | Where-Object { $_ -like '# command*' } | Select-Object -First 1)
    if (-not $line) { return '' }
    $command = ($line -replace '^#\s*command\s*:\s*', '').Trim()
    return ($command -replace '"[^"]*media\\out\\[^"]*"$', '"OUT"')
}
$cmd1 = Get-LoggedCommand $exportLog
$cmd2 = Get-LoggedCommand $log2
Add-Check -Id 'B31' -Description 'The render graph is generated deterministically' `
    -Expected 'both runs log an identical ffmpeg command line' `
    -Actual ("identical={0}; length={1}" -f ($cmd1 -eq $cmd2), $cmd1.Length) `
    -Pass ($cmd1.Length -gt 0 -and $cmd1 -eq $cmd2 -and $cmd1 -like '*-filter_complex*')

# ------------------------------------------------------------------ preview / export consistency

if (Test-Path $proxyPath) { Remove-Item -Force $proxyPath }
$proxyRun = Invoke-App @('--sequence-proxy', $projectPath, '--out', $proxyPath, '--width', '640', '--report', (Join-Path $reportDir 'sequence-proxy.json'))
$proxyDuration = if ($proxyRun.ExitCode -eq 0) { Get-Duration $proxyPath } else { -1 }
Add-Check -Id 'B32' -Description 'The preview proxy renders at reduced size with the same duration' `
    -Expected 'exit 0, ~10.000 s' -Actual ("exit={0}; {1:0.000} s" -f $proxyRun.ExitCode, $proxyDuration) `
    -Pass ($proxyRun.ExitCode -eq 0 -and [math]::Abs($proxyDuration - 10.0) -le 0.05)

$proxyFrame = Grab-Frame $proxyPath 3.0 (Join-Path $frameDir 'proxy-3.000.png')
$psnrProxy = Get-Psnr $overlap $proxyFrame
Add-Check -Id 'B33' -Description 'The preview shows the same composition as the export' `
    -Expected 'PSNR >= 26 dB (different resolution and encoder settings)' -Actual ("{0:0.0} dB" -f $psnrProxy) `
    -Pass ($psnrProxy -ge 26.0)

# ------------------------------------------------------------------ failure paths

# Missing media: point one asset at a file that does not exist, using the name inside the JSON.
$missingPath = Join-Path $root 'samples\milestone-B-missing.reatl'
$raw = Get-Content -LiteralPath $projectPath -Raw
$raw = $raw.Replace('seqA_1280x720_red.mp4', 'does-not-exist.mp4')
Set-Content -LiteralPath $missingPath -Value $raw -Encoding UTF8

# Positive control: the project must now report exactly one missing asset.
$missingInfoRun = Invoke-App @('--sequence-info', $missingPath, '--report', (Join-Path $reportDir 'sequence-missing-info.json'))
$missingInfo = Get-Content -LiteralPath (Join-Path $reportDir 'sequence-missing-info.json') -Raw | ConvertFrom-Json
Add-Check -Id 'B34' -Description 'A missing asset is detected before rendering' `
    -Expected 'one media_missing entry naming does-not-exist.mp4' `
    -Actual ("count={0}; {1}" -f @($missingInfo.missing_media).Count, (@($missingInfo.missing_media) | ForEach-Object { $_.message }) -join ' ') `
    -Pass (@($missingInfo.missing_media).Count -eq 1 -and ("{0}" -f $missingInfo.missing_media[0].message) -like '*does-not-exist*')

$missingOut = Join-Path $outDir 'sequence-missing.mp4'
if (Test-Path $missingOut) { Remove-Item -Force $missingOut }
$missingRun = Invoke-App @('--sequence-export', $missingPath, '--out', $missingOut, '--report', (Join-Path $reportDir 'sequence-missing.json'))
$missingJson = Get-Content -LiteralPath (Join-Path $reportDir 'sequence-missing.json') -Raw | ConvertFrom-Json
Add-Check -Id 'B35' -Description 'An export with missing media is refused with an actionable error and no output' `
    -Expected 'exit 3, no file, error code media_missing' `
    -Actual ("exit={0}; exists={1}; error={2}" -f $missingRun.ExitCode, (Test-Path $missingOut), $missingJson.error) `
    -Pass ($missingRun.ExitCode -eq 3 -and -not (Test-Path $missingOut) -and ("$($missingJson.error)" -like '*media_missing*'))

# Invalid project: negative source in.
$invalidPath = Join-Path $root 'samples\milestone-B-invalid.reatl'
$invalid = (Get-Content -LiteralPath $projectPath -Raw) -replace '"source_in_us": 0', '"source_in_us": -5'
Set-Content -LiteralPath $invalidPath -Value $invalid -Encoding UTF8
$invalidRun = Invoke-App @('--sequence-export', $invalidPath, '--out', (Join-Path $outDir 'sequence-invalid.mp4'), '--report', (Join-Path $reportDir 'sequence-invalid.json'))
Add-Check -Id 'B36' -Description 'An invalid project is refused before rendering' `
    -Expected 'exit 3, no output file' -Actual ("exit={0}; exists={1}" -f $invalidRun.ExitCode, (Test-Path (Join-Path $outDir 'sequence-invalid.mp4'))) `
    -Pass ($invalidRun.ExitCode -eq 3 -and -not (Test-Path (Join-Path $outDir 'sequence-invalid.mp4')))

# Cancellation: cancel shortly after starting, then require no output and no partial file.
$cancelOut = Join-Path $outDir 'sequence-cancelled.mp4'
if (Test-Path $cancelOut) { Remove-Item -Force $cancelOut }
$cancelRun = Invoke-App @('--sequence-export', $projectPath, '--out', $cancelOut, '--cancel-after-ms', '400',
    '--report', (Join-Path $reportDir 'sequence-cancelled.json'), '--preset', 'slow')
$partials = @(Get-ChildItem -LiteralPath $outDir -Filter '.sequence-cancelled.partial-*' -ErrorAction SilentlyContinue)
$cancelJson = Get-Content -LiteralPath (Join-Path $reportDir 'sequence-cancelled.json') -Raw | ConvertFrom-Json
Add-Check -Id 'B37' -Description 'Cancelling an export leaves no output and no partial file' `
    -Expected 'exit 3, "cancelled", destination absent, 0 partial files' `
    -Actual ("exit={0}; error={1}; dest={2}; partials={3}" -f $cancelRun.ExitCode, $cancelJson.error, (Test-Path $cancelOut), $partials.Count) `
    -Pass ($cancelRun.ExitCode -eq 3 -and "$($cancelJson.error)" -like '*cancel*' -and -not (Test-Path $cancelOut) -and $partials.Count -eq 0)

# Atomic destination: an existing file must survive a failed render untouched.
$protected = Join-Path $outDir 'sequence-protected.mp4'
Copy-Item -LiteralPath $exportPath -Destination $protected -Force
$protectedHash = (Get-FileHash -LiteralPath $protected -Algorithm SHA256).Hash
$failRun = Invoke-App @('--sequence-export', $missingPath, '--out', $protected)
$afterHash = (Get-FileHash -LiteralPath $protected -Algorithm SHA256).Hash
Add-Check -Id 'B38' -Description 'A failed render cannot damage an existing destination' `
    -Expected 'the render fails and the destination hash is unchanged' `
    -Actual ("exit={0}; unchanged={1}" -f $failRun.ExitCode, ($protectedHash -eq $afterHash)) `
    -Pass ($failRun.ExitCode -ne 0 -and $protectedHash -eq $afterHash)

# ------------------------------------------------------------------ summary

$passed = @($script:checks | Where-Object { $_.Pass }).Count
$failed = @($script:checks | Where-Object { -not $_.Pass }).Count
$result = if ($failed -eq 0) { 'PASS' } else { 'FAIL' }

Log ''
Log '=================================================================='
Log ("checks passed : {0}" -f $passed)
Log ("checks failed : {0}" -f $failed)
Log ("result        : {0}" -f $result)
Log '=================================================================='

$report = [pscustomobject]@{
    mission = 'mission002-milestoneB'
    generated = (Get-Date).ToString('o')
    result = $result
    passed = $passed
    failed = $failed
    app = $exe
    project = $projectPath
    export = $exportPath
    proxy = $proxyPath
    duration_s = $duration
    frames = $frames
    checks = $script:checks
}
$reportPath = Join-Path $reportDir 'sequence.json'
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $reportPath -Encoding UTF8
Log ("report : {0}" -f $reportPath)
Log ("log    : {0}" -f $logPath)

if (-not $KeepMedia) {
    Remove-Item -LiteralPath $missingPath, $invalidPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $exportPath2, $protected -Force -ErrorAction SilentlyContinue
}

exit $(if ($failed -eq 0) { 0 } else { 1 })
