# Measures what a preview playback run costs the machine: CPU, working set and GPU engine utilisation.
#
# Sampling is external (Get-Process + the GPU Engine counters) so the numbers describe the shipped
# binary rather than an instrumented build, and so the same sampler can watch the windowed editor. The
# GPU counters are per process-engine instances (`pid_1234_luid_..._eng_3d`); the ones belonging to the
# sampled process are summed, and "no GPU counters" is reported as unavailable rather than as zero.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\measure-preview-resources.ps1
#          [-Project samples\mission4\perf-two-layer-1080p.reatl] [-Size 1920x1080] [-Seconds 6]
#          [-Out reports\mission004a\resources.json]
param(
    [string]$Project = 'samples\mission4\perf-two-layer-1080p.reatl',
    [string]$Size = '1920x1080',
    [double]$Seconds = 6,
    [string]$Out = 'reports\mission004a\resources.json',
    [int]$IntervalMs = 100
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'src\ReaVideoTrim\bin\Release\net10.0-windows\ReaVideoTrim.exe'
$project = if ([System.IO.Path]::IsPathRooted($Project)) { $Project } else { Join-Path $repo $Project }
$outPath = if ([System.IO.Path]::IsPathRooted($Out)) { $Out } else { Join-Path $repo $Out }

if (-not (Test-Path -LiteralPath $exe)) { throw "missing executable: $exe" }
if (-not (Test-Path -LiteralPath $project)) { throw "missing project: $project" }
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $outPath) | Out-Null

$logicalCpus = [Environment]::ProcessorCount
$args = @('--preview-playback', $project, '--seconds', "$Seconds", '--size', $Size,
    '--report', ($outPath -replace '\.json$', '-playback.json'))
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $exe
$psi.Arguments = ($args | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' '
$psi.UseShellExecute = $false
$psi.RedirectStandardOutput = $true
$psi.CreateNoWindow = $true
$proc = [System.Diagnostics.Process]::Start($psi)

$samples = New-Object System.Collections.Generic.List[object]
$gpuAvailable = $true
$peakWorkingSetMb = 0.0
$cpuSamples = New-Object System.Collections.Generic.List[double]
$treeSamples = New-Object System.Collections.Generic.List[double]
$gpuSamples = New-Object System.Collections.Generic.List[double]
$previousCpuMs = 0.0
$previousTreeMs = 0.0
$previousAt = [DateTime]::UtcNow
$script:children = $null

$iteration = 0
while (-not $proc.HasExited) {
    $iteration++

    # A GPU counter read costs about a second (it walks every process's engine instances), which would
    # turn a 100 ms CPU sampler into a 1 s one and hide the whole run. So it runs rarely, and the CPU
    # interval that spans it is discarded rather than reported as a spike.
    $gpuThisIteration = $false
    if ($gpuAvailable -and ($iteration % 20) -eq 0) {
        try {
            $counter = Get-Counter '\GPU Engine(*)\Utilization Percentage' -ErrorAction Stop
            $mine = @($counter.CounterSamples | Where-Object { $_.InstanceName -like "*pid_$($proc.Id)_*" })
            $gpu = if ($mine.Count -gt 0) { [Math]::Round((($mine | Measure-Object -Property CookedValue -Sum).Sum), 2) } else { 0.0 }
            $gpuSamples.Add($gpu)
            $gpuThisIteration = $true
        }
        catch {
            $gpuAvailable = $false
            Write-Host ('  GPU counters unavailable: ' + $_.Exception.Message)
        }
    }

    $now = [DateTime]::UtcNow
    try { $proc.Refresh() } catch { }
    if ($proc.HasExited) { break }

    # The decoder is ffmpeg, a child of this process: its CPU is the bulk of the cost and is not part of
    # the parent's TotalProcessorTime, so the tree is summed. The child list is resolved once, after the
    # decoder has certainly been started.
    $cpuMs = $proc.TotalProcessorTime.TotalMilliseconds
    if ($null -eq $script:children -and $iteration -gt 3) {
        $script:children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($proc.Id)" -ErrorAction SilentlyContinue |
                ForEach-Object { $_.ProcessId })
    }

    $treeMs = $cpuMs
    foreach ($childPid in @($script:children | Where-Object { $_ })) {
        $child = Get-Process -Id $childPid -ErrorAction SilentlyContinue
        if ($child) { $treeMs += $child.TotalProcessorTime.TotalMilliseconds }
    }

    $wallMs = ($now - $previousAt).TotalMilliseconds
    if (-not $gpuThisIteration -and $wallMs -gt 0 -and $wallMs -lt 1000 -and $previousCpuMs -gt 0) {
        # Percent of one core: a process saturating one thread on a 16-core machine reports ~100 %.
        $cpuSamples.Add([Math]::Round(($cpuMs - $previousCpuMs) / $wallMs * 100.0, 1))
        $treeSamples.Add([Math]::Round(($treeMs - $previousTreeMs) / $wallMs * 100.0, 1))
    }

    $previousCpuMs = $cpuMs
    $previousTreeMs = $treeMs
    $previousAt = $now
    $ws = [Math]::Round($proc.WorkingSet64 / 1048576.0, 1)
    if ($ws -gt $peakWorkingSetMb) { $peakWorkingSetMb = $ws }

    Start-Sleep -Milliseconds $IntervalMs
}

