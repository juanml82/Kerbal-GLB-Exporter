# Copia el mod compilado a la instalacion de KSP.
# Uso: powershell -ExecutionPolicy Bypass -File deploy.ps1
$ErrorActionPreference = "Stop"

function Clean($p) { return ($p -replace '\s+$', '') }

$repo = $PSScriptRoot
$dll  = Join-Path $repo "Kerbal-Glb-Exporter\bin\Release\KerbalGlbExporter.dll"

# KSPDIR puede venir del registro o del entorno; se recortan espacios al final
$ksp = $null
try { $ksp = Clean ((Get-Item "HKCU:\Environment").GetValue("KSPDIR")) } catch {}
if (-not $ksp) { $ksp = Clean $env:KSPDIR }
if (-not $ksp) { throw "KSPDIR no esta definida." }
$ksp = $ksp.TrimEnd('\')

if (-not (Test-Path -LiteralPath $dll)) { throw "No existe $dll - compila el proyecto primero." }
if (-not (Test-Path -LiteralPath $ksp)) { throw "No existe la carpeta de KSP: $ksp" }

$dst = Join-Path $ksp "GameData\Kerbal-Glb-Exporter"
$plug = Join-Path $dst "Plugins"
New-Item -ItemType Directory $plug -Force | Out-Null

Copy-Item -LiteralPath $dll -Destination (Join-Path $plug "KerbalGlbExporter.dll") -Force
Write-Host "DLL copiada a:" (Join-Path $plug "KerbalGlbExporter.dll")

# Copia iconos, changelog y patches si existen en el repo
foreach ($sub in @("PluginData\Icons", "MMPatches")) {
    $src = Join-Path $repo "GameData\Kerbal-Glb-Exporter\$sub"
    if (Test-Path -LiteralPath $src) {
        $target = Join-Path $dst $sub
        New-Item -ItemType Directory $target -Force | Out-Null
        Copy-Item -LiteralPath $src -Destination $target -Recurse -Force
    }
}
foreach ($f in @("README.md", "LICENSE.md", "Changelog.cfg")) {
    $src = Join-Path $repo "GameData\Kerbal-Glb-Exporter\$f"
    if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination $dst -Force }
}

Write-Host "Listo. KSP puede arrancar."