$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
. (Join-Path $root 'source\build.ps1')
$testExe = Join-Path $destination 'ForecastTests.exe'
$testSource = Join-Path $PSScriptRoot 'ForecastTests.cs'
& (Join-Path $framework 'csc.exe') /nologo /utf8output /codepage:65001 /target:exe /main:ChatGPTQuota.ForecastTests $ideasResource $reportResource $catResource $taskCenterResource $taskEditorResource /out:$testExe @references @sources $testSource
if ($LASTEXITCODE -ne 0) { throw 'ForecastTests test build failed' }
& $testExe
if ($LASTEXITCODE -ne 0) { throw 'ForecastTests tests failed' }