<#
Runs the Milestone A timeline-core suite.

The checks live inside the application (`ReaVideoTrim.exe --selftest`), so they exercise the same
classes the window will use rather than a copy of the logic in a test project. This script builds the
app, runs the suite, keeps the machine-readable report and fails the build when any check fails.

Usage: powershell -ExecutionPolicy Bypass -File tests\timeline-core.ps1 [-Configuration Release]
#>

param(
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$inv = [System.Globalization.CultureInfo]::InvariantCulture

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\ReaVideoTrim\ReaVideoTrim.csproj'
$exe = Join-Path $root "src\ReaVideoTrim\bin\$Configuration\net10.0-windows\ReaVideoTrim.exe"
$reportPath = Join-Path $root 'reports\timeline-core.json'
$logDir = Join-Path $root 'logs'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logPath = Join-Path $logDir "timeline-core-$stamp.log"

New-Item -ItemType Directory -Force -Path (Join-Path $root 'reports') | Out-Null
New-Item -ItemType Directory -Force -Path $logDir | Out-Null

function Log([string]$text) {
    Write-Host $text
    Add-Content -LiteralPath $logPath -Value $text
}

Log '=================================================================='
Log 'Mission 002 / Milestone A - timeline core'
Log ("started : {0}" -f (Get-Date -Format 's'))
Log ("project : {0}" -f $project)
Log '=================================================================='

Push-Location (Join-Path $root 'src\ReaVideoTrim')
try {
    $build = & dotnet build -c $Configuration --nologo 2>&1
    $buildExit = $LASTEXITCODE
} finally {
    Pop-Location
}

$build | ForEach-Object { Add-Content -LiteralPath $logPath -Value $_ }
if ($buildExit -ne 0) {
    $build | Where-Object { $_ -match 'error' } | ForEach-Object { Write-Host $_ }
    Log ("BUILD FAILED (exit {0})" -f $buildExit)
    exit 1
}

if (-not (Test-Path -LiteralPath $exe)) {
    Log ("BUILD reported success but the executable is missing: {0}" -f $exe)
    exit 1
}

# Run the suite. The executable owns the checks and writes the JSON report itself.
# Start-Process, not the call operator: this is a GUI-subsystem executable and PowerShell does not
# wait for those, which would race the report file.
$stdout = [System.IO.Path]::GetTempFileName()
$stderr = [System.IO.Path]::GetTempFileName()
try {
    $process = Start-Process -FilePath $exe -ArgumentList @('--selftest', '--report', ('"' + $reportPath + '"')) `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr -NoNewWindow -Wait -PassThru
    $exit = $process.ExitCode
    foreach ($line in (Get-Content -LiteralPath $stdout -ErrorAction SilentlyContinue)) { Log $line }
    foreach ($line in (Get-Content -LiteralPath $stderr -ErrorAction SilentlyContinue)) { Log $line }
}
finally {
    Remove-Item -LiteralPath $stdout, $stderr -Force -ErrorAction SilentlyContinue
}

if (-not (Test-Path -LiteralPath $reportPath)) {
    Log 'The suite produced no report; treating that as a failure.'
    exit 1
}

$report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
$failed = @($report.checks | Where-Object { -not $_.pass })

Log ''
Log ("report : {0} (rewritten by the run)" -f $reportPath)
Log ("log    : {0}" -f $logPath)

if ($exit -ne 0 -or $failed.Count -gt 0 -or $report.result -ne 'PASS') {
    Log ''
    Log ("RESULT: FAIL ({0} of {1} checks failed)" -f $failed.Count, $report.checks.Count)
    exit 1
}

Log ("RESULT: PASS ({0} checks)" -f $report.checks.Count)
exit 0
