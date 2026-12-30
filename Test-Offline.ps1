# Offline only: use the local game reference assemblies. No ADB, device probes or game launch.
[CmdletBinding()]
param([string]$GameLibDir = (Join-Path $PSScriptRoot 'lib'))
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Sts2CharacterIsolation.csproj'
$regression = Join-Path $PSScriptRoot 'tests/P1Regression/P1Regression.csproj'
if (!(Test-Path $regression)) { throw 'Missing P1Regression project.' }
$lib = (Resolve-Path -LiteralPath $GameLibDir).Path
$stage = Join-Path $PSScriptRoot ('obj/offline-' + [guid]::NewGuid().ToString('N'))
$bin = Join-Path $stage 'bin/Release/netcoreapp9.0'
$tests = 'CrossColor','Chapters','Hooks','NewIds','Policy','RunControls'
& dotnet build $project -c Release --nologo "-p:GameLibDir=$lib" "-p:BaseOutputPath=$stage/bin/" "-p:BaseIntermediateOutputPath=$stage/obj/"
if ($LASTEXITCODE) { throw 'Offline Release build failed' }
& dotnet run --project $regression -c Release "-p:ModBuildDir=$bin"
if ($LASTEXITCODE) { throw 'Offline regression failed' }
foreach ($test in ($tests + 'RunIsolation')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "Test-$test.ps1") -Destination $stage
}
foreach ($test in $tests) {
    & pwsh -NoProfile -File (Join-Path $stage "Test-$test.ps1")
    if ($LASTEXITCODE) { throw "Test-$test failed" }
}
"PASS offline regression and $($tests.Count) checks. Local build: $bin"
