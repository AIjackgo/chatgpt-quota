$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
. (Join-Path $root 'source\build.ps1')
$testExe = Join-Path $destination 'QuotaNoticeTests.exe'
$testSource = Join-Path $PSScriptRoot 'QuotaNoticeTests.cs'
& (Join-Path $framework 'csc.exe') /nologo /utf8output /codepage:65001 /target:exe /main:ChatGPTQuota.QuotaNoticeTests $ideasResource $reportResource $catResource $taskCenterResource $taskEditorResource /out:$testExe @references @sources $testSource
if ($LASTEXITCODE) { throw 'Reminder test build failed' }
& $testExe
if ($LASTEXITCODE) { throw 'Reminder test failed' }