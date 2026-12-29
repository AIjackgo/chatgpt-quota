$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
. (Join-Path $root 'source\build.ps1')
$testExe = Join-Path $destination 'QueueOverviewTests.exe'
$testSource = Join-Path $PSScriptRoot 'QueueOverviewTests.cs'
& (Join-Path $framework 'csc.exe') /nologo /utf8output /codepage:65001 /target:exe /main:ChatGPTQuota.QueueOverviewTests $ideasResource $reportResource $catResource $taskCenterResource $taskEditorResource /out:$testExe @references @sources $testSource
if ($LASTEXITCODE -ne 0) { throw 'QueueOverviewTests test build failed' }
& $testExe
if ($LASTEXITCODE -ne 0) { throw 'QueueOverviewTests tests failed' }