param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'bin'))
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (!(Test-Path -LiteralPath (Join-Path $framework 'csc.exe'))) {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
}
$references = @(
    'System.dll', 'System.Core.dll', 'System.Web.Extensions.dll', 'System.Windows.Forms.dll',
    'System.Drawing.dll', 'WPF\WindowsBase.dll', 'WPF\PresentationCore.dll',
    'WPF\PresentationFramework.dll', 'WPF\UIAutomationTypes.dll', 'WPF\UIAutomationProvider.dll',
    'System.Xaml.dll', 'Microsoft.CSharp.dll'
) | ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$destination = (New-Item -Force -ItemType Directory -Path $OutputDirectory).FullName
$ideasResource = '/resource:' + (Join-Path $PSScriptRoot 'Ideas.xaml') + ',ChatGPTQuota.Ideas.xaml'
$reportResource = '/resource:' + (Join-Path $PSScriptRoot 'Report.html') + ',ChatGPTQuota.Report.html'
$catResource = '/resource:' + (Join-Path $PSScriptRoot 'Assets\OrangeCat.glb') + ',ChatGPTQuota.OrangeCat.glb'
$taskCenterResource = '/resource:' + (Join-Path $PSScriptRoot 'TaskCenter.xaml') + ',ChatGPTQuota.TaskCenter.xaml'
$taskEditorResource = '/resource:' + (Join-Path $PSScriptRoot 'TaskEditor.xaml') + ',ChatGPTQuota.TaskEditor.xaml'
$sources = 'TaskModels.cs', 'QueueStore.cs', 'ThreadClient.cs', 'QueueEngine.cs', 'Codex.cs', 'CodexInstallations.cs', 'History.cs', 'Report.cs', 'RunReport.cs', 'Program.cs', 'Companion.cs', 'Ideas.cs', 'PetScene.cs', 'PetDance.cs', 'PetModel.cs',
    'TaskCenter.cs', 'WidgetQueue.cs', 'ReminderCenter.cs', 'QuotaForecast.cs', 'MuxConfig.cs', 'MuxGateway.cs', 'MuxCli.cs', 'MuxWidget.cs', 'MuxWindow.cs' |
    ForEach-Object { Join-Path $PSScriptRoot $_ }
& (Join-Path $framework 'csc.exe') /nologo /utf8output /codepage:65001 /target:winexe /optimize+ /platform:anycpu /win32manifest:"$PSScriptRoot\Widget.manifest" /win32icon:"$PSScriptRoot\Widget.ico" $ideasResource $reportResource $catResource $taskCenterResource $taskEditorResource /out:"$destination\ChatGPTQuota.exe" @references @sources
if ($LASTEXITCODE -ne 0) { throw 'The C# compiler could not build ChatGPTQuota.exe.' }


