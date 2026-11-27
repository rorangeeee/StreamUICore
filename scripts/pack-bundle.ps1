param(
    [Parameter(Mandatory = $true)][string]$Author,
    [Parameter(Mandatory = $true)][string]$Name,
    [Parameter(Mandatory = $true)][string]$DisplayName,
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Description = '',
    [string]$License = '',
    [Parameter(Mandatory = $true)][string[]]$Packages,
    [string[]]$Optional = @(),
    [string]$OutDir = ''
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$resolvedPackages = @($Packages | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$resolvedOptional = @($Optional | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })

$slug = '^[a-z0-9][a-z0-9-]{0,29}$'
if (-not ($Author -match $slug)) { throw "Invalid Author slug: $Author" }
if (-not ($Name -match $slug)) { throw "Invalid Name slug: $Name" }
if ([string]::IsNullOrWhiteSpace($DisplayName)) { throw 'DisplayName is required.' }
if (-not ($Version -match '^\d+\.\d+\.\d+$')) { throw "Version must be x.y.z: $Version" }
if ($resolvedPackages.Count -lt 1 -or $resolvedPackages.Count -gt 32) { throw 'Bundle must include 1 to 32 packages.' }

$optionalSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($item in $resolvedOptional) { [void]$optionalSet.Add($item) }

$pkgPattern = '^([a-z0-9][a-z0-9-]{0,29})\.([a-z0-9][a-z0-9-]{0,29})\.(suiplugin|suipreset)$'
$entries = [System.Collections.Generic.List[object]]::new()
$filesToPack = [System.Collections.Generic.List[hashtable]]::new()
$seenIds = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

foreach ($rawPath in $resolvedPackages) {
    $full = [IO.Path]::GetFullPath($rawPath)
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { throw "Package not found: $full" }
    $fileName = [IO.Path]::GetFileName($full)
    if (-not ($fileName -match $pkgPattern)) { throw "Package filename must match '<author>.<name>.(suiplugin|suipreset)': $fileName" }
    $pkgAuthor = $Matches[1]
    $pkgName = $Matches[2]
    $ext = $Matches[3]
    $pkgId = "$pkgAuthor.$pkgName"
    $kind = if ($ext -eq 'suiplugin') { 'plugin' } else { 'preset' }
    $manifestName = if ($kind -eq 'plugin') { 'plugin.json' } else { 'preset.json' }
    if (-not $seenIds.Add("$kind`:$pkgId")) { throw "Duplicate package in bundle: $fileName" }

    $child = [IO.Compression.ZipFile]::OpenRead($full)
    try {
        $entry = $child.GetEntry($manifestName)
        if (-not $entry) { throw "Package $fileName is missing $manifestName" }
        $reader = [IO.StreamReader]::new($entry.Open(), [System.Text.Encoding]::UTF8)
        try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    } finally {
        $child.Dispose()
    }

    if ($manifest.author -ne $pkgAuthor -or $manifest.id -ne $pkgId) {
        throw "Package $fileName manifest author/id does not match filename ($pkgId)."
    }
    if ([string]::IsNullOrWhiteSpace($manifest.name) -or -not ($manifest.version -match '^\d+\.\d+\.\d+$')) {
        throw "Package $fileName manifest has invalid name or version."
    }

    $sha256 = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToLowerInvariant()
    $selectedByDefault = -not ($optionalSet.Contains($fileName) -or $optionalSet.Contains($pkgId))
    $entries.Add([ordered]@{
        kind = $kind
        file = $fileName
        id = $pkgId
        name = [string]$manifest.name
        version = [string]$manifest.version
        sha256 = $sha256
        selectedByDefault = $selectedByDefault
    })
    $filesToPack.Add(@{ FileName = $fileName; FullPath = $full })
}

$packManifest = [ordered]@{
    formatVersion = 1
    id = "$Author.$Name"
    author = $Author
    name = $DisplayName
    version = $Version
    description = $Description
    license = $License
    entries = $entries
}

$destDir = if ($OutDir) { [IO.Path]::GetFullPath($OutDir) } else { [IO.Path]::GetDirectoryName($filesToPack[0].FullPath) }
New-Item -ItemType Directory -Path $destDir -Force | Out-Null
$outFileName = "$Author.$Name.suipack"
$outFile = Join-Path $destDir $outFileName
if (Test-Path -LiteralPath $outFile) { Remove-Item -LiteralPath $outFile -Force }

$zip = [IO.Compression.ZipFile]::Open($outFile, [IO.Compression.ZipArchiveMode]::Create)
try {
    $packEntry = $zip.CreateEntry('pack.json', [IO.Compression.CompressionLevel]::Optimal)
    $writer = [IO.StreamWriter]::new($packEntry.Open(), [System.Text.UTF8Encoding]::new($false))
    try { $writer.Write(($packManifest | ConvertTo-Json -Depth 6)) } finally { $writer.Dispose() }
    foreach ($item in $filesToPack) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $item.FullPath, $item.FileName, [IO.Compression.CompressionLevel]::NoCompression) | Out-Null
    }
} finally {
    $zip.Dispose()
}

$bundleHash = (Get-FileHash -LiteralPath $outFile -Algorithm SHA256).Hash.ToLowerInvariant()
@{
    kind = 'pack'
    id = "$Author.$Name"
    author = $Author
    name = $DisplayName
    version = $Version
    file = $outFile
    fileName = $outFileName
    sha256 = $bundleHash
    entries = $entries
} | ConvertTo-Json -Depth 5
