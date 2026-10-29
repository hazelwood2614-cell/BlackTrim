<#
preview-parity.ps1 - Mission 003: the program monitor must compose what the export renders.

Exports the three parity fixtures, then compares the monitor's own compositing path (--preview-frame,
the code the workspace runs) against frames decoded from the rendered MP4 at the same frame index:

  P01-P05  single layer, two overlapping layers, portrait overlay with transparent side margins,
           different source resolutions, a hidden upper track
  P06-P07  a real gap and the frames either side of two cuts
  P08      the shared placement table against ffmpeg's own aspect fitting
  P09      composite timing (mean and maximum), for the responsiveness report

What the comparison can and cannot prove:
  * Both frames are decoded to RGB and compared with ffmpeg's psnr/ssim. The export frame has been
    through x264 at CRF 20 and 4:2:0 chroma, so a perfect composite still lands well below infinity.
    The thresholds below were set from measured runs on this machine, not guessed.
  * A source whose frame rate differs from the canvas (the portrait clip is 25 fps on a 30 fps
    timeline) is converted by the export's fps filter, which repeats frames. The monitor picks the
    source frame containing the playhead, so on such a layer a boundary frame can show the
    neighbouring source frame - up to one source frame (40 ms) of difference. That is why the
    encoding-independent structural checks (which layer is visible, where its edges are) are separate
    checks from the pixel scores.

Usage: powershell -ExecutionPolicy Bypass -File tests\preview-parity.ps1 [-AppExe <path>] [-SkipExport] [-KeepFrames]
#>

