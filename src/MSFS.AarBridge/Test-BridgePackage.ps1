# Fails when the bridge package that ships with VTSD was not built from the current bridge source.
$ErrorActionPreference = 'Stop'

$bridgeRoot = $PSScriptRoot
$resources = Join-Path $bridgeRoot '../TacticalDisplay.App/Resources/MSFS'
$package = Join-Path $resources 'vtsd-aar-bridge'
$archivePath = Join-Path $resources 'vtsd-aar-bridge.zip'
$wasmPath = 'modules/vtsd_aar_bridge.wasm'
$problems = [System.Collections.Generic.List[string]]::new()

$source = Get-Content -LiteralPath (Join-Path $bridgeRoot 'Source/main.cpp') -Raw
if ($source -notmatch 'kBridgeVersion\[\]\s*=\s*"([^"]+)"') { throw 'kBridgeVersion was not found in Source/main.cpp.' }
$expected = $Matches[1]

function Test-Version([string]$Name, [string]$Actual) {
    if ($Actual -cne $expected) { $problems.Add("$Name has version '$Actual'.") }
}

Test-Version 'Package/manifest.json' (Get-Content -LiteralPath (Join-Path $bridgeRoot 'Package/manifest.json') -Raw | ConvertFrom-Json).package_version

foreach ($file in @((Join-Path $package 'manifest.json'), (Join-Path $package 'layout.json'), (Join-Path $package $wasmPath), $archivePath)) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "The built bridge package is incomplete: '$file' is missing. Run Build-MsfsAarBridge.ps1." }
}
Test-Version 'The built package' (Get-Content -LiteralPath (Join-Path $package 'manifest.json') -Raw | ConvertFrom-Json).package_version

# The module reports this string to VTSD, so it shows that the module itself was rebuilt and not only its manifest.
$wasmText = [System.Text.Encoding]::GetEncoding('ISO-8859-1').GetString([System.IO.File]::ReadAllBytes((Join-Path $package $wasmPath)))
if ($wasmText -cnotmatch "(?<![0-9.])$([regex]::Escape($expected))(?![0-9.])") { $problems.Add("The built module does not contain version '$expected'.") }

# Without this export MSFS never calls the module per frame, and a fuel operation would start but never flow.
if ($wasmText -cnotmatch 'module_post_sim_systems_update') { $problems.Add('The built module does not export module_post_sim_systems_update.') }

# VTSD installs the bridge from the archive, so check that too. Only the module is compared byte for byte,
# because Git changes the line endings of the JSON files in the folder.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $archivePath).Path)
try {
    $manifestEntry = $archive.Entries | Where-Object { $_.FullName -eq 'manifest.json' }
    if (-not $manifestEntry) { throw 'The bridge archive does not contain manifest.json.' }
    $reader = [System.IO.StreamReader]::new($manifestEntry.Open())
    try { Test-Version 'The embedded archive' ($reader.ReadToEnd() | ConvertFrom-Json).package_version } finally { $reader.Dispose() }

    $moduleEntry = $archive.Entries | Where-Object { $_.FullName.Replace('\', '/') -eq $wasmPath }
    if (-not $moduleEntry) { throw "The bridge archive does not contain $wasmPath." }
    $stream = $moduleEntry.Open()
    try { $archiveHash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash } finally { $stream.Dispose() }
    if ($archiveHash -ne (Get-FileHash -LiteralPath (Join-Path $package $wasmPath) -Algorithm SHA256).Hash) {
        $problems.Add('The module in the embedded archive differs from the one in the package folder.')
    }
}
finally { $archive.Dispose() }

if ($problems.Count -gt 0) {
    throw "The MSFS AAR Bridge source is version $expected, but the package that ships with VTSD does not match it. " +
        "$($problems -join ' ') Run src/MSFS.AarBridge/Build-MsfsAarBridge.ps1 on a computer with the MSFS 2024 SDK and commit the result."
}
Write-Host "The MSFS AAR Bridge package matches the source, version $expected."
