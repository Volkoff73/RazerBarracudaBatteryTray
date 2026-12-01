$ErrorActionPreference = "Stop"
$version = "1.0.0"

& "$PSScriptRoot\build.ps1"

$distDir = Join-Path $PSScriptRoot "dist"
if (-not (Test-Path $distDir)) {
    New-Item -ItemType Directory -Path $distDir | Out-Null
}

$zipPath = Join-Path $distDir "RazerBarracudaBatteryTray-v$version-win.zip"
if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}

Compress-Archive -Path `
    (Join-Path $PSScriptRoot "BarracudaBatteryTray.exe"), `
    (Join-Path $PSScriptRoot "README.md"), `
    (Join-Path $PSScriptRoot "README.en.md"), `
    (Join-Path $PSScriptRoot "LICENSE") `
    -DestinationPath $zipPath

Write-Host "Created release archive: $zipPath"
