$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
. (Join-Path $root 'source\build.ps1')
$testExe = Join-Path $destination 'PetWalkTests.exe'
$testSource = Join-Path $PSScriptRoot 'PetWalkTests.cs'
& (Join-Path $framework 'csc.exe') /nologo /utf8output /codepage:65001 /target:exe /main:ChatGPTQuota.PetWalkTests /out:$testExe @references @sources $testSource
if ($LASTEXITCODE) { throw 'Pet walk test build failed' }
& $testExe
if ($LASTEXITCODE) { throw 'Pet walk tests failed' }
