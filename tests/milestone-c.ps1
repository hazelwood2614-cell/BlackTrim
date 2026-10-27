# milestone-c.ps1 - the Milestone C acceptance run, end to end, on the freshly built executable.
#
#   build -> phase A (import three files, place clips on two tracks)
#         -> phase B (reload, play, move, trim, split, undo/redo, save, export, validate)
#         -> phase C (seek across clips, gaps, window sizes)
#
# It drives the real window with Windows SendInput and Windows UI Automation through tools\DesktopTools.psm1,
# captures the desktop with Desktop Duplication, and validates the exported media with ffprobe.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tests\milestone-c.ps1 [-SkipBuild]
param(
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$reportPath = Join-Path $root 'reports\milestone-c.json'
$exportPath = Join-Path $root 'samples\demo\milestone-C-workspace-demo.mp4'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logPath = Join-Path $root ('logs\milestone-c-' + $stamp + '.log')

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $reportPath) | Out-Null
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $logPath) | Out-Null

$log = New-Object System.Collections.Generic.List[string]
function Say([string]$text) {
    Write-Host $text
    $log.Add($text)
}

function Step([string]$name, [scriptblock]$body) {
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    Say ''
    Say ("=== {0} ===" -f $name)
    try {
        & $body
        $watch.Stop()
        Say ("--- {0}: PASS ({1:0.0} s)" -f $name, $watch.Elapsed.TotalSeconds)
        return [pscustomobject]@{ Step = $name; Passed = $true; Seconds = [Math]::Round($watch.Elapsed.TotalSeconds, 1); Error = '' }
    }
    catch {
        $watch.Stop()
        Say ("--- {0}: FAIL ({1:0.0} s): {2}" -f $name, $watch.Elapsed.TotalSeconds, $_.Exception.Message)
        return [pscustomobject]@{ Step = $name; Passed = $false; Seconds = [Math]::Round($watch.Elapsed.TotalSeconds, 1); Error = $_.Exception.Message }
    }
}

$results = New-Object System.Collections.Generic.List[object]

# ------------------------------------------------------------------ build

Get-Process ReaVideoTrim -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600

if (-not $SkipBuild) {
    $results.Add((Step 'build (release)' {
        Push-Location $root
        try {
            $out = & dotnet build 'src\ReaVideoTrim\ReaVideoTrim.csproj' -c Release --nologo 2>&1
            $out | ForEach-Object { Say $_ }
            if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }
        }
        finally { Pop-Location }
        if (-not (Test-Path $exe)) { throw "no executable at $exe after the build" }
        Say ("executable: {0} ({1:yyyy-MM-dd HH:mm:ss})" -f $exe, (Get-Item $exe).LastWriteTime)
    }))
}

if (-not (Test-Path $exe)) { throw "build the application first: $exe is missing" }

# ------------------------------------------------------------------ desktop toolchain

$results.Add((Step 'desktop-control health check' {
    $health = Join-Path $root 'tools\Test-DesktopControlHealth.ps1'
    $out = & powershell -NoProfile -ExecutionPolicy Bypass -File $health 2>&1
    $out | ForEach-Object { Say $_ }
    if ($LASTEXITCODE -ne 0) { throw "the desktop-control health check failed (exit $LASTEXITCODE)" }
}))

# ------------------------------------------------------------------ acceptance phases

foreach ($phase in @(
        @{ Name = 'phase A: import + place clips'; Script = 'acceptance-a.ps1' },
        @{ Name = 'phase B: reload + edit + export'; Script = 'acceptance-b.ps1' },
        @{ Name = 'phase C: seek + window sizes'; Script = 'acceptance-c.ps1' },
        @{ Name = 'window resize'; Script = 'resize.ps1' }
    )) {
    $script = Join-Path $root ('tools\workspace-visual\' + $phase.Script)
    $results.Add((Step $phase.Name {
        $out = & powershell -NoProfile -ExecutionPolicy Bypass -File $script 2>&1
        $out | ForEach-Object { Say $_ }
        if ($LASTEXITCODE -ne 0) { throw "$($phase.Script) exited $LASTEXITCODE" }

        # Join first: `$array -notmatch 'OK'` filters the array and returns the elements that do not
        # match, which is not a boolean test at all and reported a passing phase as a failure.
        $text = ($out | Out-String)
        if ($text -notmatch 'OK') { throw "$($phase.Script) did not report OK" }
    }))
}

# ------------------------------------------------------------------ validate the exported media

$results.Add((Step 'validate the exported video' {
    if (-not (Test-Path $exportPath)) { throw "no exported file at $exportPath" }

    $probe = & ffprobe -v error -show_entries format=duration,size -show_entries stream=codec_name,codec_type,width,height,r_frame_rate,sample_rate,channels -of json $exportPath 2>&1
    $json = $probe | Out-String | ConvertFrom-Json
    $video = $json.streams | Where-Object { $_.codec_type -eq 'video' } | Select-Object -First 1
    $audio = $json.streams | Where-Object { $_.codec_type -eq 'audio' } | Select-Object -First 1
    $duration = [double]$json.format.duration

    Say ("video: {0} {1}x{2} @ {3} fps" -f $video.codec_name, $video.width, $video.height, $video.r_frame_rate)
    Say ("audio: {0} {1} Hz, {2} channel(s)" -f $audio.codec_name, $audio.sample_rate, $audio.channels)
    Say ("duration: {0:0.000} s, size: {1} bytes" -f $duration, $json.format.size)

    if ($video.codec_name -ne 'h264') { throw "expected H.264 video, got $($video.codec_name)" }
    if ($video.width -ne 1920 -or $video.height -ne 1080) { throw "expected 1920x1080, got $($video.width)x$($video.height)" }
    if ($video.r_frame_rate -ne '30/1') { throw "expected 30/1 fps, got $($video.r_frame_rate)" }
    if ($audio.codec_name -ne 'aac') { throw "expected AAC audio, got $($audio.codec_name)" }
    if ([Math]::Abs($duration - 12.2366) -gt 0.2) { throw "expected about 12.24 s of output, got $duration" }

    # A whole-file decode proves the container is readable, not just that ffprobe parsed the header.
    $decode = & ffmpeg -v error -i $exportPath -f null - 2>&1
    if ($LASTEXITCODE -ne 0 -or $decode) { throw "decoding the export reported errors: $decode" }
    Say 'whole-file decode: clean'
}))

# ------------------------------------------------------------------ report

$passed = ($results | Where-Object { $_.Passed }).Count
$report = [ordered]@{
    milestone = 'C - professional editing workspace'
    stamp = $stamp
    exe = $exe
    exe_written = (Get-Item $exe).LastWriteTime.ToString('o')
    passed = $passed
    failed = ($results.Count - $passed)
    result = if ($passed -eq $results.Count) { 'PASS' } else { 'FAIL' }
    steps = $results
    export = $exportPath
    screenshots = @(Get-ChildItem (Join-Path $root 'docs\workspace') -Filter 'ws-*.png' | ForEach-Object { $_.Name })
}
$report | ConvertTo-Json -Depth 6 | Set-Content -Path $reportPath -Encoding UTF8
$log | Set-Content -Path $logPath -Encoding UTF8

Say ''
Say '=================================================================='
Say ("Milestone C acceptance: {0} of {1} steps passed" -f $passed, $results.Count)
Say ("result : {0}" -f $report.result)
Say '=================================================================='
Say ("report : {0}" -f $reportPath)
Say ("log    : {0}" -f $logPath)

if ($passed -ne $results.Count) { exit 1 }
exit 0