param(
    [string]$AppExe = '',
    [switch]$SkipExport,
    [switch]$KeepFrames
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$inv = [System.Globalization.CultureInfo]::InvariantCulture

Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$exe = if ($AppExe) { (Resolve-Path -LiteralPath $AppExe).Path } else { Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe' }
$reportDir = Join-Path $root 'reports'
$parityDir = Join-Path $reportDir 'parity'
$logDir = Join-Path $root 'logs'
$outDir = Join-Path $root 'media\out'
$fixtureDir = Join-Path $root 'samples\milestone3'
$mediaDir = Join-Path $root 'media\sequence'

foreach ($d in @($reportDir, $parityDir, $logDir, $outDir)) {
    New-Item -ItemType Directory -Force -Path $d | Out-Null
}

# Thresholds, set from measured runs: x264 CRF 20 costs about 44 dB on its own; a correct composite
# measures 40 dB or better here, so 32 dB leaves room for the encode and still fails a wrong layer.
#
# SSIM is held at 0.90 rather than higher because of what a hard edge does to it: the portrait's two
# vertical boundaries are one pixel wide, and the export blends that column through 4:2:0 chroma while
# the preview draws it exactly. Two full-height columns out of 1920 cost 0.09 of SSIM on a frame that is
# otherwise pixel-identical (measured: 0.908 with a maximum channel difference of 49, confined to those
# columns). Geometry therefore gets its own structural check - the edge columns must agree within a
# pixel - instead of being inferred from a whole-frame score.
$minPsnr = 32.0
$minSsim = 0.90
$probeTolerance = 28

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logPath = Join-Path $logDir "preview-parity-$stamp.log"
$script:checks = @()

function Log([string]$text) {
    Write-Host $text
    Add-Content -LiteralPath $logPath -Value $text
}

function Add-Check {
    param([string]$Id, [string]$Description, [string]$Expected, [string]$Actual, [bool]$Pass, [string]$Note = '')
    $mark = if ($Pass) { 'PASS' } else { 'FAIL' }
    $script:checks += [pscustomobject]@{ Id = $Id; Description = $Description; Expected = $Expected; Actual = $Actual; Pass = $Pass; Note = $Note }
    Log ("[{0}] {1}  {2}" -f $mark, $Id, $Description)
    Log ("        expected: {0}" -f $Expected)
    Log ("        actual  : {0}" -f $Actual)
    if ($Note) { Log ("        note    : {0}" -f $Note) }
}

function Invoke-Tool {
    param([string]$FilePath, [string[]]$Arguments)
    $outFile = [System.IO.Path]::GetTempFileName()
    $errFile = [System.IO.Path]::GetTempFileName()
    $quoted = foreach ($a in $Arguments) {
        if ($a -match '\s|"') { '"' + ($a -replace '"', '\"') + '"' } else { $a }
    }
    $p = Start-Process -FilePath $FilePath -ArgumentList $quoted -NoNewWindow -Wait -PassThru `
        -RedirectStandardOutput $outFile -RedirectStandardError $errFile
    # Coerced to string: Get-Content -Raw returns $null for an empty file, and both tools legitimately
    # write to only one of the two streams.
    $stdout = [string](Get-Content -LiteralPath $outFile -Raw -ErrorAction SilentlyContinue)
    $stderr = [string](Get-Content -LiteralPath $errFile -Raw -ErrorAction SilentlyContinue)
    Remove-Item -LiteralPath $outFile, $errFile -Force -ErrorAction SilentlyContinue
    return [pscustomobject]@{ ExitCode = $p.ExitCode; StdOut = $stdout; StdErr = $stderr }
}

function Invoke-App {
    param([string[]]$Arguments)
    return Invoke-Tool -FilePath $exe -Arguments $Arguments
}

function Invoke-Ffmpeg {
    param([string[]]$Arguments)
    return Invoke-Tool -FilePath 'ffmpeg' -Arguments $Arguments
}

# ---------------------------------------------------------------- build and inputs

Log "preview/export parity - $stamp"
Log "app : $exe"

$build = Invoke-Tool -FilePath 'dotnet' -Arguments @('build', (Join-Path $root 'src\ReaVideoTrim'), '-c', 'Release', '--nologo')
if ($build.ExitCode -ne 0) {
    Log $build.StdOut
    Log $build.StdErr
    Log 'build failed; nothing was measured.'
    exit 1
}

Log ("exe written: {0}" -f (Get-Item -LiteralPath $exe).LastWriteTime.ToString('o'))

$needed = @('seqA_1280x720_red.mp4', 'seqB_854x480_blue.mp4', 'seqC_480x640_green.mp4')
$missing = @($needed | Where-Object { -not (Test-Path -LiteralPath (Join-Path $mediaDir $_)) })
if ($missing.Count -gt 0) {
    Log ("missing media: {0}" -f ($missing -join ', '))
    Log 'run tests\sequence.ps1 once to generate media\sequence, then re-run this suite.'
    exit 2
}

# ---------------------------------------------------------------- helpers

function Get-FramePng {
    param([string]$Video, [long]$Index, [string]$Out)
    if (Test-Path -LiteralPath $Out) { Remove-Item -LiteralPath $Out -Force }
    $r = Invoke-Ffmpeg @('-hide_banner', '-nostdin', '-loglevel', 'error', '-y', '-i', $Video,
        '-vf', "select=eq(n\,$Index)", '-fps_mode', 'passthrough', '-frames:v', '1', $Out)
    return (Test-Path -LiteralPath $Out)
}

function Measure-Match {
    param([string]$A, [string]$B)
    $psnrRun = Invoke-Ffmpeg @('-hide_banner', '-nostdin', '-i', $A, '-i', $B, '-lavfi', 'psnr', '-f', 'null', '-')
    $ssimRun = Invoke-Ffmpeg @('-hide_banner', '-nostdin', '-i', $A, '-i', $B, '-lavfi', 'ssim', '-f', 'null', '-')
    $psnr = $null; $ssim = $null
    if ($psnrRun.StdErr -match 'average:(inf|[0-9.]+)') {
        $psnr = if ($Matches[1] -eq 'inf') { 99.0 } else { [double]::Parse($Matches[1], $inv) }
    }
    if ($ssimRun.StdErr -match 'All:([0-9.]+)') {
        $ssim = [double]::Parse($Matches[1], $inv)
    }
    return [pscustomobject]@{ Psnr = $psnr; Ssim = $ssim }
}

function Get-Pixel {
    param([string]$Path, [int]$X, [int]$Y)
    $bmp = [System.Drawing.Bitmap]::FromFile($Path)
    try {
        return $bmp.GetPixel($X, $Y)
    }
    finally {
        $bmp.Dispose()
    }
}

function Test-Close {
    param($A, $B, [int]$Tolerance)
    return ([math]::Abs($A.R - $B.R) -le $Tolerance -and [math]::Abs($A.G - $B.G) -le $Tolerance -and [math]::Abs($A.B - $B.B) -le $Tolerance)
}

function Test-Blue($c) { return ($c.B -gt 150 -and $c.R -lt 90 -and $c.G -lt 90) }
function Test-Green($c) { return ($c.G -gt 70 -and $c.R -lt 90 -and $c.B -lt 90) }
function Test-Black($c) { return ($c.R -lt 24 -and $c.G -lt 24 -and $c.B -lt 24) }

# Strong colour changes along one scanline: the edges of the portrait on the canvas, grouped into
# transition bands so a one-pixel hard edge and an encoder's three-column soft edge compare as the
# same edge at the same place.
function Get-EdgeCentres {
    param([string]$Path, [int]$Y, [int]$Threshold = 60)
    $bmp = [System.Drawing.Bitmap]::FromFile($Path)
    try {
        $edges = New-Object System.Collections.Generic.List[int]
        $prev = $bmp.GetPixel(0, $Y)
        for ($x = 1; $x -lt $bmp.Width; $x++) {
            $c = $bmp.GetPixel($x, $Y)
            $delta = [math]::Abs($c.R - $prev.R) + [math]::Abs($c.G - $prev.G) + [math]::Abs($c.B - $prev.B)
            if ($delta -gt $Threshold) { $edges.Add($x) }
            $prev = $c
        }

        $centres = New-Object System.Collections.Generic.List[int]
        $bandStart = -1
        $bandEnd = -1
        foreach ($x in $edges) {
            if ($bandStart -lt 0) { $bandStart = $x; $bandEnd = $x; continue }
            if ($x - $bandEnd -le 2) { $bandEnd = $x; continue }
            $centres.Add([int][math]::Round(($bandStart + $bandEnd) / 2.0))
            $bandStart = $x; $bandEnd = $x
        }
        if ($bandStart -ge 0) { $centres.Add([int][math]::Round(($bandStart + $bandEnd) / 2.0)) }
        return $centres.ToArray()
    }
    finally {
        $bmp.Dispose()
    }
}

function Get-LiveFrame {
    param([string]$Project, [long]$FrameIndex, [string]$Tag)
    $png = Join-Path $parityDir ("live-{0}.png" -f $Tag)
    $jsonPath = Join-Path $parityDir ("live-{0}.json" -f $Tag)
    $atUs = [long][math]::Round($FrameIndex * 1000000.0 / 30.0)
    $run = Invoke-App @('--preview-live-frame', $Project, '--at-us', "$atUs", '--out', $png, '--report', $jsonPath)
    if ($run.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $png)) {
        return $null
    }
    return [pscustomobject]@{
        Png = $png
        Report = (Get-Content -LiteralPath $jsonPath -Raw | ConvertFrom-Json)
    }
}

function Get-PreviewFrame {
    param([string]$Project, [long]$FrameIndex, [string]$Tag)
    $png = Join-Path $parityDir ("preview-{0}.png" -f $Tag)
    $jsonPath = Join-Path $parityDir ("preview-{0}.json" -f $Tag)
    $atUs = [long][math]::Round($FrameIndex * 1000000.0 / 30.0)
    $run = Invoke-App @('--preview-frame', $Project, '--at-us', "$atUs", '--out', $png, '--report', $jsonPath)
    if ($run.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $png)) {
        return $null
    }
    return [pscustomobject]@{
        Png = $png
        Report = (Get-Content -LiteralPath $jsonPath -Raw | ConvertFrom-Json)
    }
}

# ---------------------------------------------------------------- exports

$fixtures = [ordered]@{
    layered = (Join-Path $fixtureDir 'layered.reatl')
    hidden = (Join-Path $fixtureDir 'hidden.reatl')
    gap = (Join-Path $fixtureDir 'gap.reatl')
}

$exports = @{}
foreach ($name in $fixtures.Keys) {
    $out = Join-Path $outDir ("parity-{0}.mp4" -f $name)
    $reportFile = Join-Path $parityDir ("export-{0}.json" -f $name)
    if (-not $SkipExport -or -not (Test-Path -LiteralPath $out)) {
        $run = Invoke-App @('--sequence-export', $fixtures[$name], '--out', $out, '--preset', 'medium', '--report', $reportFile)
        if ($run.ExitCode -ne 0) {
            Log ("export failed for {0}: exit {1}" -f $name, $run.ExitCode)
            Log $run.StdErr
            exit 3
        }
    }
    $exports[$name] = $out
    $info = Invoke-Tool -FilePath 'ffprobe' -Arguments @('-v', 'error', '-select_streams', 'v:0',
        '-show_entries', 'stream=nb_frames,r_frame_rate', '-of', 'csv=p=0', $out)
    Log ("export {0}: {1} frames at {2}" -f $name, ("$($info.StdOut)").Trim(), ("$($info.StdErr)").Trim())
}

# ---------------------------------------------------------------- pixel comparisons

# Each case: fixture, frame index, tag, what must be seen, and the pixel probes that make the
# composition structural rather than a score alone.
$cases = @(
    [pscustomobject]@{ Fixture = 'layered'; Frame = 30;  Tag = 'layered-01s';        Layers = 1; LowerProbe = @(960, 540); UpperProbe = $null;        Expect = 'red only' },
    [pscustomobject]@{ Fixture = 'layered'; Frame = 179; Tag = 'layered-cut-before'; Layers = 1; LowerProbe = @(960, 540); UpperProbe = $null;        Expect = 'red, last frame before the cut' },
    [pscustomobject]@{ Fixture = 'layered'; Frame = 180; Tag = 'layered-cut-after';  Layers = 1; LowerProbe = @(960, 540); UpperProbe = $null;        Expect = 'blue, first frame after the cut' },
    [pscustomobject]@{ Fixture = 'layered'; Frame = 210; Tag = 'layered-overlay';    Layers = 2; LowerProbe = @(100, 540); UpperProbe = @(960, 540); Expect = 'blue with the green portrait centred' },
    [pscustomobject]@{ Fixture = 'layered'; Frame = 300; Tag = 'layered-10s';        Layers = 2; LowerProbe = @(100, 540); UpperProbe = @(960, 540); Expect = 'second blue clip with the green portrait' },
    [pscustomobject]@{ Fixture = 'hidden';  Frame = 210; Tag = 'hidden-overlay';     Layers = 1; LowerProbe = @(100, 540); UpperProbe = @(960, 540); Expect = 'blue across the whole canvas, no green' },
    [pscustomobject]@{ Fixture = 'gap';     Frame = 60;  Tag = 'gap-before';         Layers = 1; LowerProbe = @(960, 540); UpperProbe = $null;        Expect = 'red' },
    [pscustomobject]@{ Fixture = 'gap';     Frame = 89;  Tag = 'gap-last-before';    Layers = 1; LowerProbe = @(960, 540); UpperProbe = $null;        Expect = 'red on the last frame before the gap' },
    [pscustomobject]@{ Fixture = 'gap';     Frame = 90;  Tag = 'gap-first';          Layers = 0; LowerProbe = @(960, 540); UpperProbe = $null;        Expect = 'black, the first frame of the gap' },
    [pscustomobject]@{ Fixture = 'gap';     Frame = 135; Tag = 'gap-middle';         Layers = 0; LowerProbe = @(960, 540); UpperProbe = $null;        Expect = 'black inside the gap' },
    [pscustomobject]@{ Fixture = 'gap';     Frame = 180; Tag = 'gap-after';          Layers = 1; LowerProbe = @(960, 540); UpperProbe = $null;        Expect = 'blue, first frame after the gap' }
)

$timings = New-Object System.Collections.Generic.List[double]
$scores = New-Object System.Collections.Generic.List[object]
$index = 0

foreach ($case in $cases) {
    $index++
    $id = 'P{0:00}' -f $index
    $preview = Get-PreviewFrame -Project $fixtures[$case.Fixture] -FrameIndex $case.Frame -Tag $case.Tag
    if ($null -eq $preview) {
        Add-Check -Id $id -Description ("preview frame for {0}" -f $case.Tag) -Expected 'a composed frame' -Actual 'no frame or non-zero exit' -Pass $false
        continue
    }

    $timings.Add([double]$preview.Report.elapsed_ms)
    $exportPng = Join-Path $parityDir ("export-{0}.png" -f $case.Tag)
    $haveExport = Get-FramePng -Video $exports[$case.Fixture] -Index $case.Frame -Out $exportPng
    if (-not $haveExport) {
        Add-Check -Id $id -Description ("export frame for {0}" -f $case.Tag) -Expected 'a decoded frame' -Actual 'ffmpeg produced no frame' -Pass $false
        continue
    }

    $match = Measure-Match -A $preview.Png -B $exportPng
    $structure = $true
    $notes = @()

    if ($preview.Report.layer_count -ne $case.Layers) {
        $structure = $false
        $notes += ("layers {0} != {1}" -f $preview.Report.layer_count, $case.Layers)
    }

    if ($case.Layers -eq 0) {
        $black = Get-Pixel -Path $preview.Png -X $case.LowerProbe[0] -Y $case.LowerProbe[1]
        $exportBlack = Get-Pixel -Path $exportPng -X $case.LowerProbe[0] -Y $case.LowerProbe[1]
        if (-not (Test-Black $black)) { $structure = $false; $notes += "preview centre is $($black.R),$($black.G),$($black.B)" }
        if (-not (Test-Close $black $exportBlack $probeTolerance)) { $structure = $false; $notes += 'preview and export differ at the centre' }
    }
    else {
        $lower = Get-Pixel -Path $preview.Png -X $case.LowerProbe[0] -Y $case.LowerProbe[1]
        $exportLower = Get-Pixel -Path $exportPng -X $case.LowerProbe[0] -Y $case.LowerProbe[1]
        if (-not (Test-Close $lower $exportLower $probeTolerance)) {
            $structure = $false
            $notes += ("lower probe preview {0},{1},{2} vs export {3},{4},{5}" -f $lower.R, $lower.G, $lower.B, $exportLower.R, $exportLower.G, $exportLower.B)
        }

        if ($null -ne $case.UpperProbe) {
            $upper = Get-Pixel -Path $preview.Png -X $case.UpperProbe[0] -Y $case.UpperProbe[1]
            $exportUpper = Get-Pixel -Path $exportPng -X $case.UpperProbe[0] -Y $case.UpperProbe[1]
            if (-not (Test-Close $upper $exportUpper $probeTolerance)) {
                $structure = $false
                $notes += ("upper probe preview {0},{1},{2} vs export {3},{4},{5}" -f $upper.R, $upper.G, $upper.B, $exportUpper.R, $exportUpper.G, $exportUpper.B)
            }

            # The portrait's side margin: the lower layer must be visible there, not black padding.
            if ($case.Fixture -eq 'layered') {
                if (-not (Test-Blue $lower)) { $structure = $false; $notes += "nothing of the lower layer beside the portrait ($($lower.R),$($lower.G),$($lower.B))" }
                if (-not (Test-Green $upper)) { $structure = $false; $notes += "the portrait is not on top at the centre ($($upper.R),$($upper.G),$($upper.B))" }
            }

            if ($case.Fixture -eq 'hidden') {
                if (-not (Test-Blue $upper)) { $structure = $false; $notes += "a hidden track still contributed ($($upper.R),$($upper.G),$($upper.B))" }
            }

            # Geometry, measured rather than inferred: where the portrait's edges are on the canvas.
            $previewEdges = Get-EdgeCentres -Path $preview.Png -Y 540
            $exportEdges = Get-EdgeCentres -Path $exportPng -Y 540
            $edgesAgree = ($previewEdges.Count -eq $exportEdges.Count)
            if ($edgesAgree) {
                for ($e = 0; $e -lt $previewEdges.Count; $e++) {
                    if ([math]::Abs($previewEdges[$e] - $exportEdges[$e]) -gt 2) { $edgesAgree = $false }
                }
            }
            if (-not $edgesAgree) {
                $structure = $false
                $notes += ("edges preview [{0}] vs export [{1}]" -f ($previewEdges -join ','), ($exportEdges -join ','))
            }
            else {
                $notes += ("edges at {0} agree" -f ($previewEdges -join ','))
            }
        }
    }

    $scorePass = ($null -ne $match.Psnr -and $match.Psnr -ge $minPsnr -and $null -ne $match.Ssim -and $match.Ssim -ge $minSsim)
    $scoreText = if ($null -eq $match.Psnr) { 'psnr n/a' } else { 'psnr {0:0.00} dB ssim {1:0.0000}' -f $match.Psnr, $match.Ssim }
    $scores.Add([pscustomobject]@{ Case = $case.Tag; Fixture = $case.Fixture; Frame = $case.Frame; Psnr = $match.Psnr; Ssim = $match.Ssim; ElapsedMs = $preview.Report.elapsed_ms; Overlay = $preview.Report.overlay })

    Add-Check -Id $id -Description ("{0}: {1}" -f $case.Tag, $case.Expect) `
        -Expected ("{0}; {1} >= {2:0} dB, ssim >= {3:0.00}; probes agree" -f $case.Expect, $scoreText, $minPsnr, $minSsim) `
        -Actual ("layers={0}; {1}; {2}" -f $preview.Report.layer_count, $scoreText, $(if ($notes.Count -eq 0) { 'probes agree' } else { $notes -join '; ' })) `
        -Pass ($scorePass -and $structure) `
        -Note ([string]$preview.Report.overlay)
}

# ---------------------------------------------------------------- the playback path
#
# The monitor plays through the render graph, not through the still-frame compositor, so parity has to
# be checked on the frames that path produces. Each case is decoded by the playback decoder at a frame
# index and compared with the same frame of the rendered export.

$liveIndex = $cases.Count
foreach ($case in $cases) {
    $liveIndex++
    $id = 'L{0:00}' -f ($liveIndex - $cases.Count)
    $live = Get-LiveFrame -Project $fixtures[$case.Fixture] -FrameIndex $case.Frame -Tag $case.Tag
    if ($null -eq $live) {
        Add-Check -Id $id -Description ("playback frame for {0}" -f $case.Tag) -Expected 'a frame from the playback decoder' -Actual 'no frame or non-zero exit' -Pass $false
        continue
    }

    $exportPng = Join-Path $parityDir ("export-{0}.png" -f $case.Tag)
    if (-not (Test-Path -LiteralPath $exportPng)) {
        $null = Get-FramePng -Video $exports[$case.Fixture] -Index $case.Frame -Out $exportPng
    }

    $match = Measure-Match -A $live.Png -B $exportPng
    $structure = $true
    $notes = @()

    if ($case.Layers -eq 0) {
        $centre = Get-Pixel -Path $live.Png -X $case.LowerProbe[0] -Y $case.LowerProbe[1]
        if (-not (Test-Black $centre)) { $structure = $false; $notes += "centre is $($centre.R),$($centre.G),$($centre.B), not black" }
    }
    else {
        $lower = Get-Pixel -Path $live.Png -X $case.LowerProbe[0] -Y $case.LowerProbe[1]
        $exportLower = Get-Pixel -Path $exportPng -X $case.LowerProbe[0] -Y $case.LowerProbe[1]
        if (-not (Test-Close $lower $exportLower $probeTolerance)) {
            $structure = $false
            $notes += ("lower probe playback {0},{1},{2} vs export {3},{4},{5}" -f $lower.R, $lower.G, $lower.B, $exportLower.R, $exportLower.G, $exportLower.B)
        }

        if ($null -ne $case.UpperProbe) {
            $upper = Get-Pixel -Path $live.Png -X $case.UpperProbe[0] -Y $case.UpperProbe[1]
            $exportUpper = Get-Pixel -Path $exportPng -X $case.UpperProbe[0] -Y $case.UpperProbe[1]
            if (-not (Test-Close $upper $exportUpper $probeTolerance)) {
                $structure = $false
                $notes += ("upper probe playback {0},{1},{2} vs export {3},{4},{5}" -f $upper.R, $upper.G, $upper.B, $exportUpper.R, $exportUpper.G, $exportUpper.B)
            }
        }

        if ($case.Fixture -eq 'hidden' -and $null -ne $case.UpperProbe) {
            $upper = Get-Pixel -Path $live.Png -X $case.UpperProbe[0] -Y $case.UpperProbe[1]
            if (-not (Test-Blue $upper)) { $structure = $false; $notes += "a hidden track contributed in playback ($($upper.R),$($upper.G),$($upper.B))" }
        }
    }

    $scorePass = ($null -ne $match.Psnr -and $match.Psnr -ge $minPsnr -and $null -ne $match.Ssim -and $match.Ssim -ge $minSsim)
    $scoreText = if ($null -eq $match.Psnr) { 'psnr n/a' } else { 'psnr {0:0.00} dB ssim {1:0.0000}' -f $match.Psnr, $match.Ssim }
    Add-Check -Id $id -Description ("playback composition: {0}" -f $case.Expect) `
        -Expected ("the export's composition; {0} >= {1:0} dB, ssim >= {2:0.00}" -f 'psnr', $minPsnr, $minSsim) `
        -Actual ("{0}; {1}" -f $scoreText, $(if ($notes.Count -eq 0) { 'probes agree' } else { $notes -join '; ' })) `
        -Pass ($scorePass -and $structure)
}

# Frame alignment. A range graph seeks each input by time, so an off-by-one-frame landing would still
# score well on similar frames - which is why the check is that the same index matches better than its
# neighbours, on moving footage where neighbours genuinely differ.
$perfProject = Join-Path $root 'samples\mission4\perf-two-layer-1080p.reatl'
if (Test-Path -LiteralPath $perfProject) {
    $perfExport = Join-Path $outDir 'parity-perf-two-layer.mp4'
    $perfRun = Invoke-App @('--sequence-export', $perfProject, '--out', $perfExport, '--preset', 'medium')
    if ($perfRun.ExitCode -ne 0) {
        Add-Check -Id 'L12' -Description 'frame alignment on moving footage' -Expected 'a rendered export of the perf fixture' -Actual ('export failed: exit ' + $perfRun.ExitCode) -Pass $false
    }
    else {
        $alignments = @()
        foreach ($probeFrame in @(45, 96, 150)) {
            $liveFrame = Get-LiveFrame -Project $perfProject -FrameIndex $probeFrame -Tag ("align-{0}" -f $probeFrame)
            if ($null -eq $liveFrame) { $alignments += "no playback frame at $probeFrame"; continue }
            $neighbourScores = @{}
            foreach ($offset in @(-1, 0, 1)) {
                $png = Join-Path $parityDir ("perf-{0}-{1:+0;-0;0}.png" -f $probeFrame, $offset)
                if (-not (Get-FramePng -Video $perfExport -Index ($probeFrame + $offset) -Out $png)) { continue }
                $neighbourScores[$offset] = (Measure-Match -A $liveFrame.Png -B $png).Psnr
            }

            $same = $neighbourScores[0]
            $best = ($neighbourScores.Values | Measure-Object -Maximum).Maximum
            $scoresText = ($neighbourScores.Keys | Sort-Object | ForEach-Object { '{0:+0;-0;0} {1:0.00}' -f $_, $neighbourScores[$_] }) -join ' dB, '
            if ($null -eq $same -or $null -eq $best -or $same -lt $best - 0.01) {
                $alignments += ("frame {0}: same-index {1:0.00} dB is not the best ({2})" -f $probeFrame, $same, $scoresText)
            }
            else {
                $alignments += ("frame {0}: same-index best ({1})" -f $probeFrame, $scoresText)
            }
        }

        Add-Check -Id 'L12' -Description 'Playback frames land on the same index as the export' `
            -Expected 'the same frame index scores highest against the export, at every probe' `
            -Actual (($alignments | Where-Object { $_ -like 'frame*: same-index best*' }).Count.ToString() + '/3 probes aligned; ' + ($alignments -join '; ')) `
            -Pass (@($alignments | Where-Object { $_ -like 'frame*: same-index best*' }).Count -eq 3)
    }
}

# ---------------------------------------------------------------- placement table vs ffmpeg

$sizes = @('480x640', '854x480', '1280x720', '1001x1000', '641x359', '1080x1920', '4096x2160', '1920x1080')
$layoutArgs = @('--layout-fit', '--canvas', '1920x1080', '--report', (Join-Path $parityDir 'layout.json'))
foreach ($s in $sizes) { $layoutArgs += @('--size', $s) }
$layoutRun = Invoke-App $layoutArgs
$layout = Get-Content -LiteralPath (Join-Path $parityDir 'layout.json') -Raw | ConvertFrom-Json

$mismatches = @()
foreach ($row in $layout.placements) {
    $ffArgs = @('-hide_banner', '-nostdin', '-f', 'lavfi', '-i', ("color=c=red:s={0}:d=0.05:r=30" -f $row.source),
        '-vf', 'scale=1920:1080:force_original_aspect_ratio=decrease:force_divisible_by=2,showinfo', '-frames:v', '1', '-f', 'null', '-')
    $ff = Invoke-Ffmpeg $ffArgs
    $ffW = 0; $ffH = 0
    if ($ff.StdErr -match 's:([0-9]+)x([0-9]+)') {
        $ffW = [int]$Matches[1]; $ffH = [int]$Matches[2]
    }
    if ($ffW -ne $row.width -or $ffH -ne $row.height) {
        $mismatches += ("{0}: layout {1}x{2} vs ffmpeg {3}x{4}" -f $row.source, $row.width, $row.height, $ffW, $ffH)
    }
}
Add-Check -Id ('P{0:00}' -f ($cases.Count + 1)) -Description 'The shared placement table matches ffmpeg aspect fitting' `
    -Expected ("{0} sizes: identical scaled dimensions" -f $sizes.Count) `
    -Actual $(if ($mismatches.Count -eq 0) { "$($sizes.Count)/$($sizes.Count) identical" } else { $mismatches -join '; ' }) `
    -Pass ($mismatches.Count -eq 0)

# ---------------------------------------------------------------- timing

$timingPass = $timings.Count -gt 0
$meanMs = if ($timingPass) { ($timings | Measure-Object -Average).Average } else { 0 }
$maxMs = if ($timingPass) { ($timings | Measure-Object -Maximum).Maximum } else { 0 }
Add-Check -Id ('P{0:00}' -f ($cases.Count + 2)) -Description 'Compositing a two-layer frame stays under a second' `
    -Expected 'every case under 1000 ms, reported for the responsiveness record' `
    -Actual ("mean {0:0.0} ms, max {1:0.0} ms over {2} cases" -f $meanMs, $maxMs, $timings.Count) `
    -Pass ($timingPass -and $maxMs -lt 1000)

# ---------------------------------------------------------------- summary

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
    mission = 'mission003-preview-parity'
    generated = (Get-Date).ToString('o')
    result = $result
    passed = $passed
    failed = $failed
    app = $exe
    thresholds = [pscustomobject]@{ psnr_db = $minPsnr; ssim = $minSsim; probe_tolerance = $probeTolerance }
    timing_ms = [pscustomobject]@{ mean = [math]::Round($meanMs, 1); max = [math]::Round($maxMs, 1); cases = $timings.Count }
    scores = $scores
    checks = $script:checks
}
$reportPath = Join-Path $reportDir 'preview-parity.json'
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $reportPath -Encoding UTF8
Log ("report : {0}" -f $reportPath)
Log ("log    : {0}" -f $logPath)

if (-not $KeepFrames) {
    Get-ChildItem -LiteralPath $parityDir -Filter 'export-*.png' -ErrorAction SilentlyContinue | Remove-Item -Force
}

exit $(if ($failed -eq 0) { 0 } else { 1 })
