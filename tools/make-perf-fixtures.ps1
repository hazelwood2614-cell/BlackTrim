# make-perf-fixtures.ps1 - build the 1080p performance fixtures for Mission 004A.
#
# The parity fixtures in samples/milestone3 are flat-colour clips: they prove composition but they are
# almost free to decode, so timing them understates a real 1080p frame. These fixtures use detailed,
# moving test patterns at 1920x1080 so the decode, scaling and compositing work is representative, and
# they come in the four shapes the acceptance matrix asks for:
#
#   perf-single-1080p    one 1080p layer
#   perf-two-layer-1080p two 1080p layers, second on V2 from 2 s (the overlap is what costs double)
#   perf-mixed           a 1080p layer under a 720x1280 portrait (different size and aspect)
#   perf-seek            one 1080p layer, used for rapid-seek measurements
#
# Media is generated, never committed (media/ is ignored); the .reatl projects are committed because
# they only describe a timeline. Re-running is safe: existing media is reused unless -Force is given.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\make-perf-fixtures.ps1 [-Force]

param(
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$mediaDir = Join-Path $root 'media\perf'
$sampleDir = Join-Path $root 'samples\mission4'

$ffmpeg = $env:REA_FFMPEG_PATH
if (-not $ffmpeg) { $ffmpeg = 'ffmpeg' }
$ffprobe = $env:REA_FFPROBE_PATH
if (-not $ffprobe) { $ffprobe = 'ffprobe' }

New-Item -ItemType Directory -Force -Path $mediaDir, $sampleDir | Out-Null

function Say([string]$text) { Write-Host $text }

function Make-Clip([string]$name, [string]$source, [int]$seconds = 6) {
    $path = Join-Path $mediaDir $name
    if ((Test-Path $path) -and -not $Force) {
        Say ("reusing  " + $name)
        return $path
    }

    Say ("encoding " + $name)
    # CRF 20 keeps the detail that makes a decode cost real without making the files large; the
    # pattern is animated so consecutive frames are genuinely different pictures.
    # Every input goes before the output options: ffmpeg reads a codec flag that follows an -i as an
    # option for that input and refuses it ("option b:a cannot be applied to input url sine=...").
    $arguments = @(
        '-hide_banner', '-nostdin', '-loglevel', 'error', '-y',
        '-f', 'lavfi', '-i', $source,
        '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000',
        '-t', "$seconds",
        '-c:v', 'libx264', '-preset', 'veryfast', '-crf', '20', '-pix_fmt', 'yuv420p', '-r', '30',
        '-c:a', 'aac', '-b:a', '128k', '-ac', '2', '-ar', '48000',
        '-shortest',
        $path
    )
    & $ffmpeg @arguments
    if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed for $name (exit $LASTEXITCODE)" }
    return $path
}

function Probe([string]$path) {
    $json = & $ffprobe -v error -show_entries 'stream=codec_type,width,height,r_frame_rate,nb_frames,duration,sample_rate,channels' -of json $path
    return ($json | Out-String | ConvertFrom-Json)
}

function Asset([string]$id, [string]$path, $probe) {
    $video = $probe.streams | Where-Object { $_.codec_type -eq 'video' } | Select-Object -First 1
    $audio = $probe.streams | Where-Object { $_.codec_type -eq 'audio' } | Select-Object -First 1
    $file = Get-Item -LiteralPath $path
    $durationUs = [long]([double]$video.duration * 1000000)
    $fpsParts = $video.r_frame_rate -split '/'
    return [ordered]@{
        id                 = $id
        path               = $file.FullName
        size_bytes         = $file.Length
        mtime_ticks        = $file.LastWriteTimeUtc.Ticks
        duration_us        = $durationUs
        width              = [int]$video.width
        height             = [int]$video.height
        fps_num            = [int]$fpsParts[0]
        fps_den            = [int]$fpsParts[1]
        has_audio          = [bool]$audio
        audio_sample_rate  = if ($audio) { [int]$audio.sample_rate } else { 48000 }
        audio_channels     = if ($audio) { [int]$audio.channels } else { 2 }
    }
}

function ClipSpec([string]$id, [string]$trackId, $asset, [long]$startUs, [long]$sourceInUs, [long]$durationUs, [string]$name) {
    return [ordered]@{
        id                  = $id
        track_id            = $trackId
        asset_id            = $asset.id
        name                = $name
        enabled             = $true
        timeline_start_us   = $startUs
        source_in_us        = $sourceInUs
        source_duration_us  = $durationUs
    }
}

function Track([string]$id, [string]$name, [int]$index, $clips) {
    $end = 0
    foreach ($c in $clips) { $end = [Math]::Max($end, [long]$c.timeline_start_us + [long]$c.source_duration_us) }
    return [ordered]@{
        id     = $id
        name   = $name
        kind   = 'video'
        index  = $index
        muted  = $false
        hidden = $false
        locked = $false
        clips  = @($clips)
        EndUs  = $end
    }
}

function Write-Project([string]$file, [string]$title, $assets, $tracks) {
    # [datetime]::UnixEpoch is .NET Core only; in Windows PowerShell it evaluates to $null and the
    # subtraction silently yields ticks-since-year-1. The epoch is spelled out instead.
    $epochTicks = (Get-Date '1970-01-01T00:00:00Z').Ticks
    $nowUs = [long]((([datetime]::UtcNow.Ticks - $epochTicks) / 10))
    $project = [ordered]@{
        schema_version    = 1
        id                = ([guid]::NewGuid().ToString('N'))
        name              = $title
        created_utc_us    = $nowUs
        modified_utc_us   = $nowUs
        canvas            = [ordered]@{ width = 1920; height = 1080; fps_num = 30; fps_den = 1 }
        assets            = @($assets)
        tracks            = @($tracks)
    }

    $path = Join-Path $sampleDir $file
    $json = $project | ConvertTo-Json -Depth 8
    # The application reads UTF-8 without a BOM; ConvertTo-Json keeps the path separators escaped.
    [System.IO.File]::WriteAllText($path, $json + "`n", (New-Object System.Text.UTF8Encoding($false)))
    Say ("wrote " + $file)
}

# ------------------------------------------------------------------ media

$full = Make-Clip 'perf_1920x1080_testsrc2.mp4' 'testsrc2=s=1920x1080:r=30,format=yuv420p'
$mandel = Make-Clip 'perf_1920x1080_mandelbrot.mp4' 'mandelbrot=s=1920x1080:r=30,format=yuv420p'
$portrait = Make-Clip 'perf_720x1280_testsrc2.mp4' 'testsrc2=s=720x1280:r=30,format=yuv420p'

$a = Asset 'perfA' $full (Probe $full)
$b = Asset 'perfB' $mandel (Probe $mandel)
$c = Asset 'perfC' $portrait (Probe $portrait)

$sixSeconds = 6000000

# ------------------------------------------------------------------ projects

Write-Project 'perf-single-1080p.reatl' 'perf-single-1080p' @($a) @(
    (Track 't1' 'V1' 0 @((ClipSpec 'p1c1' 't1' $a 0 0 $sixSeconds 'perf_1920x1080_testsrc2')))
)

$overlapStart = 2000000
Write-Project 'perf-two-layer-1080p.reatl' 'perf-two-layer-1080p' @($a, $b) @(
    (Track 't1' 'V1' 0 @((ClipSpec 'p2c1' 't1' $a 0 0 $sixSeconds 'perf_1920x1080_testsrc2'))),
    (Track 't2' 'V2' 1 @((ClipSpec 'p2c2' 't2' $b $overlapStart 0 ($sixSeconds - $overlapStart) 'perf_1920x1080_mandelbrot')))
)

Write-Project 'perf-mixed.reatl' 'perf-mixed' @($a, $c) @(
    (Track 't1' 'V1' 0 @((ClipSpec 'p3c1' 't1' $a 0 0 $sixSeconds 'perf_1920x1080_testsrc2'))),
    (Track 't2' 'V2' 1 @((ClipSpec 'p3c2' 't2' $c $overlapStart 0 ($sixSeconds - $overlapStart) 'perf_720x1280_testsrc2')))
)

Write-Project 'perf-seek.reatl' 'perf-seek' @($a, $b) @(
    (Track 't1' 'V1' 0 @(
        (ClipSpec 'p4c1' 't1' $a 0 0 3000000 'perf_1920x1080_testsrc2'),
        (ClipSpec 'p4c2' 't1' $b 3000000 0 3000000 'perf_1920x1080_mandelbrot')
    ))
)

Say ''
Say 'fixtures ready:'
foreach ($p in @('perf-single-1080p', 'perf-two-layer-1080p', 'perf-mixed', 'perf-seek')) {
    Say ('  samples\mission4\' + $p + '.reatl')
}
