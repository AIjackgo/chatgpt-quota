param([string[]]$Preview)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
. (Join-Path $root 'source\build.ps1')
$testExe = Join-Path $destination 'QueueTests.exe'
$testSource = Join-Path $root 'tests\QueueTests.cs'
& (Join-Path $framework 'csc.exe') /nologo /utf8output /codepage:65001 /target:exe /main:ChatGPTQuota.QueueTests $ideasResource $reportResource $catResource $taskCenterResource $taskEditorResource /out:$testExe @references @sources $testSource
if ($LASTEXITCODE) { throw 'Queue test build failed' }
if ($Preview) { & $testExe @Preview } else { & $testExe }
if ($LASTEXITCODE) { throw 'Queue test failed' }
