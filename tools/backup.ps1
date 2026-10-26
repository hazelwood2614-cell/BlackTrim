# backup.ps1 - create a verified backup of the working application and its evidence.
#
# The archive is built from a staging copy (so the project itself is never touched), every file is
# hashed into a manifest, and the archive is then extracted to a temporary directory and re-hashed.
# The backup is only reported as good when all hashes match after extraction.
#
# Usage: powershell -ExecutionPolicy Bypass -File tools\backup.ps1 [-Destination <dir>] [-Label <text>]

param(
    [string]$Destination = 'C:\Users\hazel\Downloads\REA VIDEO EDITOR POC-BACKUPS',
    [string]$Label = ''
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$root = Split-Path -Parent $PSScriptRoot
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
if (-not $Label) { $Label = 'mission001.5' }

$commit = 'no-git'
try { $commit = (& git -C $root rev-parse --short HEAD 2>$null) } catch { }
$zipName = "rea-video-trim-$Label-$commit-$stamp.zip"
$zipPath = Join-Path $Destination $zipName
$manifestPath = Join-Path $Destination ($zipName -replace '\.zip$', '.manifest.sha256')
$verifyPath = Join-Path $Destination ($zipName -replace '\.zip$', '.verify.txt')

New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$staging = Join-Path ([System.IO.Path]::GetTempPath()) ("rea-backup-stage-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force -Path $staging | Out-Null

function Copy-Into([string]$relative) {
    $source = Join-Path $root $relative
    if (-not (Test-Path -LiteralPath $source)) { return 0 }
    $target = Join-Path $staging $relative
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
    if ((Get-Item -LiteralPath $source).PSIsContainer) {
        Copy-Item -LiteralPath $source -Destination $target -Recurse -Force
    } else {
        Copy-Item -LiteralPath $source -Destination $target -Force
    }
    return 1
}

Write-Host "staging the working application and evidence..."
$copied = 0
foreach ($item in @('src', 'tests', 'tools', 'docs', 'analysis', '.gitignore', 'README.md', 'run.cmd')) {
    $copied += Copy-Into $item
}

# Evidence that is generated but small enough to keep verbatim.
foreach ($f in Get-ChildItem -LiteralPath (Join-Path $root 'reports') -Filter '*.json' -File -ErrorAction SilentlyContinue) {
    $copied += Copy-Into ("reports\" + $f.Name)
}

# The application as built, and the media that proves it works.
$copied += Copy-Into 'artifacts\clean'
$copied += Copy-Into 'media\test_20s.mp4'
$copied += Copy-Into 'media\out\trim_5-12.mp4'

# A short provenance note travels with the archive.
$provenance = @(
    "project   : REA Video Trim (Mission 001 proof of concept)",
    "created   : $(Get-Date -Format 'o')",
    "git commit: $commit",
    "git tag   : $(try { (& git -C $root describe --tags --always 2>$null) } catch { 'n/a' })",
    "host      : $([System.Environment]::OSVersion.VersionString)",
    "ffmpeg    : $(((& ffmpeg -version 2>$null) | Select-Object -First 1))",
    "note      : unzip anywhere and run artifacts\clean\ReaVideoTrim.exe; ffmpeg/ffprobe must be on PATH."
) -join "`r`n"
Set-Content -LiteralPath (Join-Path $staging 'PROVENANCE.txt') -Value $provenance -Encoding UTF8

# Manifest of every staged file.
$files = Get-ChildItem -LiteralPath $staging -Recurse -File | Sort-Object FullName
$manifest = foreach ($f in $files) {
    $rel = $f.FullName.Substring($staging.Length).TrimStart('\')
    "{0}  {1}" -f (Get-FileHash -Algorithm SHA256 -LiteralPath $f.FullName).Hash.ToLowerInvariant(), ($rel -replace '\\', '/')
}
Set-Content -LiteralPath (Join-Path $staging 'MANIFEST.sha256') -Value $manifest -Encoding UTF8
Copy-Item -LiteralPath (Join-Path $staging 'MANIFEST.sha256') -Destination $manifestPath -Force

Write-Host "compressing $($files.Count + 1) files to $zipPath"
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
Compress-Archive -Path (Join-Path $staging '*') -DestinationPath $zipPath -CompressionLevel Optimal
Remove-Item -LiteralPath $staging -Recurse -Force

# ---- verify by extracting and re-hashing -----------------------------------
Write-Host "verifying the archive by extracting it again..."
$check = Join-Path ([System.IO.Path]::GetTempPath()) ("rea-backup-check-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force -Path $check | Out-Null
Expand-Archive -LiteralPath $zipPath -DestinationPath $check -Force

$lines = Get-Content -LiteralPath $manifestPath
$mismatches = @()
$missing = @()
foreach ($line in $lines) {
    if (-not $line.Trim()) { continue }
    $parts = $line -split '\s+', 2
    $expected = $parts[0]
    $rel = $parts[1] -replace '/', '\'
    $file = Join-Path $check $rel
    if (-not (Test-Path -LiteralPath $file)) { $missing += $rel; continue }
    $actual = (Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash.ToLowerInvariant()
    if ($actual -ne $expected) { $mismatches += $rel }
}

$extracted = @(Get-ChildItem -LiteralPath $check -Recurse -File)
$extractedBytes = ($extracted | Measure-Object -Property Length -Sum).Sum

$report = @(
    "archive          : $zipPath",
    "archive sha256   : $((Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash.ToLowerInvariant())",
    "archive bytes    : $((Get-Item -LiteralPath $zipPath).Length)",
    "manifest         : $manifestPath",
    "manifest entries : $($lines.Count)",
    "extracted files  : $($extracted.Count) ($extractedBytes bytes)",
    "missing files    : $($missing.Count)$(if ($missing.Count) { ' -> ' + ($missing -join ', ') })",
    "hash mismatches  : $($mismatches.Count)$(if ($mismatches.Count) { ' -> ' + ($mismatches -join ', ') })",
    "result           : $(if ($mismatches.Count -eq 0 -and $missing.Count -eq 0) { 'VERIFIED' } else { 'FAILED' })"
)
$report | Set-Content -LiteralPath $verifyPath -Encoding UTF8
$report | ForEach-Object { Write-Host $_ }

Remove-Item -LiteralPath $check -Recurse -Force

if ($mismatches.Count -or $missing.Count) { exit 1 }
exit 0
