<#
preview-audio.ps1 - Mission 003: preview audio must be the export's mix.

Renders the preview audio with the application's own path (--preview-audio, which is the mixer the
workspace plays) and compares it against the audio decoded from the rendered MP4:

  A01  format and duration of the preview mix
  A02  the gap is silent in both, and the silent window starts and ends at the same time
  A03  a muted track is silent in both
  A04  band levels of the preview mix against the export's, at two positions
  A05  100 ms RMS envelope alignment: the best lag must be zero
  A06  render time, reported for the responsiveness record

AAC in the export adds about 21 ms of priming delay, which is far below one 100 ms window, so the
envelope comparison is a genuine alignment test rather than a measurement of the codec's delay.

Usage: powershell -ExecutionPolicy Bypass -File tests\preview-audio.ps1 [-AppExe <path>] [-SkipExport]
#>

param(
    [string]$AppExe = '',
    [switch]$SkipExport
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$inv = [System.Globalization.CultureInfo]::InvariantCulture

$root = Split-Path -Parent $PSScriptRoot
$exe = if ($AppExe) { (Resolve-Path -LiteralPath $AppExe).Path } else { Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe' }
$reportDir = Join-Path $root 'reports'
$audioDir = Join-Path $reportDir 'audio'
$logDir = Join-Path $root 'logs'
$outDir = Join-Path $root 'media\out'
$fixtureDir = Join-Path $root 'samples\milestone3'

foreach ($d in @($reportDir, $audioDir, $logDir, $outDir)) {
    New-Item -ItemType Directory -Force -Path $d | Out-Null
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logPath = Join-Path $logDir "preview-audio-$stamp.log"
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
    $stdout = [string](Get-Content -LiteralPath $outFile -Raw -ErrorAction SilentlyContinue)
    $stderr = [string](Get-Content -LiteralPath $errFile -Raw -ErrorAction SilentlyContinue)
    Remove-Item -LiteralPath $outFile, $errFile -Force -ErrorAction SilentlyContinue
    return [pscustomobject]@{ ExitCode = $p.ExitCode; StdOut = $stdout; StdErr = $stderr }
}

function Invoke-App { param([string[]]$Arguments) Invoke-Tool -FilePath $exe -Arguments $Arguments }

# ffmpeg through cmd with file redirection: Start-Process's redirects were truncating a long log, and
# silencedetect's report arrives late in that log, so the whole stream has to be captured.
function Invoke-Ffmpeg {
    param([string[]]$Arguments)
    $outFile = [System.IO.Path]::GetTempFileName()
    $errFile = [System.IO.Path]::GetTempFileName()
    $quoted = foreach ($a in $Arguments) {
        if ($a -match '\s|"') { '"' + ($a -replace '"', '\"') + '"' } else { $a }
    }
    $line = 'ffmpeg ' + ($quoted -join ' ') + ' > "' + $outFile + '" 2> "' + $errFile + '"'
    $p = Start-Process -FilePath 'cmd.exe' -ArgumentList '/c', $line -NoNewWindow -Wait -PassThru
    $stdout = [string](Get-Content -LiteralPath $outFile -Raw -ErrorAction SilentlyContinue)
    $stderr = [string](Get-Content -LiteralPath $errFile -Raw -ErrorAction SilentlyContinue)
    Remove-Item -LiteralPath $outFile, $errFile -Force -ErrorAction SilentlyContinue
    return [pscustomobject]@{ ExitCode = $p.ExitCode; StdOut = $stdout; StdErr = $stderr }
}

$build = Invoke-Tool -FilePath 'dotnet' -Arguments @('build', (Join-Path $root 'src\ReaVideoTrim'), '-c', 'Release', '--nologo')
if ($build.ExitCode -ne 0) {
    Log $build.StdOut
    Log $build.StdErr
    Log 'build failed; nothing was measured.'
    exit 1
}

Log "preview audio - $stamp"
Log ("exe written: {0}" -f (Get-Item -LiteralPath $exe).LastWriteTime.ToString('o'))

function Get-BandLevel([string]$File, [double]$Start, [double]$Duration, [int]$Frequency) {
    $filter = "bandpass=f=${Frequency}:width_type=h:w=60,volumedetect"
    $r = Invoke-Ffmpeg @('-hide_banner', '-nostats', '-ss', $Start.ToString('0.000000', $inv),
        '-t', $Duration.ToString('0.000000', $inv), '-i', $File, '-af', $filter, '-f', 'null', '-')
    if ($r.StdErr -match 'mean_volume:\s*(-?[0-9.]+) dB') { return [double]::Parse($Matches[1], $inv) }
    return -120.0
}

function Get-OverallLevel([string]$File) {
    $r = Invoke-Ffmpeg @('-hide_banner', '-nostats', '-i', $File, '-af', 'volumedetect', '-f', 'null', '-')
    if ($r.StdErr -match 'mean_volume:\s*(-?[0-9.]+) dB') { return [double]::Parse($Matches[1], $inv) }
    return -120.0
}

function Get-SilenceWindows([string]$File) {
    $r = Invoke-Ffmpeg @('-hide_banner', '-nostats', '-i', $File, '-af', 'silencedetect=noise=-50dB:d=0.3', '-f', 'null', '-')
    $windows = New-Object System.Collections.Generic.List[object]
    $start = $null
    foreach ($line in ($r.StdErr -split "`n")) {
        if ($line -match 'silence_start:\s*(-?[0-9.]+)') { $start = [double]::Parse($Matches[1], $inv) }
        elseif ($line -match 'silence_end:\s*(-?[0-9.]+)') {
            $end = [double]::Parse($Matches[1], $inv)
            if ($null -ne $start) {
                $windows.Add([pscustomobject]@{ Start = $start; End = $end; Length = $end - $start })
                $start = $null
            }
        }
    }

    # The comma stops PowerShell from unwrapping a one-item list into a bare object, which would make
    # .Count disappear and turn "one silent window" into "no silent windows".
    return ,$windows
}

# 100 ms RMS envelope: one value per 4800-sample window of the already-mixed stream.
function Get-Envelope([string]$File) {
    $r = Invoke-Ffmpeg @('-hide_banner', '-nostats', '-i', $File,
        '-af', 'asetnsamples=n=4800,astats=metadata=1:reset=1,ametadata=mode=print:file=-', '-f', 'null', '-')
    $values = New-Object System.Collections.Generic.List[double]
    foreach ($line in ($r.StdOut -split "`n")) {
        if ($line -match 'RMS_level=(-?[0-9.]+)') {
            $value = [double]::Parse($Matches[1], $inv)
            if ($value -lt -120) { $value = -120 }
            $values.Add($value)
        }
    }

    return ,$values
}

function Invoke-PreviewAudio {
    param([string]$Project, [string]$Tag)
    $wav = Join-Path $outDir ("preview-{0}.wav" -f $Tag)
    $json = Join-Path $audioDir ("preview-{0}.json" -f $Tag)
    $run = Invoke-App @('--preview-audio', $Project, '--out', $wav, '--report', $json)
    if ($run.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $wav)) {
        return $null
    }

    return [pscustomobject]@{
        Wav = $wav
        WavBytes = (Get-Item -LiteralPath $wav).Length
        Report = (Get-Content -LiteralPath $json -Raw | ConvertFrom-Json)
    }
}

$fixtures = [ordered]@{
    layered = (Join-Path $fixtureDir 'layered.reatl')
    gap = (Join-Path $fixtureDir 'gap.reatl')
    muted = (Join-Path $fixtureDir 'muted.reatl')
}

# ---------------------------------------------------------------- exports (twice, for A02/A03)

$exports = @{}
foreach ($name in $fixtures.Keys) {
    $out = Join-Path $outDir ("parity-{0}.mp4" -f $name)
    if (-not $SkipExport -or -not (Test-Path -LiteralPath $out)) {
        $run = Invoke-App @('--sequence-export', $fixtures[$name], '--out', $out,
            '--report', (Join-Path $audioDir ("export-{0}.json" -f $name)))
        if ($run.ExitCode -ne 0) {
            Log ("export failed for {0}: exit {1}" -f $name, $run.ExitCode)
            Log $run.StdErr
            exit 3
        }
    }

    $exports[$name] = $out
}

# ---------------------------------------------------------------- A01 format

$layered = Invoke-PreviewAudio -Project $fixtures['layered'] -Tag 'layered'
if ($null -eq $layered) {
    Log 'the preview audio could not be rendered for the layered fixture.'
    exit 3
}

$duration = [double]$layered.Report.duration_s
$formatOk = ($layered.Report.sample_rate -eq 48000 -and $layered.Report.channels -eq 2 -and -not $layered.Report.silent)
Add-Check -Id 'A01' -Description 'The preview mix is 48 kHz stereo PCM for the sequence duration' `
    -Expected '48000 Hz, 2 channels, not silent, duration within 25 ms of the sequence' `
    -Actual ("{0} Hz, {1} ch, silent={2}, duration {3:0.000} s, {4:0} ms to mix, {5} bytes" -f `
        $layered.Report.sample_rate, $layered.Report.channels, $layered.Report.silent, $duration, `
        $layered.Report.elapsed_ms, $layered.WavBytes) `
    -Pass ($formatOk -and [math]::Abs($duration - 12.2362) -lt 0.025)

# ---------------------------------------------------------------- A02 gap silence

$gap = Invoke-PreviewAudio -Project $fixtures['gap'] -Tag 'gap'
$gapPreviewWindows = Get-SilenceWindows $gap.Wav
$gapExportWindows = Get-SilenceWindows $exports['gap']
$previewWindow = if ($gapPreviewWindows.Count -gt 0) { $gapPreviewWindows[0] } else { $null }
$exportWindow = if ($gapExportWindows.Count -gt 0) { $gapExportWindows[0] } else { $null }
$gapAgrees = $null -ne $previewWindow -and $null -ne $exportWindow `
    -and [math]::Abs($previewWindow.Start - $exportWindow.Start) -lt 0.03 `
    -and [math]::Abs($previewWindow.End - $exportWindow.End) -lt 0.03 `
    -and [math]::Abs($previewWindow.Start - 3.0) -lt 0.03 `
    -and [math]::Abs($previewWindow.End - 6.0) -lt 0.03
Add-Check -Id 'A02' -Description 'The 3-6 s gap is silent in the preview mix exactly where the export is silent' `
    -Expected 'both silent 3.000-6.000 s, within 30 ms' `
    -Actual ($(if ($null -eq $previewWindow) { 'preview: no silent window' } else { "preview {0:0.000}-{1:0.000} s" -f $previewWindow.Start, $previewWindow.End }) + '; ' +
        $(if ($null -eq $exportWindow) { 'export: no silent window' } else { "export {0:0.000}-{1:0.000} s" -f $exportWindow.Start, $exportWindow.End })) `
    -Pass $gapAgrees

# ---------------------------------------------------------------- A03 muted track

$muted = Invoke-PreviewAudio -Project $fixtures['muted'] -Tag 'muted'
$mutedPreviewLevel = Get-OverallLevel $muted.Wav
$mutedExportLevel = Get-OverallLevel $exports['muted']
Add-Check -Id 'A03' -Description 'A muted track contributes nothing to the preview mix' `
    -Expected 'preview mix and export both below -55 dB' `
    -Actual ("preview {0:0.0} dB, export {1:0.0} dB" -f $mutedPreviewLevel, $mutedExportLevel) `
    -Pass ($mutedPreviewLevel -lt -55 -and $mutedExportLevel -lt -55) `
    -Note 'The muted fixture has the same clips as the gap fixture with V1 muted, so its mix would carry the red and blue tones if the mute were ignored.'

# ---------------------------------------------------------------- A04 band levels

# Windows chosen inside each clip: 1.0 s is the red clip's tone, 7.5 s the blue clip's.
$bandFrequencies = @(440, 880, 1000, 1200)
$bandRows = @()
$bandOk = $true
foreach ($window in @(@(1.0, 'red clip'), @(7.5, 'blue clip'))) {
    foreach ($f in $bandFrequencies) {
        $p = Get-BandLevel $layered.Wav $window[0] 0.4 $f
        $e = Get-BandLevel $exports['layered'] $window[0] 0.4 $f
        $bandRows += [pscustomobject]@{ Window = $window[1]; At = $window[0]; Frequency = $f; Preview = [math]::Round($p, 1); Export = [math]::Round($e, 1); Delta = [math]::Round([math]::Abs($p - $e), 2) }
        if ([math]::Abs($p - $e) -gt 1.5) { $bandOk = $false }
    }
}

$worstBand = $bandRows | Sort-Object -Property Delta -Descending | Select-Object -First 1
Add-Check -Id 'A04' -Description 'Band levels of the preview mix match the export within 1.5 dB' `
    -Expected ("{0} band readings within 1.5 dB" -f $bandRows.Count) `
    -Actual ("worst {0} Hz at {1} s: preview {2} dB vs export {3} dB (delta {4} dB)" -f `
        $worstBand.Frequency, $worstBand.At, $worstBand.Preview, $worstBand.Export, $worstBand.Delta) `
    -Pass $bandOk `
    -Note 'A single source of truth for the mix is what makes this an equality rather than an approximation.'

# ---------------------------------------------------------------- A05 envelope alignment

$layeredEnvelope = Get-Envelope $layered.Wav
$exportEnvelope = Get-Envelope $exports['layered']
$common = [math]::Min($layeredEnvelope.Count, $exportEnvelope.Count)
$bestLag = $null
$bestScore = [double]::PositiveInfinity
foreach ($lag in @(-3, -2, -1, 0, 1, 2, 3)) {
    $sum = 0.0
    $count = 0
    for ($i = 0; $i -lt $common; $i++) {
        $j = $i + $lag
        if ($j -lt 0 -or $j -ge $common) { continue }
        if ($layeredEnvelope[$i] -lt -100 -and $exportEnvelope[$j] -lt -100) { continue }
        $sum += [math]::Abs($layeredEnvelope[$i] - $exportEnvelope[$j])
        $count++
    }

    if ($count -gt 0) {
        $score = $sum / $count
        if ($score -lt $bestScore) { $bestScore = $score; $bestLag = $lag }
    }
}

$maxDelta = 0.0
for ($i = 0; $i -lt $common; $i++) {
    if ($layeredEnvelope[$i] -lt -100 -and $exportEnvelope[$i] -lt -100) { continue }
    $delta = [math]::Abs($layeredEnvelope[$i] - $exportEnvelope[$i])
    if ($delta -gt $maxDelta) { $maxDelta = $delta }
}

Add-Check -Id 'A05' -Description 'The preview mix lines up with the export audibly: best envelope lag is zero' `
    -Expected 'best lag 0 windows, mean deviation under 2 dB, worst window under 8 dB' `
    -Actual ("{0} windows; best lag {1} at {2:0.00} dB mean; worst window {3:0.00} dB" -f $common, $bestLag, $bestScore, $maxDelta) `
    -Pass ($bestLag -eq 0 -and $bestScore -lt 2.0 -and $maxDelta -lt 8.0)

# ---------------------------------------------------------------- A06 render time

$times = @([double]$layered.Report.elapsed_ms, [double]$gap.Report.elapsed_ms, [double]$muted.Report.elapsed_ms)
$meanMs = ($times | Measure-Object -Average).Average
$maxMs = ($times | Measure-Object -Maximum).Maximum
Add-Check -Id 'A06' -Description 'Mixing the preview audio is fast enough to stay out of the way' `
    -Expected 'each mix under 2000 ms (a 12 s timeline measured here)' `
    -Actual ("mean {0:0} ms, max {1:0} ms over {2} timelines" -f $meanMs, $maxMs, $times.Count) `
    -Pass ($maxMs -lt 2000)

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
    mission = 'mission003-preview-audio'
    generated = (Get-Date).ToString('o')
    result = $result
    passed = $passed
    failed = $failed
    app = $exe
    mix_ms = [pscustomobject]@{ mean = [math]::Round($meanMs, 1); max = [math]::Round($maxMs, 1) }
    envelope = [pscustomobject]@{ windows = $common; best_lag = $bestLag; mean_delta_db = [math]::Round($bestScore, 3); max_delta_db = [math]::Round($maxDelta, 3) }
    bands = $bandRows
    checks = $script:checks
}
$reportPath = Join-Path $reportDir 'preview-audio.json'
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $reportPath -Encoding UTF8
Log ("report : {0}" -f $reportPath)
Log ("log    : {0}" -f $logPath)

exit $(if ($failed -eq 0) { 0 } else { 1 })
