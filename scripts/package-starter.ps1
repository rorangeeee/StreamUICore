param(
    [string]$Author = 'when',
    [string]$Version = '1.0.0',
    [string]$PluginsDir = '',
    [string]$PresetsDir = '',
    [string]$OutDir = '',
    [string]$SdkPath = '',
    [switch]$NoBuild,
    [switch]$IncludePreset
)

$ErrorActionPreference = 'Stop'
$coreRoot = Split-Path -Parent $PSScriptRoot
$resolvedPlugins = if ($PluginsDir) { [IO.Path]::GetFullPath($PluginsDir) } else { Join-Path $coreRoot 'plugins' }
$resolvedPresets = if ($PresetsDir) { [IO.Path]::GetFullPath($PresetsDir) } else { Join-Path $coreRoot 'presets' }
$resolvedOut = if ($OutDir) { [IO.Path]::GetFullPath($OutDir) } else { Join-Path $coreRoot 'release' }
New-Item -ItemType Directory -Path $resolvedOut -Force | Out-Null

function Resolve-ExtensionDir([string]$BaseDir, [string]$ShortName) {
    $namespaced = Join-Path $BaseDir "$Author.$ShortName"
    if (Test-Path -LiteralPath $namespaced -PathType Container) { return $namespaced }
    $short = Join-Path $BaseDir $ShortName
    if (Test-Path -LiteralPath $short -PathType Container) { return $short }
    throw "Extension directory not found for '$ShortName' under $BaseDir"
}

function Invoke-PackPlugin([string]$ShortName) {
    $dir = Resolve-ExtensionDir $resolvedPlugins $ShortName
    $args = @('-NoProfile', '-File', (Join-Path $coreRoot 'scripts\pack-plugin.ps1'), '-PluginDir', $dir, '-OutDir', $resolvedOut)
    if ($SdkPath) { $args += @('-SdkPath', $SdkPath) }
    if ($NoBuild) { $args += '-NoBuild' }
    $json = & powershell.exe @args
    if ($LASTEXITCODE -ne 0) { throw "Failed to pack plugin $ShortName" }
    return ($json | Out-String | ConvertFrom-Json)
}

$starterNames = @('obs-scenes', 'desktop-input', 'system-media')
$standaloneNames = @('laplace', 'desktop-audio')

$starterPlugins = @($starterNames | ForEach-Object { Invoke-PackPlugin $_ })
$standalonePlugins = @($standaloneNames | ForEach-Object { Invoke-PackPlugin $_ })

$bundleArgs = @(
    '-NoProfile', '-File', (Join-Path $coreRoot 'scripts\pack-bundle.ps1'),
    '-Author', $Author,
    '-Name', 'starter',
    '-DisplayName', 'StreamUI Starter 常用插件包',
    '-Version', $Version,
    '-Description', '聚合 OBS 场景联动、键鼠输入与系统播放曲目三款通用能力插件。',
    '-License', 'MIT',
    '-Packages', (($starterPlugins | ForEach-Object { $_.file }) -join ','),
    '-OutDir', $resolvedOut
)
$bundleJson = & powershell.exe @bundleArgs
if ($LASTEXITCODE -ne 0) { throw 'Failed to pack Starter bundle.' }
$starterBundle = $bundleJson | Out-String | ConvertFrom-Json

$presetResult = $null
if ($IncludePreset) {
    $presetDir = Resolve-ExtensionDir $resolvedPresets 'latenite'
    $presetArgs = @((Join-Path $coreRoot 'scripts\pack-preset.mjs'), $presetDir, '--out', $resolvedOut)
    if ($NoBuild) { $presetArgs += '--no-build' }
    $presetJson = & node @presetArgs
    if ($LASTEXITCODE -ne 0) { throw 'Failed to pack preset latenite.' }
    $presetResult = $presetJson | Out-String | ConvertFrom-Json
}

$allFiles = [System.Collections.Generic.List[string]]::new()
$allFiles.Add($starterBundle.file)
foreach ($p in $starterPlugins) { $allFiles.Add($p.file) }
foreach ($p in $standalonePlugins) { $allFiles.Add($p.file) }
if ($presetResult) { $allFiles.Add($presetResult.file) }

$sums = foreach ($file in $allFiles) {
    ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($file))
}
$sumsPath = Join-Path $resolvedOut 'EXTENSIONS-SHA256SUMS.txt'
$sums | Set-Content -LiteralPath $sumsPath -Encoding ascii

[ordered]@{
    starterBundle = $starterBundle
    starterPlugins = $starterPlugins
    standalonePlugins = $standalonePlugins
    preset = $presetResult
    checksums = $sumsPath
} | ConvertTo-Json -Depth 6
