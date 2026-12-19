<#
.SYNOPSIS
Builds and runs the tests of the media parser in CommunityToolkit.Maui.MediaElement.PlayReady's native component.

.DESCRIPTION
Needs Windows and Visual Studio 2022 or later with the C++ tools for this machine's architecture, the same tools that build the
native component. The .NET SDK's MSBuild cannot build a vcxproj, so this finds Visual Studio's with vswhere. The exit code is
the number of failed tests, or 1 when the tests could not be built.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

$platform = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'ARM64' } else { 'x64' }
$toolsComponent = if ($platform -eq 'ARM64') { 'Microsoft.VisualStudio.Component.VC.Tools.ARM64' } else { 'Microsoft.VisualStudio.Component.VC.Tools.x86.x64' }
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path $vswhere)) {
    Write-Error "vswhere was not found: the PlayReady native tests need Visual Studio 2022 or later with $toolsComponent."
}

$msbuild = & $vswhere -latest -prerelease -requires $toolsComponent -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) {
    Write-Error "No Visual Studio with $toolsComponent was found: the PlayReady native tests need its C++ tools."
}

$project = Join-Path $PSScriptRoot 'CommunityToolkit.Maui.MediaElement.PlayReady.NativeTests.vcxproj'
& $msbuild $project /p:Configuration=$Configuration /p:Platform=$platform /v:minimal /nologo
if ($LASTEXITCODE -ne 0) {
    Write-Host "The PlayReady native tests could not be built (MSBuild exit code $LASTEXITCODE)."
    exit 1
}

& (Join-Path $PSScriptRoot "bin\$platform\$Configuration\CommunityToolkit.Maui.MediaElement.PlayReady.NativeTests.exe")
exit $LASTEXITCODE
