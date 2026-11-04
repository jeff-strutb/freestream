<#
.SYNOPSIS
  Builds GPU-P VM Manager: publish the self-contained app, then the MSI. Optional unit tests.
.EXAMPLE
  .\build.ps1                 # publish + MSI
  .\build.ps1 -Test           # also run the Core unit tests first
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Test
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$publish = Join-Path $root 'artifacts\publish'
$msi = Join-Path $root 'artifacts\msi'

if ($Test) {
    dotnet test (Join-Path $root 'tests\GpuPvmManager.Core.Tests') -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "Unit tests failed ($LASTEXITCODE)." }
}

if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish (Join-Path $root 'src\GpuPvmManager.App') -c $Configuration -r win-x64 -o $publish
if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE)." }

dotnet build (Join-Path $root 'src\GpuPvmManager.Installer') -c $Configuration -p:Platform=x64 "-p:PublishDir=$publish\" -o $msi
if ($LASTEXITCODE -ne 0) { throw "MSI build failed ($LASTEXITCODE)." }

Write-Host "App:  $publish\GpuPvmManager.exe"
Write-Host "MSI:  $msi\GpuPvmManager.msi"
