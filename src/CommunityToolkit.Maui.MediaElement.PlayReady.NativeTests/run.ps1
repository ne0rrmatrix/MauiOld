<#
.SYNOPSIS
Builds and runs the tests of the media parser in CommunityToolkit.Maui.MediaElement.PlayReady's native component.

.DESCRIPTION
Needs Windows and Visual Studio 2022 or later with the C++ tools for this machine's architecture, the same tools that build the
native component. The .NET SDK's MSBuild cannot build a vcxproj, so this finds Visual Studio's with vswhere. The exit code is
the number of failed tests, or 1 when the tests could not be built.

With -FuzzSeconds it runs the parser fuzzer for that long instead. That needs x64 and Visual Studio's AddressSanitizer component
(Microsoft.VisualStudio.Component.VC.ASAN). An input that breaks the parser is saved in bin\fuzzer, and passing it as -FuzzInput
runs it again.

.EXAMPLE
pwsh src/CommunityToolkit.Maui.MediaElement.PlayReady.NativeTests/run.ps1
pwsh src/CommunityToolkit.Maui.MediaElement.PlayReady.NativeTests/run.ps1 -FuzzSeconds 60
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [int]$FuzzSeconds = 0,

    [string]$FuzzInput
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

if ($FuzzSeconds -gt 0 -or $FuzzInput) {
    if ($platform -ne 'x64') {
        Write-Error 'The PlayReady parser fuzzer runs on x64 only.'
    }

    $fuzzerProject = Join-Path $PSScriptRoot 'CommunityToolkit.Maui.MediaElement.PlayReady.ParserFuzzer.vcxproj'
    & $msbuild $fuzzerProject /p:Configuration=Release /p:Platform=x64 /v:minimal /nologo
    if ($LASTEXITCODE -ne 0) {
        Write-Host "The PlayReady parser fuzzer could not be built (MSBuild exit code $LASTEXITCODE)."
        exit 1
    }

    # The AddressSanitizer runtime is next to the compiler, not on the PATH
    $visualStudio = & $vswhere -latest -prerelease -requires $toolsComponent -property installationPath | Select-Object -First 1
    $sanitizerRuntime = Get-ChildItem (Join-Path $visualStudio 'VC\Tools\MSVC\*\bin\Hostx64\x64\clang_rt.asan_dynamic-x86_64.dll') |
        Sort-Object { [version]$_.VersionInfo.FileVersionRaw } | Select-Object -Last 1
    if (-not $sanitizerRuntime) {
        Write-Error 'The PlayReady parser fuzzer needs the AddressSanitizer component of Visual Studio (Microsoft.VisualStudio.Component.VC.ASAN).'
    }

    $env:PATH = "$($sanitizerRuntime.DirectoryName);$env:PATH"
    $fuzzer = Join-Path $PSScriptRoot 'bin\x64\Release\CommunityToolkit.Maui.MediaElement.PlayReady.ParserFuzzer.exe'
    if ($FuzzInput) {
        & $fuzzer $FuzzInput
        exit $LASTEXITCODE
    }

    $output = Join-Path $PSScriptRoot 'bin\fuzzer'
    $corpus = Join-Path $output 'corpus'
    New-Item -ItemType Directory -Force $corpus | Out-Null
    $env:CTM_FUZZ_CORPUS = $corpus

    # close_fd_mask=2 mutes the parser's own log, which would take most of the time; libFuzzer still reports
    & $fuzzer $corpus "-max_total_time=$FuzzSeconds" -max_len=4096 -rss_limit_mb=2048 -malloc_limit_mb=1024 -timeout=10 -close_fd_mask=2 -print_final_stats=1 "-artifact_prefix=$output\"
    exit $LASTEXITCODE
}

$project = Join-Path $PSScriptRoot 'CommunityToolkit.Maui.MediaElement.PlayReady.NativeTests.vcxproj'
& $msbuild $project /p:Configuration=$Configuration /p:Platform=$platform /v:minimal /nologo
if ($LASTEXITCODE -ne 0) {
    Write-Host "The PlayReady native tests could not be built (MSBuild exit code $LASTEXITCODE)."
    exit 1
}

& (Join-Path $PSScriptRoot "bin\$platform\$Configuration\CommunityToolkit.Maui.MediaElement.PlayReady.NativeTests.exe")
exit $LASTEXITCODE
