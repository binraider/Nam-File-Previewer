#Requires -Version 5.1
<#
.SYNOPSIS
  Publish Nam File Previewer (self-contained win-x64) and build an MSI installer.

.PARAMETER Configuration
  MSBuild configuration (default: Release).

.PARAMETER Version
  MSI ProductVersion Major.Minor.Build (default: 1.0.0). Bump to upgrade over a prior install.

.PARAMETER SkipPublish
  Skip dotnet publish and reuse the existing publish\win-x64 folder.
#>
[CmdletBinding()]
param(
    [string] $Configuration = "Release",
    [string] $Version = "1.0.0",
    [switch] $SkipPublish
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$project = Join-Path $root "src\NamFilePreviewer\NamFilePreviewer.csproj"
$publishDir = Join-Path $root "publish\win-x64"
$installerProj = Join-Path $root "installer\NamFilePreviewer.Installer.wixproj"
$msiOutDir = Join-Path $root "publish\msi"

if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must be Major.Minor.Build (e.g. 1.0.1). Got: $Version"
}

Write-Host "==> PublishDir: $publishDir"
Write-Host "==> MSI version: $Version"

if (-not $SkipPublish) {
    Write-Host "==> Publishing self-contained win-x64..."
    if (Test-Path $publishDir) {
        Remove-Item -Recurse -Force $publishDir
    }
    New-Item -ItemType Directory -Path $publishDir -Force | Out-Null

    dotnet publish $project `
        -c $Configuration `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=false `
        -p:PublishReadyToRun=true `
        -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
}
elseif (-not (Test-Path (Join-Path $publishDir "NamFilePreviewer.exe"))) {
    throw "SkipPublish set but missing $publishDir\NamFilePreviewer.exe — run without -SkipPublish first."
}

$exe = Join-Path $publishDir "NamFilePreviewer.exe"
if (-not (Test-Path $exe)) {
    throw "Publish output missing NamFilePreviewer.exe at $publishDir"
}

Write-Host "==> Building MSI (WiX + WixUI_Minimal)..."
# Clean WiX intermediates so version bumps don't look for a stale/mismatched .msi name.
$installerDir = Split-Path $installerProj -Parent
@(
    (Join-Path $installerDir "obj"),
    (Join-Path $installerDir "bin"),
    $msiOutDir
) | ForEach-Object {
    if (Test-Path $_) { Remove-Item -Recurse -Force $_ }
}
New-Item -ItemType Directory -Path $msiOutDir -Force | Out-Null

# Trailing slash required for WiX bind path / Files harvest.
$publishDirSlash = $publishDir.TrimEnd('\') + '\'

# WiX always emits NamFilePreviewer.msi (fixed OutputName); we rename after.
dotnet build $installerProj `
    -c $Configuration `
    -p:PublishDir=$publishDirSlash `
    -p:InstallerVersion=$Version `
    -p:OutputPath=$msiOutDir\ `
    --no-incremental
if ($LASTEXITCODE -ne 0) { throw "WiX build failed ($LASTEXITCODE)" }

$versionedName = "NamFilePreviewer-{0}-win-x64.msi" -f $Version
$versioned = Join-Path $msiOutDir $versionedName
$builtMsi = Join-Path $msiOutDir "NamFilePreviewer.msi"
if (-not (Test-Path $builtMsi)) {
    $fallback = Get-ChildItem $msiOutDir -Filter "*.msi" -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    if (-not $fallback) { throw "No .msi produced under $msiOutDir" }
    $builtMsi = $fallback.FullName
}

Move-Item -Force $builtMsi $versioned
Get-ChildItem $msiOutDir -File | Where-Object { $_.Name -ne $versionedName } | Remove-Item -Force

if (-not (Test-Path $versioned)) {
    throw "Expected MSI missing: $versioned"
}

Write-Host ""
Write-Host "MSI ready:"
Write-Host "  $versioned"
Write-Host ""
Write-Host "Install:   msiexec /i `"$versioned`""
Write-Host "Uninstall: Settings → Apps → NAM File Previewer  (or msiexec /x `"$versioned`")"
Write-Host "Upgrade:   bump -Version (e.g. 1.0.1) and rebuild; same UpgradeCode replaces the prior install."
