param(
    [string]$OutputPath,
    [switch]$Regression,
    [switch]$Design
)

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$references = @('Microsoft.VisualBasic.dll', 'System.Security.dll', 'System.Management.dll', 'System.Xaml.dll', 'System.Web.Extensions.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll', 'WPF/WindowsBase.dll', 'WPF/PresentationCore.dll', 'WPF/PresentationFramework.dll', 'WPF/UIAutomationTypes.dll', 'WPF/UIAutomationClient.dll')
$references += 'System.Net.Http.dll'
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
$arguments += @('System.IO.Compression','System.Runtime','System.Runtime.InteropServices.WindowsRuntime','System.Runtime.WindowsRuntime','System.Threading.Tasks') | ForEach-Object { '/r:' + (Join-Path $framework "$_.dll") }
$arguments += @('Windows.Data','Windows.Foundation','Windows.Storage','Windows.Graphics') | ForEach-Object { '/r:' + (Join-Path $env:WINDIR "System32\WinMetadata\$_.winmd") }
$arguments += @('KnowledgeFormats.cs','KnowledgePreview.cs','TaskKnowledge.Library.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('MainWindow.KnowledgeView.cs','MainWindow.KnowledgeContent.cs','MainWindow.KnowledgeImport.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += Join-Path $PSScriptRoot 'MainWindow.GroupReplyCards.cs'
$arguments += Join-Path $PSScriptRoot 'MainWindow.KnowledgeDrag.cs'
$arguments += @('GroupUsage.cs','GroupUsageFormats.cs','GroupUsageProviders.cs','MainWindow.GroupUsage.cs','GptApiBalance.cs','MainWindow.GptBalance.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('GroupReplyAlerts.cs','GroupReplyAlertSource.cs','MainWindow.ReplyAlerts.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('GroupMonitorFeed.cs','MainWindow.GroupNotices.cs','MainWindow.MonitorSidebar.cs','GroupMonitorAgent.cs','MonitorCodexClient.cs','GroupMonitorFollowup.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('MonitorSessionPolicy.cs','MonitorTemporaryTurn.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += "/resource:$(Join-Path $PSScriptRoot 'WorkbenchChrome.xaml'),DailyWorkDesk.WorkbenchChrome.xaml"
$arguments += "/resource:$(Join-Path $PSScriptRoot 'KnowledgeChrome.xaml'),DailyWorkDesk.KnowledgeChrome.xaml"
$arguments += "/resource:$(Join-Path $PSScriptRoot 'GeminiBackgroundRendering.cjs'),DailyWorkDesk.GeminiBackgroundRendering.cjs"
$arguments += @('CodexDesktopRelay.Tickets.cs', 'CodexDesktopRelay.Program.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('Models.cs', 'WorkLink.cs', 'WorkStore.cs', 'DispatchQueue.cs', 'DispatchQueue.Dot.cs', 'DispatchQueue.DotSummary.cs', 'DotWorkbench.cs', 'Coordination.cs', 'Coordination.WorkSetup.cs', 'AppServices.cs', 'MainWindow.cs', 'MainWindow.Views.cs', 'MainWindow.Editor.cs', 'MainWindow.Milestones.cs', 'MainWindow.Process.cs', 'MainWindow.Preview.cs', 'MainWindow.Requests.cs', 'MainWindow.RequestFilters.cs', 'MainWindow.Composer.cs', 'MainWindow.Followup.cs', 'MainWindow.Coordination.cs', 'Program.cs', 'DesktopUiInstance.cs', 'FeedbackDiagram.cs', 'SharedConversation.cs', 'ConversationWorker.cs', 'ConversationViewport.cs', 'MainWindow.SharedConversation.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('WebRelay.cs', 'GeminiBinding.cs', 'WorkBindings.cs', 'CodexDirectDelivery.cs', 'CodexDesktopRelay.cs', 'CodexDotDesktopWorker.cs', 'DotWakeExecutionRoute.cs', 'MainWindow.Mentions.cs', 'MainWindow.Attachments.cs', 'MainWindow.Results.cs', 'MainWindow.FileHistory.cs', 'MainWindow.FilePicker.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('ReplyMarkdown.cs', 'WorkPins.cs', 'GeminiTabLease.cs', 'CodexDesktopSteer.cs', 'WorkReadReceipts.cs', 'SharedConversation.Delegations.cs', 'Coordination.Subtasks.cs', 'MainWindow.Subtasks.cs', 'CodexArtifacts.cs', 'DotDocuments.cs', 'MainWindow.DocumentNodes.cs', 'MainWindow.DocumentText.cs', 'ArtifactTitle.cs', 'MainWindow.ArtifactTitle.cs', 'SharedConversation.GeminiFirst.cs', 'SharedConversation.GeminiDispatch.cs', 'SharedConversation.GeminiUploads.cs', 'SharedConversation.GeminiLocalFiles.cs', 'SidecarTransmissionReview.cs', 'MainWindow.GeminiFirst.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('MainWindow.StageHistory.cs', 'MainWindow.StageReturns.cs', 'CodexSubagentActivity.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += Join-Path $PSScriptRoot 'WorkStatusReview.cs'
$arguments += @('MainWindow.AssistantChat.cs', 'MainWindow.DotChat.cs', 'DotSlackWake.cs', 'MainWindow.Settings.cs', 'ApiKeys.cs', 'GptApiKeys.cs', 'MainWindow.GptApiKeys.cs', 'AutoDlSettings.cs', 'AutoDlCodex.cs', 'ModelSettings.cs', 'ConversationDisplay.cs', 'ConversationMarkdown.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('CodexBridge.cs', 'WorkBuddySessions.cs', 'WorkBuddyHistory.cs', 'WorkBuddyRuntime.cs', 'WorkBuddyQueuePolicy.cs', 'WorkBuddyFailure.cs', 'WorkBuddyDelivery.Quota.cs', 'WorkBuddyDelivery.cs', 'WorkBuddyDelivery.Cli.cs', 'WorkBuddyDelivery.Desktop.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += Join-Path $PSScriptRoot 'SharedConversation.WorkBuddyDispatch.cs'
$arguments += Join-Path $PSScriptRoot 'WorkBuddyAttachmentHandoff.cs'
$arguments += Join-Path $PSScriptRoot 'PendingInbox.cs'
$arguments += Join-Path $PSScriptRoot 'WorkBuddyDelivery.Recovery.cs'
$arguments += @('WorkBuddyScreenshotHandoff.cs','ConversationWorker.GeminiSingleton.cs','GeminiDiagnostics.cs','MainWindow.GeminiDiagnostics.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += Join-Path $PSScriptRoot 'ConversationWorker.DeepSeekDirect.cs'
$arguments += @('WebBackendLifecycle.cs', 'WebBackendTray.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('WorkGroupLedger.cs','WorkBots.cs','BotTargets.cs','SharedConversation.Bots.cs','GeminiHistory.cs','MainWindow.GeminiHistory.cs','CodexRoleRouting.cs','CodexRoleThreads.cs','WorkBotCreation.cs','BotWorkspace.cs','BotTemplates.cs','MainWindow.WorkspaceStyle.cs','MainWindow.BotSetupView.cs','MainWindow.WorkBots.cs','TaskGroupUnread.cs','TaskGroupMember.cs','TaskGroupAudience.cs','GroupSendPolicy.cs','GroupSendFiles.cs','GroupQueueRecall.cs','MainWindow.GroupSend.cs','MainWindow.GroupRecipients.cs','GroupReplyExchange.cs','MainWindow.GroupQuote.cs','MainWindow.GroupFiles.cs','MainWindow.GroupChrome.cs','MainWindow.GroupMembers.cs','MainWindow.GroupMentions.cs','MainWindow.TaskGroup.cs','TaskKnowledge.cs','TaskKnowledge.Files.cs','MainWindow.GroupKnowledge.cs','MainWindow.KnowledgeFiles.cs','WorkBuddyReadiness.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += Join-Path $PSScriptRoot "MainWindow.TaskCollaboration.cs"
$arguments += Join-Path $PSScriptRoot "Coordination.Deliveries.cs"
$arguments += @('AgentWorkflowTemplate.cs','MainWindow.AgentWorkflow.cs','UiReviewLoop.cs','UiReviewLoop.DotAuthorization.cs','GroupFlowParticipants.cs','UiReviewLoopTransport.cs','MainWindow.UiReviewLoop.cs','MainWindow.ReviewFlowCanvas.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('UiCoordinationPilot.cs','UiCoordinationPilotState.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$arguments += @('GroupMonitorPolicy.cs','GroupMonitorInbox.cs','GroupMonitorEvidence.cs','GroupMonitorSources.cs','GroupMonitorDecision.cs','GroupMonitor.cs','GroupMonitorWorkflow.cs','GroupMonitorDispatch.cs','MainWindow.GroupMonitor.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
if ($Regression) {
    $arguments[1] = '/target:exe'
    $arguments += '/main:DailyWorkDesk.Regression'
    $arguments += @('Regression.cs','Regression.WorkBuddyQueue.cs','Regression.WorkBots.cs','Regression.GroupWorkspace.cs','Regression.GroupSend.cs','Regression.BotTargets.cs','Regression.DotExecution.cs','Regression.GptKeys.cs','Regression.CodexBridge.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
    $arguments += @('Regression.UiReviewLoop.cs','UiReviewLoopTransportRegression.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
    $arguments += @('Regression.UiReviewLoopAuthorization.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
    $arguments += Join-Path $PSScriptRoot 'Regression.GroupMonitor.cs'
    $arguments += Join-Path $PSScriptRoot 'Regression.Knowledge.cs'
    $arguments += Join-Path $PSScriptRoot 'Regression.KnowledgeDrag.cs'
    $arguments += Join-Path $PSScriptRoot 'Regression.GroupUsage.cs'
    $arguments += Join-Path $PSScriptRoot 'Regression.ReplyAlerts.cs'
    $arguments += Join-Path $PSScriptRoot 'Regression.ReplyCards.cs'
    $arguments += Join-Path $PSScriptRoot 'Regression.UiCoordinationPilot.cs'
}
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw "C# build failed (exit $LASTEXITCODE)" }
