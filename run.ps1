<#
.SYNOPSIS
Runs GolfzonExport against the local Golfzon Vision 2 NX install, building it first if needed.

.DESCRIPTION
Same wrapper shape as Tools/DrgExport/run.ps1. The .NET 10 SDK on this machine lives at
C:\Users\Administrator\.dotnet rather than the default C:\Program Files\dotnet, so the generated
apphost cannot locate the runtime on its own; this script sets DOTNET_ROOT and launches the
assembly through the dotnet host instead.

CUE4PARSE_SKIP_NATIVE is required because CUE4Parse-Natives needs a C++ toolchain (CMake +
compiler) that is not installed here. The natives only provide ACL animation decompression and
Oodle, neither of which these paks use.

Unlike the DRG paks, every Golfzon pak has an AES-encrypted index under the default all-zero key
GUID, so an --aes key is always required. $DefaultAes below supplies it automatically.

The game is Unreal Engine 5.3.2 (string in U1Project-Win64-Shipping.exe) and cooks every package
with unversioned properties, so a .usmap is also mandatory. No mappings ship with the game, and no
single file is cached and reused as a default any more - every run brute-forces the whole usmaps/
archive (TheNaeem/Unreal-Mappings-Archive, 200+ files) against a handful of mesh packages and keeps
whichever one actually deserializes this build's USkeletalMesh schema (verify with `--list --verbose`
and check bones=68 on SK_Mannequin). This costs a few seconds per run instead of an instant cached
hit, but guarantees a game patch that changes the schema can never silently keep using a stale
mapping.

.EXAMPLE
./run.ps1 --list --filter "**/Character/**/SK_*.uasset"

.EXAMPLE
./run.ps1 --out .\out --format glb --limit 1 --filter "**/SK_Player*.uasset"
#>

[CmdletBinding()]
param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$ExporterArgs
)

$ErrorActionPreference = 'Stop'

$DotnetRoot = 'C:\Users\Administrator\.dotnet'
$Dotnet = Join-Path $DotnetRoot 'dotnet.exe'
$ProjectDir = $PSScriptRoot
$Project = Join-Path $ProjectDir 'GolfzonExport.csproj'
$Assembly = Join-Path $ProjectDir 'bin\Release\net10.0-windows\GolfzonExport.dll'

$DefaultPaks = 'C:\Users\Administrator\Documents\unreal\GolfzonVision2NX\U1Project\Content\Paks'
$DefaultAes = '0x6ED858B7D55A667A2A0A67DA893BFB53894E6B0426DBF77915DF81F3EE11FB72'
$DefaultGame = 'GAME_UE5_3'
$MappingsDir = Join-Path $PSScriptRoot 'app\usmaps'

if (-not (Test-Path $Dotnet)) {
    throw "dotnet host not found at $Dotnet. Install the .NET 10 SDK or edit `$DotnetRoot in this script."
}

$env:DOTNET_ROOT = $DotnetRoot
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

# Rebuild when the assembly is missing or any source file is newer than it.
$needsBuild = -not (Test-Path $Assembly)
if (-not $needsBuild) {
    $built = (Get-Item $Assembly).LastWriteTimeUtc
    $newest = Get-ChildItem $ProjectDir -Filter *.cs -File |
        Sort-Object LastWriteTimeUtc -Descending |
        Select-Object -First 1
    if ($newest -and $newest.LastWriteTimeUtc -gt $built) { $needsBuild = $true }
}

if ($needsBuild) {
    Write-Host 'building GolfzonExport...' -ForegroundColor Cyan
    & $Dotnet build $Project -c Release --nologo -p:CUE4PARSE_SKIP_NATIVE=true -v minimal
    if ($LASTEXITCODE -ne 0) { throw "build failed with exit code $LASTEXITCODE" }
}

$finalArgs = @($ExporterArgs)
if ($finalArgs -notcontains '--paks') { $finalArgs = @('--paks', $DefaultPaks) + $finalArgs }
if ($finalArgs -notcontains '--aes')  { $finalArgs = @('--aes', $DefaultAes) + $finalArgs }
if ($finalArgs -notcontains '--game') { $finalArgs = @('--game', $DefaultGame) + $finalArgs }
if (($finalArgs -notcontains '--mappings') -and ($finalArgs -notcontains '--mappings-dir') -and (Test-Path $MappingsDir)) {
    # No default --mappings any more: every run brute-forces usmaps/ from scratch and nothing caches
    # a winner back to disk, so a game patch that breaks the schema can't silently keep working.
    $finalArgs = @('--mappings-dir', $MappingsDir) + $finalArgs
}

& $Dotnet $Assembly @finalArgs
exit $LASTEXITCODE
