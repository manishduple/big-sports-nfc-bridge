param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDir,

    [Parameter(Mandatory = $true)]
    [string]$OutputFile
)

$ErrorActionPreference = "Stop"

function Get-WixId([string]$seed) {
    $hash = [System.Security.Cryptography.MD5]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($seed))
    return ("F_" + (-join ($hash[0..3] | ForEach-Object { '{0:X2}' -f $_ }))).ToUpperInvariant()
}

function Get-DirId([string]$relativePath) {
    return "Dir_" + ($relativePath -replace '[^A-Za-z0-9]', '_')
}

$publishPath = (Resolve-Path $PublishDir).Path.TrimEnd('\')
$files = Get-ChildItem -Path $publishPath -Recurse -File | Sort-Object FullName

$dirMap = @{}
foreach ($file in $files) {
    $relative = $file.FullName.Substring($publishPath.Length).TrimStart('\')
    if ($relative -notmatch '\\') {
        continue
    }

    $parentId = 'INSTALLFOLDER'
    $currentPath = ''
    foreach ($segment in (Split-Path $relative -Parent -split '\\')) {
        $currentPath = if ($currentPath) { "$currentPath\$segment" } else { $segment }
        $dirId = Get-DirId $currentPath
        if (-not $dirMap.ContainsKey($dirId)) {
            $dirMap[$dirId] = @{
                Id = $dirId
                Name = $segment
                ParentId = $parentId
            }
        }

        $parentId = $dirId
    }
}

$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('<?xml version="1.0" encoding="utf-8"?>')
[void]$sb.AppendLine('<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">')

if ($dirMap.Count -gt 0) {
    [void]$sb.AppendLine('  <Fragment>')
    [void]$sb.AppendLine('    <DirectoryRef Id="INSTALLFOLDER">')

    function Write-DirTree([string]$parentId) {
        foreach ($entry in ($dirMap.Values | Where-Object { $_.ParentId -eq $parentId } | Sort-Object Id)) {
            [void]$sb.AppendLine("      <Directory Id=""$($entry.Id)"" Name=""$($entry.Name)"">")
            Write-DirTree $entry.Id
            [void]$sb.AppendLine('      </Directory>')
        }
    }

    Write-DirTree 'INSTALLFOLDER'
    [void]$sb.AppendLine('    </DirectoryRef>')
    [void]$sb.AppendLine('  </Fragment>')
}

[void]$sb.AppendLine('  <Fragment>')
[void]$sb.AppendLine('    <ComponentGroup Id="PublishedFiles">')

foreach ($file in $files) {
    $relative = $file.FullName.Substring($publishPath.Length).TrimStart('\')
    $fileId = Get-WixId "file:$relative"
    $componentId = Get-WixId "component:$relative"
    $directoryId = if ($relative -match '\\') {
        Get-DirId (Split-Path $relative -Parent)
    }
    else {
        'INSTALLFOLDER'
    }

    $isServiceExe = ($relative -eq 'GamingCrmNfcService.exe')
    $isAppSettings = ($relative -ieq 'appsettings.json')

    if ($isServiceExe -or $isAppSettings) {
        [void]$sb.AppendLine("      <Component Id=""$componentId"" Directory=""$directoryId"" Guid=""*"" NeverOverwrite=""yes"">")
    }
    else {
        [void]$sb.AppendLine("      <Component Id=""$componentId"" Directory=""$directoryId"" Guid=""*"">")
    }

    if ($isServiceExe) {
        [void]$sb.AppendLine("        <File Id=""GamingCrmNfcServiceExe"" Source=""$($file.FullName)"" KeyPath=""yes"" />")
        [void]$sb.AppendLine('        <ServiceInstall')
        [void]$sb.AppendLine('          Id="GamingCrmNfcServiceInstall"')
        [void]$sb.AppendLine('          Name="GamingCRMNFCService"')
        [void]$sb.AppendLine('          DisplayName="Gaming CRM NFC Service"')
        [void]$sb.AppendLine('          Description="NFC Scanner Bridge Service for Gaming CRM"')
        [void]$sb.AppendLine('          Type="ownProcess"')
        [void]$sb.AppendLine('          Start="auto"')
        [void]$sb.AppendLine('          Account="LocalSystem"')
        [void]$sb.AppendLine('          ErrorControl="normal"')
        [void]$sb.AppendLine('          Vital="yes" />')
        [void]$sb.AppendLine('        <ServiceControl')
        [void]$sb.AppendLine('          Id="GamingCrmNfcServiceControl"')
        [void]$sb.AppendLine('          Name="GamingCRMNFCService"')
        [void]$sb.AppendLine('          Start="install"')
        [void]$sb.AppendLine('          Stop="both"')
        [void]$sb.AppendLine('          Remove="uninstall"')
        [void]$sb.AppendLine('          Wait="no" />')
    }
    elseif ($isAppSettings) {
        [void]$sb.AppendLine("        <File Id=""AppSettingsJson"" Source=""$($file.FullName)"" KeyPath=""yes"" />")
    }
    else {
        [void]$sb.AppendLine("        <File Id=""$fileId"" Source=""$($file.FullName)"" KeyPath=""yes"" />")
    }

    [void]$sb.AppendLine('      </Component>')
}

[void]$sb.AppendLine('    </ComponentGroup>')
[void]$sb.AppendLine('  </Fragment>')
[void]$sb.AppendLine('</Wix>')

Set-Content -Path $OutputFile -Value $sb.ToString() -Encoding UTF8
Write-Host "Generated $OutputFile with $($files.Count) files and $($dirMap.Count) directories."
