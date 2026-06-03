# Builds the Gaming CRM NFC Service MSI installer (WiX v5).
param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$publishDir = Join-Path $repoRoot 'publish\sc'
$serviceProject = Join-Path $repoRoot 'GamingCrmNfcService.csproj'
$wixProject = Join-Path $repoRoot 'installer\wix\GamingCrmNfcService.Installer.wixproj'
$distDir = Join-Path $repoRoot 'dist'

$installScript = Join-Path $PSScriptRoot 'Install-Gaming-Crm-Nfc-Service.cmd'
$startScript = Join-Path $PSScriptRoot 'Start-Gaming-Crm-Nfc-Service.cmd'
$uninstallScript = Join-Path $PSScriptRoot 'Uninstall-Gaming-Crm-Nfc-Service.cmd'

$legacyLaunchers = @(
    'Install-Gaming-CRM-NFC-Service.cmd',
    'Start-Gaming-CRM-NFC-Service.cmd',
    'Uninstall-Gaming-CRM-NFC-Service.cmd',
    'Install-As-Administrator.cmd',
    'Start-Service.cmd'
)

Write-Host '==> Publishing self-contained service to' $publishDir
dotnet publish $serviceProject -c $Configuration -r win-x64 --self-contained true -o $publishDir
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

Write-Host '==> Building WiX MSI'
dotnet build $wixProject -c $Configuration
if ($LASTEXITCODE -ne 0) { throw 'WiX build failed.' }

$msiPath = Get-ChildItem -Path (Join-Path $repoRoot 'installer\wix\bin') -Filter 'GamingCrmNfcService-*-win-x64.msi' -Recurse |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1

if ($null -eq $msiPath) {
    throw 'MSI output not found.'
}

New-Item -ItemType Directory -Force -Path $distDir | Out-Null

Get-ChildItem -Path $distDir -File | ForEach-Object {
    $remove = $false
    if ($_.Extension -eq '.msi' -and $_.Name -like 'GamingCrmNfcService-*-win-x64.msi' -and $_.Name -ne $msiPath.Name) {
        $remove = $true
    }
    if ($legacyLaunchers -ccontains $_.Name) {
        $remove = $true
    }
    if ($_.Extension -eq '.exe') {
        $remove = $true
    }
    if ($remove) {
        Remove-Item $_.FullName -Force
        Write-Host "Removed: $($_.Name)"
    }
}

$finalMsi = Join-Path $distDir $msiPath.Name
Copy-Item $msiPath.FullName $finalMsi -Force
Write-Host "MSI created: $finalMsi"

Copy-Item $installScript (Join-Path $distDir 'Install-Gaming-Crm-Nfc-Service.cmd') -Force
Write-Host 'Install launcher: dist\Install-Gaming-Crm-Nfc-Service.cmd'

Copy-Item $startScript (Join-Path $distDir 'Start-Gaming-Crm-Nfc-Service.cmd') -Force
Write-Host 'Start launcher: dist\Start-Gaming-Crm-Nfc-Service.cmd'

Copy-Item $uninstallScript (Join-Path $distDir 'Uninstall-Gaming-Crm-Nfc-Service.cmd') -Force
Write-Host 'Uninstall launcher: dist\Uninstall-Gaming-Crm-Nfc-Service.cmd'

Write-Host 'Build complete.'
