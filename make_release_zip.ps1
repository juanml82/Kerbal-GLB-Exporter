# Builds the release zip for SpaceDock/GitHub releases.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File make_release_zip.ps1
#
# Prerequisite: the project must have been built in Release (the DLL is read from the
# KSP GameData folder, which deploy.ps1 keeps up to date).
#
# Output: release\Kerbal-Glb-Exporter-<version>.zip  (contains a GameData folder)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$version = (Get-Content (Join-Path $root 'Kerbal-Glb-Exporter.version') -Raw | ConvertFrom-Json).VERSION
$ver = "$($version.MAJOR).$($version.MINOR).$($version.PATCH)"
if ($version.BUILD -ne 0) { $ver += ".$($version.BUILD)" }

$kspGameData = 'D:\SteamLibrary\steamapps\common\Kerbal Space Program\GameData\Kerbal-Glb-Exporter'
$dll = Join-Path $kspGameData 'Plugins\KerbalGlbExporter.dll'
if (-not (Test-Path $dll)) { throw "DLL not found at $dll - build and deploy first." }

$mod = $version.NAME  # Kerbal-Glb-Exporter
$stage = Join-Path $env:TEMP "kge_release_$ver"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
$dest = Join-Path $stage "GameData\$mod"
New-Item -ItemType Directory -Path $dest, "$dest\Plugins", "$dest\PluginData\Icons", "$dest\MMPatches" -Force | Out-Null

Copy-Item $dll "$dest\Plugins\"
Copy-Item (Join-Path $kspGameData 'LICENSE.md') $dest
Copy-Item (Join-Path $root 'Changelog.cfg') $dest
Copy-Item (Join-Path $root 'Kerbal-Glb-Exporter.version') $dest
Copy-Item (Join-Path $kspGameData 'PluginData\Icons\*.*') "$dest\PluginData\Icons\"
Copy-Item (Join-Path $kspGameData 'MMPatches\*.*') "$dest\MMPatches\"

$releaseDir = Join-Path $root 'release'
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
$zip = Join-Path $releaseDir "Kerbal-Glb-Exporter-$ver.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }

Compress-Archive -Path (Join-Path $stage 'GameData') -DestinationPath $zip
Remove-Item $stage -Recurse -Force
Write-Host "Release zip: $zip"