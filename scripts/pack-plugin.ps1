param(
    [Parameter(Mandatory = $true)][string]$PluginDir,
    [string]$SdkPath = '',
    [string]$OutDir = '',
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$coreRoot = Split-Path -Parent $PSScriptRoot
$root = [IO.Path]::GetFullPath($PluginDir).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
$manifestPath = Join-Path $root 'plugin.json'
if (-not (Test-Path -LiteralPath $manifestPath)) { throw "Missing plugin.json in $root" }
$manifest = Get-Content -Raw -LiteralPath $manifestPath -Encoding UTF8 | ConvertFrom-Json

$slug = '^[a-z0-9][a-z0-9-]{0,29}$'
if ($manifest.sdkVersion -ne 1) { throw 'Plugin manifest must specify sdkVersion=1.' }
if (-not ($manifest.author -and ($manifest.author -cmatch $slug))) { throw 'Plugin manifest must specify a valid lowercase slug "author".' }
$dot = ([string]$manifest.id).IndexOf('.')
if ($dot -le 0) { throw "Plugin manifest id must match '<author>.<name>' (got '$($manifest.id)')." }
$shortName = ([string]$manifest.id).Substring($dot + 1)
if (-not ($shortName -cmatch $slug) -or $manifest.id -cne "$($manifest.author).$shortName") {
    throw "Plugin manifest id must match '<author>.<name>' (got '$($manifest.id)')."
}
if ([string]::IsNullOrWhiteSpace($manifest.name) -or [string]::IsNullOrWhiteSpace($manifest.type)) { throw 'Plugin manifest requires name and type.' }
if (-not ($manifest.version -cmatch '^\d+\.\d+\.\d+$')) { throw 'Plugin manifest version must be x.y.z.' }
if (-not ($manifest.capabilities -and $manifest.capabilities.Count -gt 0)) { throw 'Plugin manifest capabilities are required.' }

function Assert-RelativePath([string]$Value, [string]$Label) {
    if ([string]::IsNullOrWhiteSpace($Value) -or [IO.Path]::IsPathRooted($Value) -or $Value.Contains('\') -or $Value.Contains(':')) {
        throw "Invalid relative path for ${Label}: $Value"
    }
    foreach ($part in $Value.Split('/')) {
        if ($part -eq '' -or $part -eq '.' -or $part -eq '..') { throw "Invalid relative path segment for ${Label}: $Value" }
    }
}

Assert-RelativePath $manifest.assembly 'assembly'
if (-not $manifest.assembly.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) { throw 'Plugin assembly must be a .dll file.' }
if ($manifest.settingsPage) {
    Assert-RelativePath $manifest.settingsPage 'settingsPage'
    if (-not $manifest.settingsPage.EndsWith('.html', [StringComparison]::OrdinalIgnoreCase)) { throw 'Plugin settingsPage must be an .html file.' }
}

if (-not $NoBuild) {
    $buildScript = Join-Path $root 'build.ps1'
    if (Test-Path -LiteralPath $buildScript) {
        $resolvedSdk = if ($SdkPath) { [IO.Path]::GetFullPath($SdkPath) } else { Join-Path $coreRoot 'sdk\native' }
        Push-Location $root
        try {
            & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $buildScript -SdkPath $resolvedSdk 2>&1 | ForEach-Object { [Console]::Error.WriteLine([string]$_) }
            if ($LASTEXITCODE -ne 0) { throw "Plugin build failed with exit code $LASTEXITCODE." }
        } finally {
            Pop-Location
        }
    }
}

$selected = [System.Collections.Generic.SortedDictionary[string, string]]::new([StringComparer]::Ordinal)
function Add-RuntimeFile([string]$RelPath, [bool]$Required) {
    Assert-RelativePath $RelPath 'runtime file'
    $full = [IO.Path]::GetFullPath((Join-Path $root ($RelPath -replace '/', '\')))
    if (-not $full.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Path escapes plugin directory: $RelPath"
    }
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
        if ($Required) { throw "Missing required plugin file: $RelPath" }
        return
    }
    $item = Get-Item -LiteralPath $full -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Symbolic links are not allowed: $RelPath" }
    $selected[$RelPath] = $full
}

Add-RuntimeFile 'plugin.json' $true
Add-RuntimeFile $manifest.assembly $true
$deps = [IO.Path]::ChangeExtension($manifest.assembly, '.deps.json')
Add-RuntimeFile $deps $false
if ($selected.ContainsKey($deps)) {
    $depsJson = Get-Content -Raw -LiteralPath $selected[$deps] -Encoding UTF8 | ConvertFrom-Json
    if ($depsJson.targets) {
        foreach ($target in $depsJson.targets.PSObject.Properties) {
            foreach ($lib in $target.Value.PSObject.Properties) {
                foreach ($sectionName in @('runtime', 'native', 'runtimeTargets')) {
                    $section = $lib.Value.$sectionName
                    if (-not $section) { continue }
                    foreach ($asset in $section.PSObject.Properties) {
                        $assetRel = ($asset.Name -replace '\\', '/').TrimStart('/')
                        $assetLeaf = [IO.Path]::GetFileName($assetRel)
                        if (-not $assetLeaf -or $assetLeaf -ieq 'StreamUI.Contracts.dll') { continue }
                        $relDisk = Join-Path $root ($assetRel -replace '/', '\')
                        if (Test-Path -LiteralPath $relDisk -PathType Leaf) { Add-RuntimeFile $assetRel $false }
                        elseif (Test-Path -LiteralPath (Join-Path $root $assetLeaf) -PathType Leaf) { Add-RuntimeFile $assetLeaf $false }
                    }
                }
            }
        }
    }
}
if ($manifest.settingsPage) { Add-RuntimeFile $manifest.settingsPage $true }
if ($manifest.files) {
    foreach ($extra in $manifest.files) { Add-RuntimeFile ([string]$extra) $true }
}
foreach ($doc in @('README.md', 'LICENSE', 'LICENSE.txt')) { Add-RuntimeFile $doc $false }

$destDir = if ($OutDir) { [IO.Path]::GetFullPath($OutDir) } else { $root }
New-Item -ItemType Directory -Path $destDir -Force | Out-Null
$fileName = "$($manifest.author).$shortName.suiplugin"
$outFile = Join-Path $destDir $fileName
if (Test-Path -LiteralPath $outFile) { Remove-Item -LiteralPath $outFile -Force }

$zip = [IO.Compression.ZipFile]::Open($outFile, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($entry in $selected.GetEnumerator()) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $entry.Value, $entry.Key, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
} finally {
    $zip.Dispose()
}

$hash = (Get-FileHash -LiteralPath $outFile -Algorithm SHA256).Hash.ToLowerInvariant()
@{
    kind = 'plugin'
    id = $manifest.id
    author = $manifest.author
    name = $manifest.name
    version = $manifest.version
    file = $outFile
    fileName = $fileName
    sha256 = $hash
    entries = @($selected.Keys)
} | ConvertTo-Json -Depth 4
