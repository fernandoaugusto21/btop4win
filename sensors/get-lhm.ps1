#Requires -Version 7
<#
.SYNOPSIS
  Downloads the LibreHardwareMonitorLib package the bridge builds against into ./packages.
.DESCRIPTION
  The package comes from a release of fernandoaugusto21/LibreHardwareMonitor (upstream master plus board support that
  is not released upstream yet). The SHA-256 is pinned so a replaced asset fails the build instead of being used.
#>
param(
    [string]$Version = '0.9.7-f21.1',
    [string]$Sha256 = ''
)
$ErrorActionPreference = 'Stop'
$pins = @{ '0.9.7-f21.1' = 'd82134a942a83eb1c3dd15a852b9cf7ffbf43feafc7088edbc0714b6739bb2a6' }
if (-not $Sha256) { $Sha256 = $pins[$Version] }

$dir = Join-Path $PSScriptRoot 'packages'
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$file = Join-Path $dir "LibreHardwareMonitorLib.$Version.nupkg"
if (-not (Test-Path $file)) {
    $url = "https://github.com/fernandoaugusto21/LibreHardwareMonitor/releases/download/v$Version/LibreHardwareMonitorLib.$Version.nupkg"
    Write-Host "Downloading $url"
    Invoke-WebRequest -Uri $url -OutFile $file
}
$actual = (Get-FileHash -Algorithm SHA256 $file).Hash.ToLowerInvariant()
if ($Sha256 -and $actual -ne $Sha256.ToLowerInvariant()) {
    Remove-Item $file
    throw "SHA-256 mismatch for $file (expected $Sha256, got $actual)"
}
Write-Host "OK $file ($actual)"
