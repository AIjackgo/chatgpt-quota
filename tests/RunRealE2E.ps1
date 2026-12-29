param([Parameter(Mandatory=$true)][string]$Codex, [Parameter(Mandatory=$true)][string]$BaseDirectory, [int]$TimeoutSeconds = 240)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
. (Join-Path $root 'source\build.ps1')
$testExe = Join-Path $destination 'RealE2E.exe'
$testSource = Join-Path $PSScriptRoot 'RealE2E.cs'
& (Join-Path $framework 'csc.exe') /nologo /utf8output /codepage:65001 /target:exe /main:ChatGPTQuota.RealE2E $ideasResource $reportResource $catResource $taskCenterResource $taskEditorResource /out:$testExe $references $sources $testSource
if ($LASTEXITCODE) { throw 'Real E2E harness build failed' }
& $testExe --codex $Codex --base $BaseDirectory --timeout $TimeoutSeconds
if ($LASTEXITCODE) { throw 'Real E2E verification failed' }
