$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
. (Join-Path $root 'source\build.ps1')
$testExe = Join-Path $destination 'TaskWindowRenderTests.exe'
$testSource = Join-Path $PSScriptRoot 'TaskWindowRenderTests.cs'
& (Join-Path $framework 'csc.exe') /nologo /utf8output /codepage:65001 /target:exe /main:ChatGPTQuota.TaskWindowRenderTests $ideasResource $reportResource $catResource $taskCenterResource $taskEditorResource /out:$testExe @references @sources $testSource
if ($LASTEXITCODE -ne 0) { throw 'Experience test build failed' }
$shots = Join-Path $destination "experience"
New-Item -ItemType Directory -Force -Path $shots | Out-Null
& $testExe $shots
if ($LASTEXITCODE -ne 0) { throw 'Task window render tests failed' }