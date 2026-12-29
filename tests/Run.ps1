param([string[]]$Preview)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
. (Join-Path $root 'source\build.ps1')
$testExe = Join-Path $destination 'IdeasTests.exe'
$testSource = Join-Path $root 'tests\IdeasTests.cs'
& (Join-Path $framework 'csc.exe') /nologo /utf8output /codepage:65001 /target:exe /main:ChatGPTQuota.IdeasTests $ideasResource $reportResource $catResource $taskCenterResource $taskEditorResource /out:$testExe @references @sources $testSource
if ($LASTEXITCODE) { throw 'Test build failed' }
if ($Preview) { & $testExe @Preview } else { & $testExe }
if ($LASTEXITCODE) { throw 'Test failed' }