$stdout = $proc.StandardOutput.ReadToEnd()
$proc.WaitForExit()
$exitCode = $proc.ExitCode

function Summary($values) {
    if ($values.Count -eq 0) { return $null }
    $sorted = @($values | Sort-Object)
    return [pscustomobject]@{
        count  = $values.Count
        mean   = [Math]::Round((($values | Measure-Object -Average).Average), 1)
        median = [Math]::Round($sorted[[int]($sorted.Count / 2)], 1)
        max    = [Math]::Round($sorted[-1], 1)
    }
}

$result = [pscustomobject]@{
    measured          = (Get-Date).ToString('o')
    executable        = $exe
    project           = $project
    size              = $Size
    seconds           = $Seconds
    interval_ms       = $IntervalMs
    logical_cpus      = $logicalCpus
    process_exit      = $exitCode
    cpu_percent_of_one_core = Summary $cpuSamples
    cpu_tree_percent_of_one_core = Summary $treeSamples
    decoder_children  = @($script:children)
    gpu_percent       = if ($gpuAvailable) { Summary $gpuSamples } else { $null }
    gpu_available     = $gpuAvailable
    peak_working_set_mb = $peakWorkingSetMb
    console           = ($stdout -split "`r?`n" | Where-Object { $_ })
}

$result | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $outPath -Encoding UTF8

Write-Host ''
Write-Host ('  playback consumer path: {0} at {1} for {2} s' -f (Split-Path -Leaf $project), $Size, $Seconds)
Write-Host ('  cpu per one core : mean {0} %, median {1} %, max {2} % of {3} logical CPUs' -f `
        $result.cpu_percent_of_one_core.mean, $result.cpu_percent_of_one_core.median,
    $result.cpu_percent_of_one_core.max, $logicalCpus)
Write-Host ('  cpu incl. decoder: mean {0} %, median {1} %, max {2} % of one core' -f `
        $result.cpu_tree_percent_of_one_core.mean, $result.cpu_tree_percent_of_one_core.median,
    $result.cpu_tree_percent_of_one_core.max)
if ($gpuAvailable) {
    Write-Host ('  gpu engines      : mean {0} %, max {1} %' -f $result.gpu_percent.mean, $result.gpu_percent.max)
}
else {
    Write-Host '  gpu engines      : counters unavailable on this machine'
}

Write-Host ('  peak working set : {0} MB' -f $peakWorkingSetMb)
Write-Host ('  report           : ' + $outPath)
foreach ($line in $result.console) { Write-Host ('    ' + $line) }
if ($exitCode -ne 0) { throw "the playback run exited $exitCode" }
