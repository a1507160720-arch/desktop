param(
    [string]$OutputPath,
    [switch]$Regression,
    [switch]$Design
)

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$references = @('System.Security.dll', 'System.Management.dll', 'System.Xaml.dll', 'System.Web.Extensions.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll', 'WPF/WindowsBase.dll', 'WPF/PresentationCore.dll', 'WPF/PresentationFramework.dll', 'WPF/UIAutomationTypes.dll', 'WPF/UIAutomationClient.dll')
foreach ($file in @('csc.exe') + $references) {
    if (-not (Test-Path -LiteralPath (Join-Path $framework $file))) {
        throw "Missing Windows .NET Framework tool or assembly: $file"
    }
}
if (!$OutputPath) {
    $OutputPath = Join-Path $PSScriptRoot $(if ($Regression) { "Regression.exe" } else { "DailyWorkDesk.exe" })
}
$output = [IO.Path]::GetFullPath($OutputPath)
if ($Regression -and [IO.Path]::GetFileName($output) -ieq 'DailyWorkDesk.exe') {
    throw 'The regression runner and the application must have separate output paths.'
}
$isDesign = $Design -or $output.EndsWith('-Design.exe', [StringComparison]::OrdinalIgnoreCase)
$iconName = if ($isDesign) { 'DailyWorkDesk-Design.ico' } else { 'DailyWorkDesk.ico' }
$icon = Join-Path $PSScriptRoot "assets/$iconName"
$testIcon = Join-Path $PSScriptRoot 'assets/DailyWorkDesk-Design.ico'
foreach ($asset in @($icon, $testIcon) | Select-Object -Unique) {
    if (-not (Test-Path -LiteralPath $asset -PathType Leaf)) { throw "Missing app icon: $asset" }
}
$arguments = @('/nologo', '/target:winexe', '/platform:x64', '/langversion:5', '/codepage:65001', '/optimize+', '/warn:4', "/out:$output", "/win32icon:$icon", "/resource:$testIcon,DailyWorkDesk.TestIcon.ico", ("/resource:" + (Join-Path $PSScriptRoot "ConversationWebReader.py") + ",DailyWorkDesk.ConversationWebReader.py"))
$arguments += $references | ForEach-Object { '/r:' + (Join-Path $framework $_) }
$arguments += "/resource:$(Join-Path $PSScriptRoot 'WorkbenchChrome.xaml'),DailyWorkDesk.WorkbenchChrome.xaml"
$arguments += "/resource:$(Join-Path $PSScriptRoot 'GeminiBackgroundRendering.cjs'),DailyWorkDesk.GeminiBackgroundRendering.cjs"
$arguments += @('Models.cs', 'WorkLink.cs', 'WorkStore.cs', 'DispatchQueue.cs', 'DispatchQueue.Dot.cs', 'DispatchQueue.DotSummary.cs', 'DotWorkbench.cs', 'Coordination.cs', 'Coordination.WorkSetup.cs', 'AppServices.cs', 'MainWindow.cs', 'MainWindow.Views.cs', 'MainWindow.Editor.cs', 'MainWindow.Milestones.cs', 'MainWindow.Process.cs', 'MainWindow.Preview.cs', 'MainWindow.Requests.cs', 'MainWindow.RequestFilters.cs', 'MainWindow.Composer.cs', 'MainWindow.Followup.cs', 'MainWindow.Coordination.cs', 'Program.cs', 'FeedbackDiagram.cs', 'SharedConversation.cs', 'ConversationWorker.cs', 'ConversationViewport.cs', 'MainWindow.SharedConversation.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('WebRelay.cs', 'GeminiBinding.cs', 'WorkBindings.cs', 'CodexDirectDelivery.cs', 'MainWindow.Mentions.cs', 'MainWindow.Attachments.cs', 'MainWindow.Results.cs', 'MainWindow.FileHistory.cs', 'MainWindow.FilePicker.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('ReplyMarkdown.cs', 'WorkPins.cs', 'GeminiTabLease.cs', 'CodexDesktopSteer.cs', 'WorkReadReceipts.cs', 'SharedConversation.Delegations.cs', 'Coordination.Subtasks.cs', 'MainWindow.Subtasks.cs', 'CodexArtifacts.cs', 'DotDocuments.cs', 'MainWindow.DocumentNodes.cs', 'MainWindow.DocumentText.cs', 'ArtifactTitle.cs', 'MainWindow.ArtifactTitle.cs', 'SharedConversation.GeminiFirst.cs', 'SharedConversation.GeminiDispatch.cs', 'SharedConversation.GeminiUploads.cs', 'SharedConversation.GeminiLocalFiles.cs', 'SidecarTransmissionReview.cs', 'MainWindow.GeminiFirst.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('MainWindow.StageHistory.cs', 'MainWindow.StageReturns.cs', 'CodexSubagentActivity.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += Join-Path $PSScriptRoot 'WorkStatusReview.cs'
$arguments += @('MainWindow.AssistantChat.cs', 'MainWindow.DotChat.cs', 'DotSlackWake.cs', 'MainWindow.Settings.cs', 'ApiKeys.cs', 'GptApiKeys.cs', 'MainWindow.GptApiKeys.cs', 'AutoDlSettings.cs', 'AutoDlCodex.cs', 'ModelSettings.cs', 'ConversationDisplay.cs', 'ConversationMarkdown.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('CodexBridge.cs', 'WorkBuddySessions.cs', 'WorkBuddyHistory.cs', 'WorkBuddyRuntime.cs', 'WorkBuddyDelivery.cs', 'WorkBuddyDelivery.Cli.cs', 'WorkBuddyDelivery.Desktop.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += Join-Path $PSScriptRoot 'SharedConversation.WorkBuddyDispatch.cs'
$arguments += Join-Path $PSScriptRoot 'WorkBuddyAttachmentHandoff.cs'
$arguments += Join-Path $PSScriptRoot 'PendingInbox.cs'
$arguments += Join-Path $PSScriptRoot 'WorkBuddyDelivery.Recovery.cs'
$arguments += @('WorkBuddyScreenshotHandoff.cs','ConversationWorker.GeminiSingleton.cs','GeminiDiagnostics.cs','MainWindow.GeminiDiagnostics.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += Join-Path $PSScriptRoot 'ConversationWorker.DeepSeekDirect.cs'
$arguments += @('WebBackendLifecycle.cs', 'WebBackendTray.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('WorkGroupLedger.cs','MainWindow.TaskGroup.cs','WorkBuddyReadiness.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
if ($Regression) {
    $arguments[1] = '/target:exe'
    $arguments += '/main:DailyWorkDesk.Regression'
    $arguments += @('Regression.cs','Regression.DotExecution.cs','Regression.GptKeys.cs','Regression.CodexBridge.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
}
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw "C# build failed (exit $LASTEXITCODE)" }
