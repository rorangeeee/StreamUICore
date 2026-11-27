param([string]$HostExecutable = '')

$ErrorActionPreference = 'Stop'
$coreRoot = Split-Path -Parent $PSScriptRoot
$releaseRoot = Join-Path $coreRoot 'release'
New-Item -ItemType Directory -Path $releaseRoot -Force | Out-Null
$coreVersion = (Get-Content -Raw -LiteralPath (Join-Path $coreRoot 'package.json') | ConvertFrom-Json).version
$resolvedHost = if ($HostExecutable) { [IO.Path]::GetFullPath($HostExecutable) } else { Join-Path $coreRoot 'StreamUI Core.exe' }
if (-not (Test-Path -LiteralPath $resolvedHost -PathType Leaf)) { throw "Missing Host executable: $resolvedHost" }

$stageDir = Join-Path $coreRoot ('.local\release-stage-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null
try {
    $stagedExe = Join-Path $stageDir 'StreamUI Core.exe'
    Copy-Item -LiteralPath $resolvedHost -Destination $stagedExe -Force

    $hostInstructions = Join-Path $releaseRoot 'README-Host.txt'
    @'
StreamUICore

Run StreamUI Core.exe. Configuration: http://127.0.0.1:5281/
OBS browser output: http://127.0.0.1:5280/

This Host package contains no presets and no capability plugins.
Zero-build install (recommended): click "Import Package" or drag .suipack / .suiplugin / .suipreset files into the configuration page.
Source install from Git: install Git for Windows, Node.js 22.18+ and the .NET 10 SDK first, then use "Install from Git".
Choose an installed preset on the Preview page and enable it when you are ready to switch the output.

Source and instructions: https://github.com/rorangeeee/StreamUICore
'@ | Set-Content -LiteralPath $hostInstructions -Encoding UTF8

    $hostArchive = Join-Path $releaseRoot ('StreamUICore-' + $coreVersion + '-win-x64.zip')
    Compress-Archive -LiteralPath @($stagedExe, $hostInstructions, (Join-Path $coreRoot 'sdk')) -DestinationPath $hostArchive -Force
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($hostArchive)
    try {
        $names = @($archive.Entries | Where-Object Name | ForEach-Object { $_.FullName.Replace('\','/') })
        $expected = @('StreamUI Core.exe','README-Host.txt','sdk/native/StreamUI.Contracts.dll','sdk/native/sdk.json')
        if (Compare-Object $expected $names) { throw 'Host archive contains unexpected files or is missing the native SDK.' }
    } finally { $archive.Dispose() }
    ((Get-FileHash -LiteralPath $hostArchive -Algorithm SHA256).Hash.ToLower() + '  ' + [IO.Path]::GetFileName($hostArchive)) | Set-Content -LiteralPath (Join-Path $releaseRoot 'SHA256SUMS.txt') -Encoding ascii
    Write-Output ('Core-only release: ' + $hostArchive)
} finally {
    if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
}
