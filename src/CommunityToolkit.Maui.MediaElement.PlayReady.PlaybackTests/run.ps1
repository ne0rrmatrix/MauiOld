<#
.SYNOPSIS
Builds and runs the PlayReady playback tests: the public PlayReady test vectors of Axinom, Microsoft and EZDRM played by the native player
of CommunityToolkit.Maui.MediaElement.PlayReady.

.DESCRIPTION
Needs Windows 10 version 2004 or later with Media Foundation (on Windows Server: Install-WindowsFeature Server-Media-Foundation),
the .NET MAUI workload, Visual Studio 2022 or later with the C++ tools that build the native component, and access to the
servers of Axinom, Microsoft, EZDRM and the DASH Industry Forum. The tests of a server that cannot be reached are skipped with a warning and do not fail the script.

Each scenario runs in its own process and is stopped after 4 minutes. To see a test fail without a fix, set
CTM_PLAYREADY_NATIVE_DLL to a native DLL built before the fix, but with the same CtmPlayReadyOpenDesc.

.PARAMETER Scenarios
The scenarios to run, or all of them. 'list' prints them.

.EXAMPLE
pwsh src/CommunityToolkit.Maui.MediaElement.PlayReady.PlaybackTests/run.ps1
pwsh src/CommunityToolkit.Maui.MediaElement.PlayReady.PlaybackTests/run.ps1 -Scenarios stop,race
#>
[CmdletBinding()]
param(
    [string[]]$Scenarios = @('all'),

    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

# pwsh -File passes "-Scenarios stop,race" as one string, which PowerShell itself would have split
$Scenarios = @($Scenarios | ForEach-Object { $_ -split ',' } | Where-Object { $_ })

$project = Join-Path $PSScriptRoot 'CommunityToolkit.Maui.MediaElement.PlayReady.PlaybackTests.csproj'
dotnet build $project -c $Configuration -v:minimal -nologo
if ($LASTEXITCODE -ne 0) {
    Write-Host "The PlayReady playback tests could not be built (exit code $LASTEXITCODE)."
    exit 1
}

$runtime = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'win-arm64' } else { 'win-x64' }
$exe = Get-ChildItem (Join-Path $PSScriptRoot "bin\$Configuration") -Recurse -Filter 'CommunityToolkit.Maui.MediaElement.PlayReady.PlaybackTests.exe' |
    Where-Object { $_.DirectoryName -like "*\$runtime" } |
    Select-Object -First 1
if (-not $exe) {
    Write-Host "The PlayReady playback tests were built, but no executable for $runtime was found under bin\$Configuration."
    exit 1
}

& $exe.FullName @Scenarios
exit $LASTEXITCODE
