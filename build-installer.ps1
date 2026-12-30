# Builds dist\DriveShare-<version>-x64.msi.
# Needs only the .NET 10 SDK; the WiX toolset is fetched from NuGet by the installer project.
param([string]$Version = '1.0.0')
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$app = Join-Path $root 'installer\app'
$dist = Join-Path $root 'dist'

# Self-contained single file, so the installed app does not need a .NET runtime on the PC.
dotnet publish (Join-Path $root 'DriveShare.csproj') -c Release -o $app -nologo -v q `
    -p:Version=$Version -p:SelfContained=true -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none
if ($LASTEXITCODE -ne 0) { throw 'Publishing the app failed.' }

dotnet build (Join-Path $root 'installer\DriveShare.Installer.wixproj') -c Release -o $dist -nologo -v q `
    -p:AppDir=$app -p:ProductVersion=$Version
if ($LASTEXITCODE -ne 0) { throw 'Building the installer failed.' }

Get-ChildItem $dist -Filter *.msi | ForEach-Object { '{0}  ({1:N1} MB)' -f $_.FullName, ($_.Length / 1MB) }
