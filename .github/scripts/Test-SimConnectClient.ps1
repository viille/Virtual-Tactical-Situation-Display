# Fails when the SimConnect.dll that ships with VTSD cannot reach the AAR Bridge. GitHub has no MSFS SDK, so releases contain this file.
param([string]$Path = (Join-Path $PSScriptRoot '../../src/TacticalDisplay.App/simconnect/SimConnect.dll'))
$ErrorActionPreference = 'Stop'

$text = [System.Text.Encoding]::GetEncoding('ISO-8859-1').GetString([System.IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Path).Path))
$missing = @('SimConnect_CallCommBusEvent', 'SimConnect_SubscribeToCommBusEvent') | Where-Object { -not $text.Contains("$_`0") }
if ($missing) {
    throw "src/TacticalDisplay.App/simconnect/SimConnect.dll does not have $($missing -join ' and '), so no fuel can be transferred in MSFS. " +
        "Replace it with 'SimConnect SDK/lib/SimConnect.dll' of the MSFS 2024 SDK."
}
Write-Host 'The bundled SimConnect.dll can reach the MSFS 2024 AAR Bridge.'
