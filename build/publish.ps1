# Builds portable Lurkout: one folder, and a zip of it, that runs on any 64-bit Windows 10 or 11
# PC without installing anything first (.NET is packed inside Lurkout.exe).
#
#   powershell -ExecutionPolicy Bypass -File build\publish.ps1
#
# Result, in dist\:
#   Lurkout\Lurkout.exe              the app
#   Lurkout\tools\PresentMon.exe     Intel's frame counter (and its licence)
#   Lurkout\integrations\            the Claude add-on, installed from Lurkout's Setup card
#   Lurkout\README.md, THIRD-PARTY-NOTICES.md
#   Lurkout-<version>-win-x64.zip    the same folder, zipped
#
# -Dist <folder> puts the result somewhere else, e.g. while dist\Lurkout is open and running.
param([string]$Dist)
$ErrorActionPreference = 'Stop'

$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$project = Join-Path $root 'src\Lurkout\Lurkout.csproj'
$dist = if ($Dist) { $Dist } else { Join-Path $root 'dist' }
$folder = Join-Path $dist 'Lurkout'
$version = ([regex]'<Version>([^<]+)</Version>').Match((Get-Content $project -Raw)).Groups[1].Value
if (-not $version) { throw 'No <Version> in Lurkout.csproj.' }

if (Test-Path $folder) { Remove-Item $folder -Recurse -Force }

# Self-contained: .NET travels with the app. Single file: one Lurkout.exe; WPF's few native parts
# unpack themselves to a cache folder on first start. Ready-to-run: compiled ahead of time, so it
# starts fast and spends no CPU compiling itself while you play.
dotnet publish $project -c Release -r win-x64 --self-contained true -nologo `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:PublishReadyToRun=true `
    -p:DebugType=none `
    -o $folder
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

Copy-Item (Join-Path $root 'README.md'), (Join-Path $root 'THIRD-PARTY-NOTICES.md') $folder
if (Test-Path (Join-Path $root 'LICENSE')) { Copy-Item (Join-Path $root 'LICENSE') $folder }

$zip = Join-Path $dist "Lurkout-$version-win-x64.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
# Windows' own tar, not Compress-Archive: in Windows PowerShell that writes folder names with
# backslashes, which unzip tools other than Explorer read as odd file names.
tar.exe -a -c -f $zip -C $dist Lurkout
if ($LASTEXITCODE -ne 0) { throw 'Zipping failed.' }

Get-ChildItem $folder -Recurse -File -Force | ForEach-Object {
    '{0,10:N0} KB  {1}' -f ($_.Length / 1KB), $_.FullName.Substring($folder.Length + 1)
}
'{0,10:N0} KB  {1}' -f ((Get-Item $zip).Length / 1KB), (Split-Path $zip -Leaf)
