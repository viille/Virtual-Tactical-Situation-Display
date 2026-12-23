# Stops a release that has no notes for users or no technical changelog section.
param([Parameter(Mandatory)][string]$Version)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot/../.."
$notes = Join-Path $root "docs/release-notes/$Version.md"
if (-not (Test-Path -LiteralPath $notes) -or [string]::IsNullOrWhiteSpace((Get-Content -LiteralPath $notes -Raw))) {
    throw "docs/release-notes/$Version.md is missing or empty. Write what changes for the users, then create the tag again."
}
if ((Get-Content -LiteralPath (Join-Path $root 'CHANGELOG.md') -Raw) -notmatch "(?m)^## $([regex]::Escape($Version))\s") {
    throw "CHANGELOG.md has no section for $Version. List the technical changes, then create the tag again."
}
Write-Host "Release notes and changelog found for $Version."
