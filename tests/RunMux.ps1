param([string]$OutputDirectory = (Join-Path (Split-Path $PSScriptRoot) 'source\bin'))
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
. (Join-Path $root 'source\build.ps1') -OutputDirectory $OutputDirectory
$testExe = Join-Path $destination 'MuxConfigTests.exe'
$testSource = Join-Path $PSScriptRoot 'MuxConfigTests.cs'
& (Join-Path $framework 'csc.exe') /nologo /utf8output /codepage:65001 /target:exe /main:ChatGPTQuota.MuxConfigTests $ideasResource $reportResource $catResource $taskCenterResource $taskEditorResource /out:$testExe @references @sources $testSource
if ($LASTEXITCODE -ne 0) { throw 'Mux config test build failed' }
& $testExe
if ($LASTEXITCODE -ne 0) { throw 'Mux config tests failed' }
