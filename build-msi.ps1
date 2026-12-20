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

Write-Host "==> Building MSI (WiX)..."
New-Item -ItemType Directory -Path $msiOutDir -Force | Out-Null

# Trailing slash required for WiX bind path / Files harvest.
$publishDirSlash = $publishDir.TrimEnd('\') + '\'

dotnet build $installerProj `
    -c $Configuration `
    -p:PublishDir=$publishDirSlash `
    -p:InstallerVersion=$Version `
    -p:OutputPath=$msiOutDir\
if ($LASTEXITCODE -ne 0) { throw "WiX build failed ($LASTEXITCODE)" }

$msi = Get-ChildItem $msiOutDir -Filter "*.msi" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $msi) {
    throw "No .msi produced under $msiOutDir"
}

$versioned = Join-Path $msiOutDir ("NamFilePreviewer-{0}-win-x64.msi" -f $Version)
if ($msi.FullName -ne $versioned) {
    Copy-Item -Force $msi.FullName $versioned
}

Write-Host ""
Write-Host "MSI ready:"
Write-Host "  $($msi.FullName)"
Write-Host "  $versioned"
Write-Host ""
Write-Host "Install:   msiexec /i `"$versioned`""
Write-Host "Uninstall: Settings → Apps → NAM File Previewer  (or msiexec /x `"$versioned`")"
Write-Host "Upgrade:   bump -Version (e.g. 1.0.1) and rebuild; same UpgradeCode replaces the prior install."
