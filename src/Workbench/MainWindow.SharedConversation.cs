using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private string _conversationViewWork, _conversationQuestionId;
        private string _documentReplyJumpWork, _documentReplyJumpId;
        private string _workMessageJumpWork, _workMessageJumpId;
        private int _conversationQuestionLimit = 24;
        private ScrollViewer _conversationQuestionsScroll, _conversationRepliesScroll;
        private string _conversationReplyFilter = "全部";
        private bool _showListenerNotices;
        private string _historyReplyModel;
        private Action<string> _filterHistoryByModel;
        private Action<string> _filterRepliesByModel;
        private TextBoxBase _conversationTextSelection;
        private bool _conversationRefreshDeferred;
        private bool _preparingServiceRefresh;
        private long _lastWorkbenchInteraction;
        private int _viewRefreshVersion;
        private DispatcherTimer _serviceRefreshTimer;
        private ConversationProjection _preparedServiceConversation;
        private Task<bool> _lastClipboardWrite = Task.FromResult(true);
        private HashSet<string> _expandedConversationAttachments = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _expandedReplyBodies = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _collapsedWorkBuddyReplies = new HashSet<string>(StringComparer.Ordinal);
        private Border threadComposerHost;
        private string _scrollToNewThreadReply;
        private double _threadPaneShare = 0.5, _threadEditorHeight = Double.NaN;
        private ConversationViewport _conversationViewport;

        private ConversationViewport RememberedConversationViewport()
        {
            if (_conversationViewport == null)
            {
                _conversationViewport = new ConversationViewport(_services.DataDirectory);
                _threadPaneShare = _conversationViewport.WidthShare ?? 0.5;
                _threadEditorHeight = _conversationViewport.EditorHeight ?? Double.NaN;
            }
            return _conversationViewport;
        }

        private void SaveConversationViewport()
        {
            try { RememberedConversationViewport().Save(); }
            catch (IOException) { ShowBanner("未能保存对话布局。", true); }
            catch (UnauthorizedAccessException) { ShowBanner("未能保存对话布局。", true); }
        }

        private void PlacePrimaryComposer(Border host)
        {
            var frame = primaryComposer.Frame;
            if (frame.Parent == host) return;
            var oldHost = (Border)frame.Parent;
            var editor = primaryComposer.Body;
            bool restoreFocus = editor.IsKeyboardFocused;
            int start = editor.SelectionStart, length = editor.SelectionLength;
            oldHost.Child = null;
            frame.Margin = host == _handoffComposerHost ? new Thickness(18, 4, 18, 9) : new Thickness(0);
            host.Child = frame;
            if (restoreFocus)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate {
                    if (frame.Parent == host && IsActive && editor.IsVisible && editor.Focus())
                        editor.Select(start, length);
                }));
        }

        private void RefreshAfterServiceChange()
        {
            if (_windowClosed) return;
            _conversationRefreshDeferred = true;
            ResumeConversationRefresh();
        }

        private void RecordWorkbenchInteraction()
        {
            _lastWorkbenchInteraction = Stopwatch.GetTimestamp();
        }

        private bool IsEditingConversation()
        {
            return _currentView == 3 && _followWorkId != null && _followWorkId == _conversationViewWork &&
                (primaryComposer.ComposingText || threadComposer.ComposingText || IsSelectingConversationText());
        }

        private void RefreshAfterLocalChange()
        {
            if (_windowClosed) return;
            if (IsEditingConversation()) { RefreshAfterServiceChange(); return; }
            RefreshDotSummaryStates();
            RefreshDataView(true);
        }

        private bool ShouldDeferServiceRefresh()
        {
            return !_lastClipboardWrite.IsCompleted || Stopwatch.GetTimestamp() - _lastWorkbenchInteraction < Stopwatch.Frequency / 4 ||
                IsEditingConversation() || IsDraggingConversationViewport();
        }

        private static bool IsDraggingConversationViewport()
        {
            var thumb = Mouse.Captured as Thumb;
            if (thumb == null) return false;
            var action = AutomationProperties.GetName(thumb);
            return action == "调整对话历史高度" || action == "调整对话栏宽度" || action == "调整输入框高度";
        }

        private async void ApplyPendingServiceRefresh(object sender, EventArgs e)
        {
            _serviceRefreshTimer.Stop();
            if (_windowClosed || !_conversationRefreshDeferred) return;
            if (ShouldDeferServiceRefresh())
            {
                ResumeConversationRefresh();
                return;
            }

            _conversationRefreshDeferred = false;
            string workId = _currentView == 3 ? _followWorkId : null;
            ConversationProjection prepared = null;
            if (workId != null)
            {
                int viewVersion = _viewRefreshVersion;
                _preparingServiceRefresh = true;
                try
                {
                    prepared = await Task.Run(() => ReadConversationProjection(workId));
                    await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
                }
                catch (Exception error)
                {
                    if (!_windowClosed && viewVersion == _viewRefreshVersion)
                        ShowBanner("读取工作对话失败：" + error.Message, true);
                    return;
                }
                finally
                {
                    _preparingServiceRefresh = false;
                    ResumeConversationRefresh();
                }
                if (_windowClosed || viewVersion != _viewRefreshVersion) return;
                if (ShouldDeferServiceRefresh())
                {
                    _conversationRefreshDeferred = true;
                    ResumeConversationRefresh();
                    return;
                }
            }

            bool refreshAgain = _conversationRefreshDeferred;
            _preparedServiceConversation = prepared;
            try
            {
                RefreshDotSummaryStates();
                RefreshDataView(true);
            }
            finally
            {
                _preparedServiceConversation = null;
                _conversationRefreshDeferred |= refreshAgain;
                ResumeConversationRefresh();
            }
        }

        private bool IsSelectingConversationText()
        {
            var text = _conversationTextSelection;
            return text != null && text.IsVisible && Window.GetWindow(text) == this &&
                (text.IsMouseCaptureWithin || (text.IsKeyboardFocusWithin && HasConversationSelection(text)) || text.ContextMenu.IsOpen);
        }

        private static bool HasConversationSelection(TextBoxBase control)
        {
            var plain = control as TextBox;
            return plain != null ? plain.SelectionLength != 0 : !((RichTextBox)control).Selection.IsEmpty;
        }

        private void ResumeConversationRefresh()
        {
            if (!_conversationRefreshDeferred || _preparingServiceRefresh || _windowClosed) return;
            if (_serviceRefreshTimer == null)
            {
                _serviceRefreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
                _serviceRefreshTimer.Tick += ApplyPendingServiceRefresh;
            }
            if (!_serviceRefreshTimer.IsEnabled) _serviceRefreshTimer.Start();
        }

        private sealed class ConversationProjection
        {
            internal readonly List<ConversationThread> Threads;
            internal readonly Dictionary<string, ConversationMessage> Originals;

            internal ConversationProjection(List<ConversationThread> threads, Dictionary<string, ConversationMessage> originals)
            {
                Threads = threads;
                Originals = originals;
            }
        }

        private ConversationProjection ReadConversationProjection(string workId, bool saveReplyFiles = true)
        {
            Dictionary<string, ConversationMessage> originals;
            var threads = _services.Conversation.Threads(workId, out originals, saveReplyFiles: saveReplyFiles, displayUserReports: true);
            return new ConversationProjection(threads, originals);
        }

        private static ConversationThread FindDocumentReply(IEnumerable<ConversationThread> threads,
            Dictionary<string, ConversationMessage> originals, string replyId, out ConversationMessage reply)
        {
            reply = null;
            ConversationMessage canonical;
            if (String.IsNullOrEmpty(replyId) || !originals.TryGetValue(replyId, out canonical) || canonical.Author != "Codex")
                return null;
            var thread = threads.FirstOrDefault(item => item.Replies.Contains(canonical));
            if (thread != null) reply = canonical;
            return thread;
        }

        private static ConversationThread FindWorkMessageThread(IEnumerable<ConversationThread> threads,
            Dictionary<string, ConversationMessage> originals, string messageId, out ConversationMessage message)
        {
            ConversationMessage canonical;
            message = null;
            if (String.IsNullOrEmpty(messageId) || !originals.TryGetValue(messageId, out canonical)) return null;
            var thread = threads.FirstOrDefault(item => item.Question == canonical || item.Followups.Contains(canonical) || item.Replies.Contains(canonical));
            if (thread != null) message = canonical;
            return thread;
        }

        private static Border FindDocumentReplyCard(DependencyObject node, ConversationMessage reply)
        {
            var card = node as Border;
            if (card != null && ReferenceEquals(card.Tag, reply)) return card;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            {
                var result = FindDocumentReplyCard(VisualTreeHelper.GetChild(node, i), reply);
                if (result != null) return result;
            }
            return null;
        }

        private UIElement BuildSharedTimeline(WorkEvent work)
        {
            bool sameWork = _conversationViewWork == work.WorkId;
            double? restoreQuestions = sameWork && _conversationQuestionsScroll != null
                ? (double?)_conversationQuestionsScroll.VerticalOffset : null;
            double? replyOffset = sameWork && _conversationRepliesScroll != null
                ? (double?)_conversationRepliesScroll.VerticalOffset : null;
            bool followLatest = !replyOffset.HasValue || _conversationRepliesScroll.ScrollableHeight - replyOffset.Value < 4;
            bool editorFocused = sameWork && threadComposer.Body != null && threadComposer.Body.IsKeyboardFocused;
            int selectionStart = editorFocused ? threadComposer.Body.SelectionStart : 0;
            int selectionLength = editorFocused ? threadComposer.Body.SelectionLength : 0;
            if (!sameWork)
            {
                _conversationViewWork = work.WorkId;
                _conversationQuestionId = null;
                _conversationReplyFilter = "全部";
                _conversationQuestionLimit = 24;
                _showListenerNotices = false;
                _historyReplyModel = null;
                _expandedConversationAttachments = new HashSet<string>(StringComparer.Ordinal);
                _expandedReplyBodies.Clear();
                _collapsedWorkBuddyReplies.Clear();
            }

            var projection = _preparedServiceConversation ?? ReadConversationProjection(work.WorkId);
            var threads = projection.Threads;
            var originals = projection.Originals;
            ConversationMessage documentReply = null;
            ConversationThread documentThread = null;
            if (_documentReplyJumpWork == work.WorkId)
            {
                documentThread = FindDocumentReply(threads, originals, _documentReplyJumpId, out documentReply);
                _documentReplyJumpWork = _documentReplyJumpId = null;
                if (documentThread != null)
                {
                    _conversationReplyFilter = "全部";
                    if (_historyReplyModel != null && !documentThread.HasReplyFrom(_historyReplyModel)) _historyReplyModel = null;
                }
                else ShowBanner("找不到这条文档对应的工作回复。", true);
            }
            ConversationMessage handoffMessage;
            var handoffThread = FindWorkMessageThread(threads, originals,
                work.WorkId == _workMessageJumpWork ? _workMessageJumpId : null, out handoffMessage);
            _workMessageJumpWork = _workMessageJumpId = null;
            if (handoffThread != null)
            {
                _historyReplyModel = null;
                _conversationReplyFilter = "全部";
            }
            int notices = threads.Count(thread => thread.Question != null && thread.Question.ListenerNotice);
            var availableQuestions = threads.Where(thread => thread.Question != null &&
                (_showListenerNotices || !thread.Question.ListenerNotice || thread == documentThread || thread == handoffThread)).ToList();
            Func<List<ConversationThread>> filteredQuestions = () => _historyReplyModel == null ? availableQuestions :
                availableQuestions.Where(t => t.HasReplyFrom(_historyReplyModel) ||
                    (_historyReplyModel == "WorkBuddy" && t.Question.Recipient == "WorkBuddy")).ToList();
            var questions = filteredQuestions();
            var sentHistory = BuildComposerHistory(availableQuestions.Where(t => !t.Question.ListenerNotice && !t.Question.SidecarTurn).ToList());
            primaryComposer.SentHistory = sentHistory;
            var unmatched = threads.SingleOrDefault(thread => thread.Question == null);
            var replyKeys = WorkReadReceipts.ReplyKeys(originals);
            var read = _services.ReadReceipts.Read(work.WorkId);
            Func<ConversationThread, bool> unread = thread => thread.Replies.Any(reply => _services.ReadReceipts.IsAfterBaseline(reply) &&
                !replyKeys[reply].Any(read.Contains));
            var questionsById = availableQuestions.ToDictionary(thread => thread.Question.Id, StringComparer.Ordinal);
            Func<ConversationThread, string> threadId = thread => thread.Question == null ? "" : thread.Question.Id;
            Func<ConversationMessage, ConversationMessage> reference = message => {
                ConversationMessage linked;
                return message.ReferenceId != null && originals.TryGetValue(message.ReferenceId, out linked) ? linked : null;
            };

            var layout = new Grid();
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition());
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var settings = MakeActionButton("归集设置", "#FFFFFF", "#1D4ED8", "#CBD5E1");
            settings.Click += delegate { OpenConversationSettings(work); };
            DockPanel.SetDock(settings, Dock.Right);
            toolbar.Children.Add(settings);
            var deliveryQueue = MakeActionButton("消息栈", "#FFFFFF", "#1D4ED8", "#CBD5E1");
            DockPanel.SetDock(deliveryQueue, Dock.Right);
            toolbar.Children.Add(deliveryQueue);
            deliveryQueue.Click += delegate { OpenGeminiDeliveryQueue(work.WorkId); };

            if (notices != 0)
            {
                var logs = MakeActionButton((_showListenerNotices ? "收起旁听记录" : "旁听记录") + " (" + notices + ")", "#FFFFFF", "#475569", "#CBD5E1");
                logs.Click += delegate { _showListenerNotices = !_showListenerNotices; RefreshView(); };
                DockPanel.SetDock(logs, Dock.Right);
                toolbar.Children.Add(logs);
            }
            Button unmatchedButton = null;
            if (unmatched != null)
            {
                unmatchedButton = MakeActionButton(unmatched.Replies.Count + " 条独立回复", "#FFFFFF", "#334155", "#CBD5E1");
                unmatchedButton.Margin = new Thickness(4, 0, 6, 0);
                DockPanel.SetDock(unmatchedButton, Dock.Right);
                toolbar.Children.Add(unmatchedButton);
            }
            var title = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(FollowHeading("统一对话"));
            var timezone = FollowCompact("北京时间", 11, "#64748B");
            timezone.VerticalAlignment = VerticalAlignment.Center;
            timezone.Margin = new Thickness(9, 0, 5, 0);
            title.Children.Add(timezone);
            var clearHistoryFilter = MakeActionButton("", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            clearHistoryFilter.ToolTip = "清除模型筛选，显示全部对话";
            AutomationProperties.SetName(clearHistoryFilter, "清除历史模型筛选");
            title.Children.Add(clearHistoryFilter);
            toolbar.Children.Add(title);
            layout.Children.Add(toolbar);

            var columns = new Grid();
            var questionColumn = new ColumnDefinition();
            var dividerColumn = new ColumnDefinition { Width = new GridLength(0) };
            var replyColumn = new ColumnDefinition { Width = new GridLength(0) };
            columns.ColumnDefinitions.Add(questionColumn);
            columns.ColumnDefinitions.Add(dividerColumn);
            columns.ColumnDefinitions.Add(replyColumn);
            var divider = new GridSplitter { Background = CreateBrush("#DCE5EF"), Cursor = Cursors.SizeWE,
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                ToolTip = "拖动调整左右宽度", Visibility = Visibility.Collapsed };
            AutomationProperties.SetName(divider, "调整对话栏宽度");
            var rememberedViewport = RememberedConversationViewport();
            divider.DragCompleted += (sender, e) => {
                if (e.Canceled) return;
                double available = questionColumn.ActualWidth + replyColumn.ActualWidth;
                if (available > 0)
                {
                    _threadPaneShare = Math.Max(0.08, Math.Min(0.92, replyColumn.ActualWidth / available));
                    rememberedViewport.WidthShare = _threadPaneShare;
                    SaveConversationViewport();
                }
            };
            Grid.SetColumn(divider, 1);
            columns.Children.Add(divider);
            Grid.SetRow(columns, 1);
            layout.Children.Add(columns);

            var lane = new StackPanel { Margin = new Thickness(0, 0, 3, 0) };
            var list = ConversationScroll(lane, "用户问题时间轴");
            _conversationQuestionsScroll = list;
            var mainLane = new DockPanel { Margin = new Thickness(0, 0, 6, 0) };
            var mainInput = new Border { Margin = new Thickness(0, 6, 0, 0) };
            AutomationProperties.SetName(mainInput, "主对话输入栏");
            DockPanel.SetDock(mainInput, Dock.Bottom);
            mainLane.Children.Add(mainInput);
            mainLane.Children.Add(list);
            columns.Children.Add(mainLane);
            PlacePrimaryComposer(mainInput);
            var older = MakeActionButton("载入更早的问题", "#FFFFFF", "#334155", "#CBD5E1");
            older.HorizontalAlignment = HorizontalAlignment.Left;
            older.Margin = new Thickness(0, 0, 0, 7);
            lane.Children.Add(older);
            foreach (var disagreement in _services.Conversation.Disputes(work.WorkId).Take(2))
            {
                ConversationMessage a, b;
                if (!originals.TryGetValue(disagreement.Left, out a) || !originals.TryGetValue(disagreement.Right, out b)) continue;
                lane.Children.Add(DeferredDetail("意见分歧 · " + disagreement.Label, delegate {
                    var detail = new StackPanel();
                    detail.Children.Add(FollowText(disagreement.Evidence));
                    detail.Children.Add(BuildConversationMessage(a, null, false));
                    detail.Children.Add(BuildConversationMessage(b, null, false));
                    return detail;
                }));
            }
            var questionRows = new StackPanel();
            lane.Children.Add(questionRows);

            var sidebar = new DockPanel { Margin = new Thickness(9, 0, 0, 0) };
            var replyHeader = new StackPanel { Margin = new Thickness(0, 0, 0, 5) };
            DockPanel.SetDock(replyHeader, Dock.Top);
            var replyHeading = new DockPanel();
            replyHeader.Children.Add(replyHeading);
            var close = MakeActionButton("关闭", "#FFFFFF", "#334155", "#CBD5E1");
            close.ToolTip = "关闭回复侧栏（Esc）";
            AutomationProperties.SetName(close, "关闭回复侧栏");
            AutomationProperties.SetAcceleratorKey(close, "Esc");
            DockPanel.SetDock(close, Dock.Right);
            replyHeading.Children.Add(close);
            var replyTitle = FollowHeading("回复");
            replyTitle.Margin = new Thickness(0, 3, 8, 3);
            var replyActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 5, 0) };
            DockPanel.SetDock(replyActions, Dock.Right);
            replyHeading.Children.Add(replyActions);
            replyHeading.Children.Add(replyTitle);
            var latest = MakeActionButton("最新", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            latest.Visibility = Visibility.Collapsed;
            latest.ToolTip = "跳到当前筛选下的最后一条消息";
            AutomationProperties.SetName(latest, "跳到最新回复");
            var openNative = MakeActionButton("继续 WorkBuddy", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            openNative.Margin = new Thickness(0, 0, 6, 0);
            openNative.Visibility = Visibility.Collapsed;
            AutomationProperties.SetName(openNative, "继续 WorkBuddy 原对话");
            replyActions.Children.Add(openNative);
            replyActions.Children.Add(latest);
            string nativeReplyTarget = null;
            openNative.Click += delegate { if (nativeReplyTarget != null) OpenConversationSource(nativeReplyTarget); };
            var replyDetails = FollowCompact("", 11.5, "#475569");
            replyDetails.VerticalAlignment = VerticalAlignment.Center;
            replyHeader.Children.Add(replyDetails);
            sidebar.Children.Add(replyHeader);
            var replyContent = new StackPanel { Margin = new Thickness(0, 0, 5, 0) };
            var composer = new Border();
            DockPanel.SetDock(composer, Dock.Bottom);
            sidebar.Children.Add(composer);
            var heightGrip = new Thumb { Height = 7, Margin = new Thickness(0, 2, 1, 3), Background = CreateBrush("#CBD5E1"),
                Cursor = Cursors.SizeNS, ToolTip = "拖动调整输入框高度", Visibility = Visibility.Collapsed };
            AutomationProperties.SetName(heightGrip, "调整输入框高度");
            DockPanel.SetDock(heightGrip, Dock.Bottom);
            sidebar.Children.Add(heightGrip);
            Action adjustInputHeight = delegate {
                if (threadComposerHost != composer || Double.IsNaN(_threadEditorHeight)) return;
                double controlsHeight = Math.Max(82, composer.ActualHeight - threadComposer.Body.ActualHeight);
                double floor = threadComposer.Body.MinHeight;
                double ceiling = Math.Max(floor, Math.Min(290, sidebar.ActualHeight - controlsHeight - replyHeader.ActualHeight - 60));
                threadComposer.Body.MaxHeight = ceiling;
                threadComposer.Body.Height = Math.Min(ceiling, Math.Max(floor, _threadEditorHeight));
            };
            heightGrip.DragStarted += delegate { _threadEditorHeight = threadComposer.Body.ActualHeight; };
            heightGrip.DragDelta += (sender, e) => {
                _threadEditorHeight = threadComposer.Body.ActualHeight - e.VerticalChange;
                adjustInputHeight();
            };
            heightGrip.DragCompleted += (sender, e) => {
                if (e.Canceled) return;
                rememberedViewport.EditorHeight = Math.Max(0, Math.Min(290, threadComposer.Body.ActualHeight));
                _threadEditorHeight = rememberedViewport.EditorHeight.Value;
                SaveConversationViewport();
            };
            sidebar.SizeChanged += delegate { adjustInputHeight(); };
            composer.Loaded += delegate {
                adjustInputHeight();
                if (editorFocused && threadComposerHost == composer && threadComposer.Body.Focus())
                    threadComposer.Body.Select(selectionStart, selectionLength);
            };
            var replyScroll = ConversationScroll(replyContent, "串内对话");
            latest.Click += delegate { replyScroll.ScrollToEnd(); };
            replyScroll.ScrollChanged += (sender, args) => {
                if (!ReferenceEquals(args.OriginalSource, replyScroll)) return;
                bool aboveLatest = replyScroll.ScrollableHeight - replyScroll.VerticalOffset >= 4;
                if (!aboveLatest && latest.IsKeyboardFocused) replyScroll.Focus();
                latest.Visibility = aboveLatest ? Visibility.Visible : Visibility.Collapsed;
            };
            _conversationRepliesScroll = replyScroll;
            sidebar.Children.Add(replyScroll);
            var replyPane = new Border { Child = sidebar, Visibility = Visibility.Collapsed,
                Padding = new Thickness(2, 6, 7, 7), BorderThickness = new Thickness(1),
                BorderBrush = CreateBrush(WorkSurfaceOutline), Background = CreateBrush("#FBFDFF"),
                CornerRadius = new CornerRadius(CardRadius), Margin = new Thickness(5, 0, 0, 0) };
            AutomationProperties.SetName(replyPane, "回复侧栏");
            Grid.SetColumn(replyPane, 2);
            columns.Children.Add(replyPane);

            // When reading a single lane, keep the input compact on wide screens.
            Action sizeMainInput = delegate {
                bool single = replyPane.Visibility != Visibility.Visible && mainLane.ActualWidth >= 720;
                mainInput.HorizontalAlignment = single ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
                mainInput.Width = single ? mainLane.ActualWidth / 2 : Double.NaN;
            };
            mainLane.SizeChanged += delegate { sizeMainInput(); };

            var questionButtons = new Dictionary<string, Button>(StringComparer.Ordinal);
            var marks = new Dictionary<string, Tuple<Border, TextBlock>>(StringComparer.Ordinal);
            Action highlight = delegate {
                foreach (var pair in questionButtons)
                {
                    bool selected = pair.Key == _conversationQuestionId;
                    var thread = questionsById[pair.Key];
                    bool hasNew = unread(thread);
                    bool reviewed = thread.Replies.Count > 0 && !hasNew;
                    var mark = marks[pair.Key];
                    mark.Item1.Background = CreateBrush(hasNew ? "#B91C1C" : reviewed ? "#15803D" : "#475569");
                    mark.Item2.Visibility = hasNew ? Visibility.Visible : Visibility.Collapsed;
                    mark.Item2.Text = hasNew ? "！" : "";
                    AutomationProperties.SetName(mark.Item2, hasNew ? "有新回复" : "");
                    pair.Value.Background = CreateBrush(hasNew ? "#FFF5F4" : selected ? "#F0F5FE" : "#FFFFFF");
                    pair.Value.BorderBrush = CreateBrush(hasNew ? (selected ? "#DA9994" : "#F2D0CB") :
                        selected ? "#A9BFE2" : reviewed ? "#D8E8DE" : WorkSurfaceOutline);
                    AutomationProperties.SetHelpText(pair.Value, hasNew ? "有未读回复" : reviewed ? "回复已读" : "暂无回复");
                    AutomationProperties.SetItemStatus(pair.Value, selected ? "已选中" : "");
                }
                if (unmatchedButton != null)
                {
                    bool hasNew = unread(unmatched);
                    unmatchedButton.Foreground = CreateBrush(hasNew ? "#B91C1C" : "#15803D");
                    AutomationProperties.SetHelpText(unmatchedButton, hasNew ? "有未读独立回复" : "独立回复已读");
                    AutomationProperties.SetItemStatus(unmatchedButton, _conversationQuestionId == "" ? "已选中" : "");
                }
            };
            Action<ConversationThread, double?> open = (thread, offset) => {
                string selected = thread == null ? null : threadId(thread);
                if (selected != _conversationQuestionId)
                {
                    _expandedConversationAttachments = new HashSet<string>(StringComparer.Ordinal);
                    _expandedReplyBodies.Clear();
                    _collapsedWorkBuddyReplies.Clear();
                }
                _conversationQuestionId = selected;
                highlight();
                bool visible = thread != null;
                replyPane.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                sizeMainInput();
                divider.Visibility = replyPane.Visibility;
                dividerColumn.Width = new GridLength(visible ? 6 : 0);
                questionColumn.MinWidth = visible ? 195 : 0;
                questionColumn.Width = new GridLength(visible ? 1 - _threadPaneShare : 1, GridUnitType.Star);
                replyColumn.MinWidth = visible ? 300 : 0;
                replyColumn.Width = visible ? new GridLength(_threadPaneShare, GridUnitType.Star) : new GridLength(0);
                replyContent.Children.Clear();
                nativeReplyTarget = visible && thread.Question != null && IsWorkBuddyQuestion(thread.Question)
                    ? thread.Question.Source ?? thread.Question.Thread : null;
                threadComposer.WorkBuddyOriginal = nativeReplyTarget;
                bool workBuddy = nativeReplyTarget != null;
                openNative.Visibility = workBuddy ? Visibility.Visible : Visibility.Collapsed;
                bool replying = visible && thread.Question != null;
                composer.Visibility = replying ? Visibility.Visible : Visibility.Collapsed;
                heightGrip.Visibility = replying ? Visibility.Visible : Visibility.Collapsed;
                if (visible)
                {
                    replyTitle.Text = thread.Question == null ? "独立回复" : "第 " + thread.Number +
                        (workBuddy ? " 条 · WorkBuddy" : thread.GeminiDiscussion ? " 条 · Gemini 讨论" : " 条 · 回复");
                    replyDetails.Text = (thread.Followups.Count == 0 ? "" : thread.Followups.Count + " 条追问 · ") +
                        ConversationReplyCount(thread);
                    FillConversationReplies(thread, reference, replyContent);
                }
                if (threadComposerHost != null && (!replying || threadComposerHost != composer))
                {
                    CloseMentionPicker(threadComposer, false);
                    if (!replying) RestoreComposerHistoryDraft(threadComposer);
                    threadComposerHost.Child = null;
                    threadComposerHost = null;
                }
                if (replying)
                {
                    if (threadComposer.Frame == null) BuildComposer(threadComposer);
                    var recent = thread.PrimaryReplies().LastOrDefault();
                    string recipient = workBuddy ? WorkBuddyHistory.Provider :
                        recent != null && DispatchQueue.Destinations.Contains(recent.Author) ? recent.Author : thread.Question.Recipient;
                    ActivateHandoffDraft(threadComposer, work, thread.Question.Id, thread.GeminiDiscussion ? "Gemini" : recipient);
                    threadComposer.HasCurrentMessageImage = thread.Question.Id.EndsWith(":request", StringComparison.Ordinal) &&
                        thread.Question.Files != null && thread.Question.Files.Length == 1 &&
                        String.Equals(Path.GetExtension(thread.Question.Files[0]), ".png", StringComparison.OrdinalIgnoreCase);
                    threadComposer.SentHistory = sentHistory;
                    if (threadComposerHost == null)
                    {
                        composer.Child = threadComposer.Frame;
                        threadComposerHost = composer;
                    }
                    if (threadComposer.Recipient == "Gemini" && threadComposer.WebTarget == null)
                        SyncComposerAttachmentSharing(threadComposer);
                    if (threadComposer.Recipient == WorkBuddyHistory.Provider)
                        SyncComposerAttachmentSharing(threadComposer);
                    SyncComposerSend(threadComposer);
                    adjustInputHeight();
                }
                if (!visible) return;
                if (offset.HasValue) replyScroll.ScrollToVerticalOffset(offset.Value);
                else replyScroll.ScrollToBottom();
            };
            bool openedByClick = false;
            Action<ConversationThread> viewReplies = thread => {
                _conversationReplyFilter = "全部";
                openedByClick = true;
                _expandedReplyBodies.Clear();
                open(thread, null);
                if (!unread(thread)) return;
                var keys = thread.Replies.Where(_services.ReadReceipts.IsAfterBaseline).SelectMany(reply => replyKeys[reply]).ToArray();
                try
                {
                    _services.ReadReceipts.Mark(work.WorkId, keys);
                    read.UnionWith(keys);
                    highlight();
                }
                catch (IOException error) { ShowBanner(error.Message, true); }
                catch (UnauthorizedAccessException error) { ShowBanner(error.Message, true); }
            };
            Func<bool> closeReply = delegate {
                if (_conversationQuestionId == null || threadComposer.Sending || threadComposer.Checking) return false;
                string selected = _conversationQuestionId;
                open(null, 0);
                Button question;
                if (questionButtons.TryGetValue(selected, out question)) question.Focus();
                else if (unmatchedButton != null) unmatchedButton.Focus();
                return true;
            };
            KeyEventHandler closeOnEscape = (sender, args) => {
                if (args.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && closeReply())
                    args.Handled = true;
            };
            close.Click += delegate { closeReply(); };
            replyPane.KeyDown += closeOnEscape;
            if (unmatchedButton != null)
            {
                unmatchedButton.Click += delegate {
                    if (threadComposer.Sending || threadComposer.Checking) return;
                    viewReplies(unmatched);
                };
                unmatchedButton.KeyDown += (sender, args) => {
                    if (_conversationQuestionId == "") closeOnEscape(sender, args);
                };
            }

            ConversationMessage previouslySelected;
            if (!String.IsNullOrEmpty(_conversationQuestionId) &&
                originals.TryGetValue(_conversationQuestionId, out previouslySelected))
            {
                var moved = previouslySelected.ThreadRootId == null ? null : threads.FirstOrDefault(thread =>
                    thread.Question != null && thread.Followups.Contains(previouslySelected));
                if (moved == null && threadComposer.Work != null && threadComposer.Work.WorkId == work.WorkId &&
                    threadComposer.ThreadRoot == _conversationQuestionId) threadComposer.ThreadRoot = previouslySelected.Id;
                _conversationQuestionId = moved == null ? previouslySelected.Id : moved.Question.Id;
            }
            var restored = handoffThread ?? documentThread ?? threads.FirstOrDefault(thread => threadId(thread) == _conversationQuestionId);
            if (restored != null && questions.Contains(restored))
                _conversationQuestionLimit = Math.Max(_conversationQuestionLimit, questions.Count - questions.IndexOf(restored));

            Action render = delegate {
                clearHistoryFilter.Visibility = _historyReplyModel == null ? Visibility.Collapsed : Visibility.Visible;
                clearHistoryFilter.Content = _historyReplyModel + (_historyReplyModel == "WorkBuddy" ? " 对话" : " 已回复") +
                    " · " + questions.Count + " 条  ×";
                questionRows.Children.Clear();
                questionButtons.Clear();
                marks.Clear();
                int start = Math.Max(0, questions.Count - _conversationQuestionLimit);
                older.Visibility = start > 0 ? Visibility.Visible : Visibility.Collapsed;
                DateTime? previousDay = null;
                for (int i = start; i < questions.Count; i++)
                {
                    int index = i;
                    var thread = questions[index];
                    DateTimeOffset stamp;
                    DateTime? day = SharedConversation.TryBeijingTime(thread.Question.RecordedAt, out stamp) ? (DateTime?)stamp.Date : null;
                    if (day.HasValue && day != previousDay) questionRows.Children.Add(ConversationDayDivider(day.Value));
                    TextBlock indicator;
                    var button = BuildConversationQuestion(thread, out indicator);
                    button.Click += delegate {
                        if (threadComposer.Sending || threadComposer.Checking) return;
                        viewReplies(thread);
                    };
                    button.KeyDown += (sender, args) => {
                        if (!(args.OriginalSource is TextBox) && Keyboard.Modifiers == ModifierKeys.None &&
                            (args.Key == Key.Up || args.Key == Key.Down))
                        {
                            args.Handled = true;
                            int next = index + (args.Key == Key.Up ? -1 : 1);
                            if (next >= start && next < questions.Count)
                            {
                                var nextQuestion = questionButtons[questions[next].Question.Id];
                                if (nextQuestion.Focus()) nextQuestion.BringIntoView();
                            }
                            return;
                        }
                        if (_conversationQuestionId == thread.Question.Id) closeOnEscape(sender, args);
                    };
                    questionButtons.Add(thread.Question.Id, button);
                    Border dot;
                    questionRows.Children.Add(BuildConversationRailRow(button, thread.Number, i > start && previousDay == day,
                        i + 1 < questions.Count, out dot));
                    previousDay = day;
                    marks.Add(thread.Question.Id, Tuple.Create(dot, indicator));
                }
                if (questions.Count == 0) questionRows.Children.Add(MakeEmptyTip(_historyReplyModel == null ?
                    "暂无用户问题。" : "暂无 " + _historyReplyModel + " 已回复的对话。"));
                highlight();
            };
            Action<string> filterHistory = model => {
                if (_historyReplyModel == model) return;
                _historyReplyModel = model;
                _conversationQuestionLimit = 24;
                questions = filteredQuestions();
                render();
                list.ScrollToEnd();
            };
            Action<string> filterReplies = model => {
                ConversationThread current;
                if (_conversationQuestionId == null || !questionsById.TryGetValue(_conversationQuestionId, out current)) return;
                _conversationReplyFilter = _conversationReplyFilter == model ? "全部" : model;
                replyContent.Children.Clear();
                FillConversationReplies(current, reference, replyContent);
                replyScroll.ScrollToTop();
            };
            _filterHistoryByModel = filterHistory;
            _filterRepliesByModel = filterReplies;
            layout.Unloaded += delegate {
                if (_filterHistoryByModel == filterHistory) _filterHistoryByModel = null;
                if (_filterRepliesByModel == filterReplies) _filterRepliesByModel = null;
            };
            layout.Loaded += delegate {
                _filterHistoryByModel = filterHistory;
                _filterRepliesByModel = filterReplies;
            };
            clearHistoryFilter.Click += delegate { filterHistory(null); };
            older.Click += delegate {
                _conversationQuestionLimit += 24;
                render();
                list.ScrollToTop();
            };
            render();
            open(restored, replyOffset);
            list.Loaded += delegate {
                if (restoreQuestions.HasValue) list.ScrollToVerticalOffset(restoreQuestions.Value);
                else list.ScrollToEnd();
            };
            replyScroll.Loaded += delegate {
                if (openedByClick) return;
                if (handoffThread != null)
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate {
                        if (_conversationRepliesScroll != replyScroll || _conversationQuestionId != threadId(handoffThread))
                            return;
                        Button question;
                        if (handoffThread.Question != null && questionButtons.TryGetValue(handoffThread.Question.Id, out question))
                            question.BringIntoView();
                        var card = FindDocumentReplyCard(replyContent, handoffMessage);
                        if (card == null) replyScroll.ScrollToTop();
                        else card.BringIntoView();
                    }));
                }
                else if (documentReply != null && documentThread != null)
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate {
                        if (_conversationRepliesScroll != replyScroll || _conversationQuestionId != threadId(documentThread))
                            return;
                        Button question;
                        if (documentThread.Question != null && questionButtons.TryGetValue(documentThread.Question.Id, out question))
                            question.BringIntoView();
                        var card = FindDocumentReplyCard(replyContent, documentReply);
                        if (card == null) { ShowBanner("这条原回复未能在工作对话中定位。", true); return; }
                        AutomationProperties.SetItemStatus(card, "已定位原回复");
                        var actions = (card.Child as StackPanel).Children.OfType<WrapPanel>().LastOrDefault();
                        var source = actions == null ? null : actions.Children.OfType<Button>().LastOrDefault();
                        if (source != null) AutomationProperties.SetItemStatus(source, "已定位原回复");
                        var top = card.TranslatePoint(new Point(0, 0), replyContent).Y;
                        replyScroll.ScrollToVerticalOffset(Math.Max(0, top - 8));
                    }));
                }
                else if (restored != null && restored.Question != null &&
                    _scrollToNewThreadReply == HandoffDraftKey(work, restored.Question.Id))
                {
                    _scrollToNewThreadReply = null;
                    replyScroll.ScrollToBottom();
                }
                else if (restored != null && followLatest) replyScroll.ScrollToBottom();
                else if (replyOffset.HasValue) replyScroll.ScrollToVerticalOffset(replyOffset.Value);
            };

            var states = new[] { "Codex", "Gemini", "DeepSeek" }.Select(name => {
                var conversation = _services.Conversation;
                var source = conversation.Source(work.WorkId, name);
                if (name == "Gemini" || name == "DeepSeek")
                {
                    var contact = conversation.Binding(work.WorkId).Contacts.SingleOrDefault(item => item.Agent == name);
                    if (!conversation.CanCollect(work.WorkId, contact)) return name + " 未绑定";
                    if (source == null || source.Thread != contact.Target || String.IsNullOrWhiteSpace(source.State))
                        return name + " 等待工作请求建立连接";
                }
                return name + " " + (source == null ? "未归集" : source.State);
            });
            var status = FollowCompact(String.Join(" · ", states), 11, "#64748B");
            status.Margin = new Thickness(0, 6, 0, 0);
            Grid.SetRow(status, 2);
            layout.Children.Add(status);
            return FollowPanel(layout);
        }

        private static Grid ConversationDayDivider(DateTime day)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 7) };
            row.Children.Add(new Border { Height = 1, Background = CreateBrush(WorkSurfaceOutline), VerticalAlignment = VerticalAlignment.Center });
            var date = FollowCompact(day.ToString("yyyy 年 M 月 d 日"), 11, "#475569");
            row.Children.Add(new Border { Child = date, HorizontalAlignment = HorizontalAlignment.Center, Background = Brushes.White,
                BorderBrush = CreateBrush(WorkSurfaceOutline), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
                Padding = new Thickness(9, 2, 9, 2) });
            return row;
        }

        private static bool IsWorkBuddyQuestion(ConversationMessage question)
        {
            string source = question.Source ?? question.Thread;
            return source != null && source.StartsWith("workbuddy://chat/", StringComparison.Ordinal);
        }

        private Expander BuildConversationAttachments(ConversationMessage message, Func<UIElement> build, int? count = null)
        {
            return ConversationDetail("提问附件 (" + (count ?? message.Files.Length) + ")", build, _expandedConversationAttachments, message.Id);
        }

        private static Expander ConversationDetail(string header, Func<UIElement> build, HashSet<string> expanded, string key)
        {
            var detail = DeferredDetail(header, build);
            detail.IsExpanded = expanded.Contains(key);
            detail.Expanded += (sender, args) => {
                if (ReferenceEquals(args.OriginalSource, detail)) expanded.Add(key);
            };
            detail.Collapsed += (sender, args) => {
                if (ReferenceEquals(args.OriginalSource, detail)) expanded.Remove(key);
            };
            return detail;
        }

        private TextBox ConversationSelectableText(string text, string label)
        {
            var body = new TextBox { Text = text ?? "", IsReadOnly = true, IsReadOnlyCaretVisible = true,
                BorderThickness = new Thickness(0), Padding = new Thickness(0), Margin = new Thickness(0, 3, 0, 3),
                Background = Brushes.Transparent, TextWrapping = TextWrapping.Wrap, Cursor = Cursors.IBeam,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Foreground = SystemParameters.HighContrast ? SystemColors.WindowTextBrush : CreateBrush("#0F172A") };
            SetUpConversationSelection(body, label);
            return body;
        }

        private RichTextBox ConversationMarkdownBody(string text, string author, string label)
        {
            Action render;
            var body = ConversationMarkdownBody(text, author, label, out render);
            render();
            return body;
        }

        private RichTextBox ConversationMarkdownBody(string text, string author, string label, out Action render, string originalMarkdown = null, bool dark = false)
        {
            var body = new RichTextBox { IsReadOnly = true, IsReadOnlyCaretVisible = true, IsDocumentEnabled = true,
                BorderThickness = new Thickness(0), Padding = new Thickness(0), Margin = new Thickness(0, 3, 0, 3),
                Background = Brushes.Transparent, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Foreground = SystemParameters.HighContrast ? SystemColors.WindowTextBrush : CreateBrush(dark ? "#E9EDF5" : "#0F172A") };
            bool rendered = false;
            render = delegate {
                if (rendered) return;
                rendered = true;
                body.Document = ConversationMarkdown.Render(text, author, link => UseWorkLink(link.AbsoluteUri, true),
                    cell => SetUpConversationSelection(cell, "表格单元格"), dark);
            };
            SetUpConversationSelection(body, label);
            var raw = new MenuItem { Header = "复制 Markdown 原文" };
            string original = originalMarkdown ?? text;
            raw.Click += async delegate {
                if (String.IsNullOrEmpty(original)) return;
                RecordWorkbenchInteraction();
                if (!await QueueConversationClipboardWrite(original)) ShowBanner("剪贴板正在使用，请稍后复制。", true);
            };
            body.ContextMenu.Items.Add(new Separator());
            body.ContextMenu.Items.Add(raw);
            return body;
        }

        private void SetUpConversationSelection(TextBoxBase body, string label)
        {
            body.SelectionBrush = SystemColors.HighlightBrush;
            body.ContextMenu = new ContextMenu();
            body.ContextMenu.Items.Add(new MenuItem { Header = "复制", Command = ApplicationCommands.Copy,
                CommandTarget = body, InputGestureText = "Ctrl+C" });
            body.ContextMenu.Items.Add(new MenuItem { Header = "全选", Command = ApplicationCommands.SelectAll,
                CommandTarget = body, InputGestureText = "Ctrl+A" });
            body.GotKeyboardFocus += delegate { _conversationTextSelection = body; };
            body.ContextMenu.Opened += delegate { _conversationTextSelection = body; };
            body.LostKeyboardFocus += delegate { ResumeConversationRefresh(); };
            body.LostMouseCapture += delegate { ResumeConversationRefresh(); };
            body.ContextMenu.Closed += delegate { ResumeConversationRefresh(); };
            body.SelectionChanged += delegate { if (!HasConversationSelection(body)) ResumeConversationRefresh(); };
            body.Unloaded += delegate { if (ReferenceEquals(_conversationTextSelection, body)) _conversationTextSelection = null; };
            AutomationProperties.SetName(body, label);
        }

        private void AddConversationDisplayFiles(Panel panel, IEnumerable<string> paths, string heading)
        {
            var files = (paths ?? Enumerable.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (files.Count == 0) return;
            var label = FollowCompact(heading + " · " + files.Count + " 项", 11.5, "#475569");
            label.Margin = new Thickness(0, 6, 0, 3);
            panel.Children.Add(label);
            panel.Children.Add(BuildResultFiles(files, 3, true));
        }

        private static string ConversationQuestionText(ConversationMessage message)
        {
            string text = ConversationDisplay.Question(message.Text);
            return String.IsNullOrWhiteSpace(text) ? "附件消息" : text;
        }

        private static string[] ConversationWebAttachmentLabels(ConversationMessage message)
        {
            var names = new List<string>(message.AttachmentNames ?? new string[0]);
            if (message.ImageCount > 0) names.Add(message.ImageCount + " 张内嵌图片");
            return names.ToArray();
        }

        private void AddQuestionAttachments(Panel panel, ConversationMessage message)
        {
            if (message.LocalGeminiFiles != null && message.LocalGeminiFiles.Length > 0)
                AddConversationDisplayFiles(panel, message.LocalGeminiFiles, "用户确认的本机原件");
            if (message.DisplayFiles != null && message.DisplayFiles.Length > 0)
                AddConversationDisplayFiles(panel, message.DisplayFiles, "已发给 Gemini");
            else if (message.Files != null && message.Files.Length > 0)
                panel.Children.Add(BuildConversationAttachments(message, () => BuildResultFiles(message.Files, 3, true)));
            else
            {
                var savedNames = (message.LocalGeminiFiles ?? new string[0]).Select(Path.GetFileName);
                var web = ConversationWebAttachmentLabels(message).Except(savedNames, StringComparer.OrdinalIgnoreCase).ToArray();
                if (web.Length > 0)
                    panel.Children.Add(FollowText("Gemini 原页附件（仅文件名，尚未下载） · " + String.Join("、", web), "#475569"));
            }
        }

        private UIElement BuildThreadQuestion(ConversationMessage message, bool hasReply, string turnLabel = null)
        {
            var body = new StackPanel();
            var line = new WrapPanel();
            bool delegated = message.DelegatedBy != null;
            bool codexReturn = message.IsCodexGeminiReturn;
            if (codexReturn) line.Children.Add(ConversationIcon("Codex", 17));
            if (message.DelegatedBy == "Codex") line.Children.Add(BuildCodexDelegationBadge());
            if (message.IsWorkBuddyGeminiUpload) line.Children.Add(ConversationIcon(WorkBuddyHistory.Provider, 17));
            var author = FollowCompact(turnLabel ?? (delegated ? "发给 Gemini" : "你 · 追问"), 12, "#1D4ED8");
            author.FontWeight = FontWeights.SemiBold;
            author.Margin = new Thickness(delegated ? 6 : 0, 0, 8, 0);
            author.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(author);
            var time = FollowCompact(FormatConversationClock(message.RecordedAt, message.ObservedOnly), 11.5, "#64748B");
            time.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(time);
            string question = ConversationQuestionText(message);
            Action renderBody = null;
            var messageBody = codexReturn ? (UIElement)ConversationMarkdownBody(question, "Codex", "回复正文", out renderBody) :
                ConversationSelectableText(question, "追问正文");
            var disclosure = codexReturn ? BuildReplyBodyDisclosure(message.Id, messageBody, renderBody) : null;
            body.Children.Add(BuildConversationCardHeader(line, message, disclosure));
            if (codexReturn)
                AddDotSummary(body, _conversationViewWork, message);
            body.Children.Add(messageBody);
            if (codexReturn)
            {
                var original = MakeActionButton("查看原回复", "#FFFFFF", "#1D4ED8", "#BFDBFE");
                original.HorizontalAlignment = HorizontalAlignment.Left;
                original.Click += delegate { OpenConversationOriginal(message); };
                body.Children.Add(original);
            }
            AddQuestionAttachments(body, message);
            if (message.WorkBuddyGenerating)
                body.Children.Add(FollowCompact("WorkBuddy · 生成中", 11.5, "#1D4ED8"));
            else if (!hasReply || message.DeliveryDetail == SharedConversation.GeminiReplyWithoutAttachmentReceipt)
            {
                bool blocked = message.DeliveryState == Coordination.AssistantBlocked || message.DeliveryState == "受阻";
                string state = blocked ? "受阻" : message.DeliveryState == Coordination.Unknown ? "投递待核对" :
                    message.DeliveryState == "已取消" ? "已取消" :
                    message.Recipient == "Dot" && message.DeliveryState == "处理中" && message.Delivered ? "已领取" :
                    message.DeliveryState == "处理中" || message.DeliveryState == "待转交" ||
                    message.DeliveryState == Coordination.Pending || message.DeliveryState == Coordination.Sending ? "待投递" : "等待回复";
                body.Children.Add(FollowCompact(message.Recipient + " · " + (message.DeliveryDetail ?? state), 11.5, blocked ? "#9F1239" : "#64748B"));
            }
            var panel = FollowPanel(body);
            if (!SystemParameters.HighContrast)
                panel.Background = CreateBrush(delegated || message.SidecarTurn ? "#EFF6FF" : "#F1F3F6");
            if (delegated) panel.BorderBrush = CreateBrush("#93C5FD");
            panel.Margin = new Thickness(0, 6, 0, 5);
            return panel;
        }

        private static Border BuildCodexDelegationBadge()
        {
            var text = FollowCompact("Codex 代发", 11.5, "#1D4ED8");
            text.FontWeight = FontWeights.SemiBold;
            return new Border { Child = text, Background = CreateBrush("#DBEAFE"), BorderBrush = CreateBrush("#93C5FD"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1, 5, 1),
                VerticalAlignment = VerticalAlignment.Center };
        }

        private static ScrollViewer ConversationScroll(UIElement child, string name)
        {
            var scroll = new ScrollViewer { Content = child, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            AutomationProperties.SetName(scroll, name);
            return scroll;
        }

        private Button BuildConversationQuestion(ConversationThread thread, out TextBlock indicator)
        {
            var message = thread.Question;
            var button = MakeActionButton("", "#FFFFFF", "#0F172A", "#E2E8F0");
            button.ClearValue(FrameworkElement.HeightProperty);
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Padding = new Thickness(11, 8, 11, 8);
            button.Margin = new Thickness(0, 0, 0, 7);
            var content = new StackPanel();
            var top = new WrapPanel();
            var author = FollowCompact(message.ListenerNotice ? "工作台旁听" : message.IsWorkBuddyGeminiUpload ? "WorkBuddy → Gemini" :
                message.SidecarTurn ? "Codex → Gemini" : thread.GeminiDiscussion ? "你 → Gemini" : "用户", 12, "#0F172A");
            author.FontWeight = FontWeights.SemiBold;
            author.Margin = new Thickness(0, 0, 8, 0);
            top.Children.Add(author);
            top.Children.Add(FollowCompact(FormatConversationClock(message.RecordedAt, message.ObservedOnly), 11.5, "#64748B"));
            content.Children.Add(top);
            var question = FollowText(SharedConversation.Abbreviate(ConversationQuestionText(message), 290), "#0F172A");
            question.LineHeight = 18;
            question.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            question.MaxHeight = 54;
            question.TextTrimming = TextTrimming.CharacterEllipsis;
            content.Children.Add(question);
            var webAttachments = ConversationWebAttachmentLabels(message);
            var localAttachments = (message.DisplayFiles ?? new string[0]).Concat(message.Files ?? new string[0])
                .Select(Path.GetFileName).Where(name => !String.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var previews = webAttachments.Length > 0 ? webAttachments : localAttachments;
            if (previews.Length > 0)
            {
                var names = String.Join("、", previews);
                var attachment = FollowText("附件 · " + names, "#475569");
                attachment.ToolTip = names;
                content.Children.Add(attachment);
            }

            var footer = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
            bool delegated = thread.Followups.Any(messageRow => messageRow.DelegatedBy != null);
            bool geminiReplied = thread.HasReplyFrom("Gemini");
            var models = thread.Replies.Select(reply => reply.Author)
                .Where(model => SharedConversation.IsHistoryAgent(model) || model == "Dot").Distinct().ToList();
            if (models.Count == 0 && message.Recipient != null) models.Add(message.Recipient);
            foreach (var model in models)
                footer.Children.Add(ConversationIcon(model, 16));
            string count = ConversationReplyCount(thread);
            if (delegated && geminiReplied) count += " · Gemini 已回复";
            int userFollowups = thread.Followups.Count(messageRow => messageRow.DelegatedBy == null &&
                !messageRow.SidecarTurn && !messageRow.WorkBuddyDesignReview && messageRow.WorkBuddyAssignmentAuthor == null);
            int returns = thread.Followups.Count(m => m.SidecarTurn && !m.IsWorkBuddyGeminiUpload);
            if (returns != 0) count += " · " + returns + " 次 Codex 回传";
            int buddyUploads = thread.Followups.Count(m => m.IsWorkBuddyGeminiUpload);
            if (buddyUploads != 0) count += " · " + buddyUploads + " 次 WorkBuddy 发附件";
            if (userFollowups != 0) count = userFollowups + " 条追问 · " + count;
            var link = FollowCompact(count, 12, thread.Replies.Count == 0 ? "#64748B" : "#1D4ED8");
            link.FontWeight = FontWeights.SemiBold;
            link.VerticalAlignment = VerticalAlignment.Center;
            footer.Children.Add(link);
            if (thread.Followups.Any(messageRow => messageRow.DelegatedBy == "Codex"))
            {
                var badge = BuildCodexDelegationBadge();
                badge.Margin = new Thickness(7, 0, 0, 0);
                footer.Children.Add(badge);
            }
            indicator = FollowCompact("", 13, "#B91C1C");
            indicator.FontWeight = FontWeights.Bold;
            indicator.VerticalAlignment = VerticalAlignment.Center;
            indicator.Margin = new Thickness(3, 0, 0, 0);
            indicator.Visibility = Visibility.Collapsed;
            footer.Children.Add(indicator);
            content.Children.Add(footer);
            if (thread.GeminiDiscussion || delegated)
            {
                var events = thread.DiscussionOrder();
                if (events.Count != 0)
                {
                    var speakers = events.Select(m => m.IsWorkBuddyGeminiUpload ? WorkBuddyHistory.Provider :
                        m.SidecarTurn || m.DelegatedBy == "Codex" || m.WorkBuddyDesignReview ? "Codex" :
                        m.WorkBuddyAssignmentAuthor == "用户" ? "你" : m.WorkBuddyAssignmentAuthor ?? (m.Author == "用户" ? "你" : m.Author)).ToList();
                    var flow = FollowCompact(String.Join(" → ", speakers.Count <= 5 ? speakers.ToArray() :
                        speakers.Take(2).Concat(new[] { "…" }).Concat(speakers.Skip(speakers.Count - 2)).ToArray()), 12, "#334155");
                    flow.ToolTip = String.Join(" → ", speakers);
                    content.Children.Add(flow);
                }
            }
            button.Content = content;
            AutomationProperties.SetName(button, "打开第 " + thread.Number + " 条问题 · " +
                SharedConversation.Abbreviate(ConversationQuestionText(message), 76) + " · " + count + (delegated ? " · Codex 代发" : ""));
            return button;
        }

        private static string ConversationReplyCount(ConversationThread thread)
        {
            if (thread.Replies.Count == 0) return thread.WorkBuddyGenerating ? "WorkBuddy · 生成中" : "暂无回复";
            return thread.Replies.Count + " 条回复" + (thread.WorkBuddyGenerating ? " · WorkBuddy 生成中" : "");
        }

        private static Viewbox ConversationIcon(string model, double size)
        {
            var icon = new Viewbox { Width = size, Height = size, Child = BuildRecipientIcon(model),
                Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = model };
            AutomationProperties.SetName(icon, model + " 图标");
            return icon;
        }

        private static UIElement ProviderLabel(string provider, string title)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(ConversationIcon(provider, 16));
            row.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
            return row;
        }

        private void FillConversationReplies(ConversationThread thread, Func<ConversationMessage, ConversationMessage> reference,
            StackPanel target)
        {
            if (thread.Question != null)
            {
                var quoted = reference(thread.Question);
                if (thread.Question.IsCodexGeminiReturn || thread.Question.IsWorkBuddyGeminiUpload)
                {
                    string returnLabel = thread.Question.IsWorkBuddyGeminiUpload ? "WorkBuddy → Gemini · 发送附件" : "Codex 回传给 Gemini";
                    target.Children.Add(AlignConversationBubble(BuildThreadQuestion(thread.Question, true, returnLabel), true));
                    if (quoted != null) target.Children.Add(BuildConversationReference(quoted));
                }
                else
                {
                    var question = new StackPanel();
                    var rootCaption = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
                    string rootActor = thread.GeminiDiscussion ? "你 → Gemini" : "你";
                    var title = FollowCompact(rootActor + " · 原问题", 12, "#334155");
                    title.FontWeight = FontWeights.SemiBold;
                    title.Margin = new Thickness(0, 0, 8, 0);
                    rootCaption.Children.Add(title);
                    rootCaption.Children.Add(FollowCompact(FormatConversationClock(thread.Question.RecordedAt,
                        thread.Question.ObservedOnly), 11.5, "#64748B"));
                    question.Children.Add(BuildConversationCardHeader(rootCaption, thread.Question));
                    var questionPreview = ConversationSelectableText(ConversationQuestionText(thread.Question), "原问题正文");
                    questionPreview.Margin = new Thickness(0, 0, 0, 5);
                    question.Children.Add(questionPreview);
                    if (thread.Question.WorkBuddyGenerating)
                        question.Children.Add(FollowCompact("WorkBuddy · 生成中", 11.5, "#1D4ED8"));
                    AddQuestionAttachments(question, thread.Question);
                    if (quoted != null) question.Children.Add(BuildConversationReference(quoted));
                    var questionCard = FollowPanel(question);
                    questionCard.Background = SystemParameters.HighContrast ? SystemColors.WindowBrush : CreateBrush("#F1F3F6");
                    target.Children.Add(AlignConversationBubble(questionCard, false));
                }
            }
            if (thread.Replies.Count == 0 && thread.Followups.Count == 0)
            {
                if (!thread.WorkBuddyGenerating) target.Children.Add(MakeEmptyTip("这条问题暂无模型回复。"));
                return;
            }
            Func<ConversationMessage, bool> matchesModel = reply => _conversationReplyFilter == "全部" || reply.Author == _conversationReplyFilter;
            if (thread.Question == null)
            {
                foreach (var reply in thread.Replies.Where(matchesModel))
                    target.Children.Add(AlignConversationBubble(BuildConversationMessage(reply, reference(reply), true), true));
                return;
            }
            var ordered = thread.DiscussionOrder();
            if (ordered.Any(m => m.ObservedOnly || String.IsNullOrEmpty(m.RecordedAt)) || ordered.GroupBy(m => m.RecordedAt).Any(g => g.Count() > 1))
                target.Children.Add(FollowCompact("部分消息只有归集时间。已有回复关系优先，其余按记录顺序列出。", 11, "#64748B"));
            var answered = new HashSet<string>(thread.Replies.Select(reply => reply.QuestionId), StringComparer.Ordinal);
            for (int i = 0; i < ordered.Count; ++i)
            {
                var row = ordered[i];
                string number = (i + 1).ToString("00") + " · ";
                if (row.Author == "用户")
                {
                    string label = row.WorkBuddyDesignReview ? "Codex → WorkBuddy · 设计复核" :
                        row.WorkBuddyAssignmentAuthor != null ? (row.WorkBuddyAssignmentAuthor == "用户" ? "你" : row.WorkBuddyAssignmentAuthor) + " → WorkBuddy · 委派" :
                        row.IsWorkBuddyGeminiUpload ? "WorkBuddy → Gemini · 发送附件" :
                        row.SidecarTurn ? "Codex 回传给 Gemini" :
                        row.DelegatedBy == "Codex" ? "Codex → Gemini" :
                        row.Recipient == "Codex" || (row.Thread ?? "").StartsWith("codex://", StringComparison.OrdinalIgnoreCase)
                            ? "你 · 追问 Codex" : "你 · 追问";
                    var question = BuildThreadQuestion(row, answered.Contains(row.Id), number + label);
                    target.Children.Add(AlignConversationBubble(question, row.IsCodexGeminiReturn || row.IsWorkBuddyGeminiUpload || row.WorkBuddyDesignReview ||
                        (row.WorkBuddyAssignmentAuthor != null && row.WorkBuddyAssignmentAuthor != "用户")));
                }
                else if (matchesModel(row))
                {
                    string label = row.Id.StartsWith("local-report:", StringComparison.Ordinal)
                        ? "Codex · 本机交付" : row.Author + " 回复";
                    target.Children.Add(AlignConversationBubble(BuildConversationMessage(row, reference(row), true, number + label), true));
                }
            }
        }

        private static Grid AlignConversationBubble(UIElement card, bool modelReply)
        {
            var row = new Grid();
            var bubble = new ColumnDefinition { Width = new GridLength(7, GridUnitType.Star) };
            var gutter = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 112 };
            row.ColumnDefinitions.Add(modelReply ? gutter : bubble);
            row.ColumnDefinitions.Add(modelReply ? bubble : gutter);
            Grid.SetColumn(card, modelReply ? 1 : 0);
            row.Children.Add(card);
            return row;
        }

        internal static string FormatConversationClock(string raw, bool observedOnly)
        {
            DateTimeOffset time;
            if (!SharedConversation.TryBeijingTime(raw, out time)) return "时间未记录";
            return (observedOnly ? "归集于 " : "") + time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        private static string ConversationColor(string author)
        {
            switch (author)
            {
                case "Codex": return "#4338CA";
                case "Gemini": return "#BE185D";
                case "DeepSeek": return "#0E7490";
                case "WorkBuddy": return "#1D4ED8";
                case "Dot": return "#047857";
                default: return "#475569";
            }
        }

        private UIElement BuildConversationRailRow(Button card, int number, bool before, bool after, out Border dot)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(43) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var track = new Grid { Margin = new Thickness(0, 0, 8, 0) };
            track.RowDefinitions.Add(new RowDefinition { Height = new GridLength(17) });
            track.RowDefinitions.Add(new RowDefinition());
            var lineColor = CreateBrush("#CBD5E1");
            if (before) track.Children.Add(new Border { Width = 2, Background = lineColor });
            if (after)
            {
                var tail = new Border { Width = 2, Background = lineColor };
                Grid.SetRow(tail, 1);
                track.Children.Add(tail);
            }

            string label = number.ToString(CultureInfo.InvariantCulture);
            dot = new Border { Width = 29, Height = 29, CornerRadius = new CornerRadius(15),
                Margin = new Thickness(0, 2, 0, 0), VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Center, Background = CreateBrush("#475569"),
                BorderBrush = Brushes.White, BorderThickness = new Thickness(1.5),
                Child = new TextBlock { Text = label, FontSize = label.Length <= 3 ? 11.5 : 9,
                    FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center } };
            AutomationProperties.SetName(dot, "第 " + label + " 条问题");
            Grid.SetRowSpan(dot, 2);
            track.Children.Add(dot);
            row.Children.Add(track);
            Grid.SetColumn(card, 1);
            row.Children.Add(card);
            return row;
        }

        private UIElement BuildConversationMessage(ConversationMessage message, ConversationMessage reference, bool full, string turnLabel = null)
        {
            var body = new StackPanel();
            string originalMarkdown = ConversationDisplay.OriginalMessageText(message);
            string markdown = ConversationDisplay.ReplyBodyForDisplay(message);
            var display = ConversationDisplay.Reply(markdown, message.Author);
            var identity = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
            identity.Children.Add(ConversationIcon(message.Author, 17));
            var author = FollowCompact(turnLabel ?? message.Author, 12, ConversationColor(message.Author));
            author.FontWeight = FontWeights.Bold;
            author.Margin = new Thickness(0, 0, 8, 0);
            identity.Children.Add(author);
            string clock = FormatConversationClock(message.RecordedAt, message.ObservedOnly);
            var timestamp = FollowCompact(clock, 11.5, "#475569");
            timestamp.ToolTip = clock == "时间未记录" ? clock : clock + " 北京时间";
            identity.Children.Add(timestamp);
            Action renderBody = null;
            UIElement replyBody = null;
            if (!String.IsNullOrWhiteSpace(markdown))
                replyBody = full ? (UIElement)ConversationMarkdownBody(markdown, message.Author, "回复正文", out renderBody, originalMarkdown) :
                    ConversationSelectableText(SharedConversation.Abbreviate(display.Text, 168), "回复正文");
            bool workBuddy = message.Author == WorkBuddyHistory.Provider;
            string disclosureKey = workBuddy && !String.IsNullOrEmpty(message.QuestionId) ? message.QuestionId : message.Id;
            var disclosure = full && replyBody != null ? BuildReplyBodyDisclosure(disclosureKey, replyBody, renderBody, workBuddy) : null;
            body.Children.Add(full ? BuildConversationCardHeader(identity, message, disclosure) : (UIElement)identity);
            if (full && (message.Author == "Gemini" || message.Author == "Codex")) AddDotSummary(body, _conversationViewWork, message);
            if (replyBody != null) body.Children.Add(replyBody);
            if (reference != null) body.Children.Add(BuildConversationReference(reference));
            if (full)
            {
                var shown = AddConversationReplyFiles(body, message, originalMarkdown == markdown ? display :
                    ConversationDisplay.Reply(originalMarkdown, message.Author));
                var questionFiles = (message.Files ?? new string[0]).Where(path => !shown.Contains(ConversationDisplay.LinkTarget(path))).ToList();
                if (questionFiles.Count > 0)
                    body.Children.Add(BuildConversationAttachments(message, () => BuildFeedbackResults(questionFiles), questionFiles.Count));
            }

            var actions = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
            var original = MakeActionButton("查看原回复", "#FFFFFF", "#1D4ED8", "#CBD5E1");
            original.Margin = new Thickness(0, 0, 0, 3);
            original.Click += delegate { OpenConversationOriginal(message); };
            actions.Children.Add(original);
            body.Children.Add(actions);
            var card = FollowPanel(body);
            card.Tag = message;
            card.BorderBrush = CreateBrush(ConversationColor(message.Author));
            card.BorderThickness = new Thickness(2, 1, 1, 1);
            if (!SystemParameters.HighContrast)
            {
                switch (message.Author)
                {
                    case "Codex": card.Background = CreateBrush("#F6F7FE"); break;
                    case "Gemini": card.Background = CreateBrush("#FFF7FB"); break;
                    case "WorkBuddy": card.Background = CreateBrush("#EFF6FF"); break;
                    case "DeepSeek": card.Background = CreateBrush("#F2F9FC"); break;
                    case "Dot": card.Background = CreateBrush("#F2FAF8"); break;
                }
            }
            return card;
        }

        private UIElement BuildConversationCardHeader(UIElement identity, ConversationMessage message, Button disclosure = null)
        {
            var header = new DockPanel();
            if (disclosure != null)
            {
                DockPanel.SetDock(disclosure, Dock.Right);
                header.Children.Add(disclosure);
            }
            string original = ConversationDisplay.OriginalMessageText(message);
            if (!message.ListenerNotice && !String.IsNullOrWhiteSpace(original))
            {
                string label = message.Author == "用户" && !message.IsCodexGeminiReturn ? "复制请求原文" : "复制全部回复";
                var copy = BuildConversationCopyButton(original, label, QueueConversationClipboardWrite);
                DockPanel.SetDock(copy, Dock.Right);
                header.Children.Add(copy);
            }
            header.Children.Add(identity);
            return header;
        }

        private Task<bool> QueueConversationClipboardWrite(string text)
        {
            _lastClipboardWrite = WriteConversationClipboard(_lastClipboardWrite, text);
            return _lastClipboardWrite;
        }

        private static async Task<bool> WriteConversationClipboard(Task previous, string text)
        {
            await previous.ConfigureAwait(false);
            var result = new TaskCompletionSource<bool>();
            var writer = new Thread(() => {
                try { Clipboard.SetText(text); result.SetResult(true); }
                catch (ExternalException) { result.SetResult(false); }
            }) { IsBackground = true, Name = "Workbench clipboard" };
            writer.SetApartmentState(ApartmentState.STA);
            writer.Start();
            return await result.Task.ConfigureAwait(false);
        }

        private Button BuildConversationCopyButton(string original, string label, Func<string, Task<bool>> writeClipboard, bool taskGroupStyle = false)
        {
            var button = taskGroupStyle ? TaskGroupButton("", "#FFFFFF", "#D3D8E0", "#43516A") : MakeActionButton("", "#FFFFFF", "#64748B", "#CBD5E1");
            button.Width = 26;
            button.Height = 24;
            if (taskGroupStyle) button.MinHeight = 24;
            button.Padding = new Thickness(0);
            button.Margin = new Thickness(6, 0, 0, 4);
            button.VerticalAlignment = VerticalAlignment.Top;
            button.ToolTip = label;
            AutomationProperties.SetName(button, label);
            var copyIcon = Geometry.Parse("M 5,4 V 3 Q 5,1.5 6.5,1.5 H 12 Q 13.5,1.5 13.5,3 V 8.5 Q 13.5,10 12,10 H 11 M 3,4 H 9.5 Q 11,4 11,5.5 V 12 Q 11,13.5 9.5,13.5 H 3 Q 1.5,13.5 1.5,12 V 5.5 Q 1.5,4 3,4 Z");
            var icon = new System.Windows.Shapes.Path { Data = copyIcon, Width = 14, Height = 14, Stretch = Stretch.Uniform,
                Stroke = SystemParameters.HighContrast ? SystemColors.ControlTextBrush : button.Foreground,
                StrokeThickness = 1.3, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round, IsHitTestVisible = false };
            button.Content = icon;
            var originalBackground = button.Background;
            var reset = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1500) };
            Action showCopy = delegate {
                reset.Stop();
                icon.Data = copyIcon;
                button.Background = originalBackground;
                button.ToolTip = label;
                AutomationProperties.SetItemStatus(button, "");
            };
            reset.Tick += delegate { showCopy(); };
            button.Unloaded += delegate { showCopy(); };
            bool copying = false;
            button.Click += async delegate {
                if (copying) return;
                copying = true;
                RecordWorkbenchInteraction();
                showCopy();
                bool copied;
                try { copied = await writeClipboard(original); }
                finally { copying = false; }
                if (_windowClosed) return;
                if (!copied)
                {
                    ShowBanner("剪贴板正在使用，请稍后复制。", true);
                    return;
                }
                icon.Data = Geometry.Parse("M 2,7.5 L 5.5,11 L 13,3.5");
                if (!SystemParameters.HighContrast) button.Background = CreateBrush(taskGroupStyle ? "#DFF5EB" : "#F1F3F6");
                button.ToolTip = "已复制";
                AutomationProperties.SetItemStatus(button, "已复制");
                reset.Stop();
                reset.Start();
            };
            return button;
        }

        private Button BuildReplyBodyDisclosure(string replyId, UIElement replyBody, Action renderBody, bool expandedByDefault = false)
        {
            var button = MakeActionButton("", "#FFFFFF", "#475569", "#CBD5E1");
            button.Width = 26;
            button.Height = 24;
            button.Padding = new Thickness(0);
            button.Margin = new Thickness(6, 0, 0, 4);
            button.VerticalAlignment = VerticalAlignment.Top;
            var triangle = new System.Windows.Shapes.Path { Width = 10, Height = 10, Stretch = Stretch.Uniform,
                Fill = SystemParameters.HighContrast ? SystemColors.ControlTextBrush : button.Foreground,
                IsHitTestVisible = false };
            button.Content = triangle;
            var overrides = expandedByDefault ? _collapsedWorkBuddyReplies : _expandedReplyBodies;
            bool collapsedByDefault = !expandedByDefault;
            bool collapsed = overrides.Contains(replyId) ? !collapsedByDefault : collapsedByDefault;
            Action update = delegate {
                if (!collapsed) renderBody();
                replyBody.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
                triangle.Data = Geometry.Parse(collapsed ? "M 2,1 L 9,5 L 2,9 Z" : "M 1,2 L 9,2 L 5,9 Z");
                var label = collapsed ? "展开回复正文" : "折叠回复正文";
                button.ToolTip = label;
                AutomationProperties.SetName(button, label);
                AutomationProperties.SetItemStatus(button, collapsed ? "已折叠" : "已展开");
            };
            button.Click += delegate {
                collapsed = !collapsed;
                if (replyId != null)
                {
                    if (collapsed == collapsedByDefault) overrides.Remove(replyId);
                    else overrides.Add(replyId);
                }
                update();
            };
            update();
            return button;
        }

        private HashSet<Uri> AddConversationReplyFiles(Panel body, ConversationMessage message, ConversationDisplay display)
        {
            var seen = new HashSet<Uri>();
            if (message.ReplyFile != null)
            {
                var archive = ConversationDisplay.LinkTarget(message.ReplyFile);
                if (archive != null) seen.Add(archive);
            }
            var artifacts = new Dictionary<Uri, CodexArtifact>();
            foreach (var artifact in message.CodexArtifacts ?? new CodexArtifact[0])
            {
                var uri = ConversationDisplay.LinkTarget(artifact.Path);
                if (uri != null && !artifacts.ContainsKey(uri)) artifacts.Add(uri, artifact);
            }
            Action<Uri> addFile = link => {
                if (link == null || !seen.Add(link)) return;
                CodexArtifact artifact;
                artifacts.TryGetValue(link, out artifact);
                body.Children.Add(BuildStageFileButton(link, artifact, replyFile: true));
            };
            var result = message.Result;
            if (result != null)
            {
                string relayImage = result.Status == Coordination.Resolved ? null : RelayResultImage(result);
                foreach (var path in ResultPaths(result, relayImage, includeReply: false))
                    addFile(ConversationDisplay.LinkTarget(path));
            }
            foreach (var path in message.DisplayFiles ?? new string[0]) addFile(ConversationDisplay.LinkTarget(path));
            if (message.VerifiedGeminiReply)
                foreach (var path in message.LocalGeminiFiles ?? new string[0])
                {
                    if (!File.Exists(path)) continue;
                    AddGeminiGeneratedImagePreview(body, path);
                    addFile(ConversationDisplay.LinkTarget(path));
                }
            if (message.GeminiArtifactNeedsOriginal && message.VerifiedGeminiReply)
                body.Children.Add(FollowText(GeminiHistoryCheck.Pending(message), "#64748B"));
            foreach (var link in display.Links) addFile(link);
            foreach (var link in artifacts.Keys) addFile(link);
            return seen;
        }

        private static void AddGeminiGeneratedImagePreview(Panel panel, string path, Action<Image> configure = null)
        {
            if (!new[] { ".png", ".jpg", ".gif", ".webp" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) return;
            try
            {
                var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 720;
                bitmap.UriSource = new Uri(path, UriKind.Absolute);
                bitmap.EndInit();
                bitmap.Freeze();
                var image = new Image { Source = bitmap, MaxWidth = 720, MaxHeight = 400,
                    Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 6, 0, 0) };
                if (configure != null) configure(image);
                panel.Children.Add(image);
            }
            catch (IOException) { }
            catch (NotSupportedException) { }
            catch (ArgumentException) { }
            catch (System.Runtime.InteropServices.COMException) { }
        }

        private Button BuildConversationReference(ConversationMessage reference)
        {
            string title = "引用 " + reference.Author;
            string clock = FormatConversationClock(reference.RecordedAt, reference.ObservedOnly);
            var jump = MakeActionButton("", "#F5F8FF", "#1D4ED8", "#CBD5E1");
            jump.Height = Double.NaN;
            jump.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            jump.Padding = new Thickness(9, 6, 9, 6);
            jump.Margin = new Thickness(0, 0, 0, 6);
            var heading = new DockPanel();
            var action = FollowCompact("查看原回复", 11.5, "#1D4ED8");
            action.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(action, Dock.Right);
            heading.Children.Add(action);
            var identity = new WrapPanel();
            var author = FollowCompact(title, 12, ConversationColor(reference.Author));
            author.FontWeight = FontWeights.SemiBold;
            author.Margin = new Thickness(0, 0, 6, 0);
            identity.Children.Add(author);
            identity.Children.Add(FollowCompact(clock, 11.5, "#64748B"));
            heading.Children.Add(identity);

            var preview = FollowCompact(SharedConversation.Abbreviate(reference.Author == "用户" ? ConversationQuestionText(reference) :
                ConversationDisplay.Reply(reference.Text, reference.Author).Text, 96), 12, "#334155");
            preview.Margin = new Thickness(0, 3, 0, 0);
            var content = new StackPanel();
            content.Children.Add(heading);
            content.Children.Add(preview);
            jump.Content = content;
            jump.ToolTip = preview.Text;
            AutomationProperties.SetName(jump, title + " · 查看原回复 · " + clock + " · " + preview.Text);
            jump.Click += delegate { OpenConversationOriginal(reference); };
            return jump;
        }

        private void OpenConversationOriginal(ConversationMessage message, string sourceWork = null)
        {
            var detail = new StackPanel { Margin = new Thickness(0, 0, 8, 6) };
            detail.Children.Add(FollowHeading(message.Author));
            detail.Children.Add(FollowCompact(FormatConversationClock(message.RecordedAt, message.ObservedOnly) + " · 北京时间", 11.5, "#475569"));
            if (message.IsCodexGeminiReturn)
                detail.Children.Add(ConversationMarkdownBody(ConversationQuestionText(message), "Codex", "原始消息正文"));
            else if (message.Author == "用户")
                detail.Children.Add(ConversationSelectableText(ConversationQuestionText(message), "原始消息正文"));
            else
            {
                string markdown = String.IsNullOrWhiteSpace(message.Markdown) ? message.Text : message.Markdown;
                var display = ConversationDisplay.Reply(markdown, message.Author);
                detail.Children.Add(ConversationMarkdownBody(markdown, message.Author, "原始消息正文"));
                AddConversationReplyFiles(detail, message, display);
            }
            if (!String.IsNullOrWhiteSpace(message.Source))
            {
                var source = MakeActionButton("打开原生对话", "#FFFFFF", "#1D4ED8", "#CBD5E1");
                source.HorizontalAlignment = HorizontalAlignment.Left;
                source.Click += delegate { OpenConversationSource(message.Source,sourceWork); };
                detail.Children.Add(source);
            }
            ShowFollowDetail("原始消息", ConversationScroll(detail, "原始消息滚动区域"));
        }

        private async void OpenConversationSource(string source, string sourceWork = null)
        {
            const string codexPrefix = "codex://threads/";
            Guid thread;
            if (source.StartsWith(codexPrefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(source.Substring(codexPrefix.Length), "D", out thread))
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(source) { UseShellExecute = true }); }
                catch (Exception error) { ShowBanner(error.Message, true); }
            }
            else if (source.StartsWith("workbuddy://chat/", StringComparison.Ordinal))
            {
                try
                {
                    string selected = sourceWork ?? _conversationViewWork;
                    if (String.IsNullOrEmpty(selected)) throw new InvalidDataException("请从原工作打开 WorkBuddy 对话。");
                    await Task.Run(() => _services.Coordination.OpenBoundWebSource(WorkBuddyHistory.Provider,source,selected));
                }
                catch (Exception error) { ShowBanner(error.Message, true); }
            }
            else if (source == "codex://dots")
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(source) { UseShellExecute = true }); }
                catch (Exception error) { ShowBanner(error.Message, true); }
            }
            else
            {
                string target;
                var provider = WorkBindings.WebSourceProvider(source,out target);
                if (provider == null || sourceWork == null) { UseWorkLink(source,true); return; }
                try { await Task.Run(() => _services.Coordination.OpenBoundWebSource(provider,target,sourceWork)); }
                catch (Exception error) { ShowBanner(error.Message,true); }
            }
        }

        private void OpenGeminiDeliveryQueue(string workId)
        {
            var page = new StackPanel();
            var hero = new DockPanel { LastChildFill = true };
            var icon = GeminiStackIllustration();
            icon.Margin = new Thickness(0, 0, 18, 0);
            DockPanel.SetDock(icon, Dock.Left);
            hero.Children.Add(icon);
            var summary = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            summary.Children.Add(FollowHeading("Gemini 消息栈"));
            var status = FollowCompact("", 12.5, "#475569");
            status.TextWrapping = TextWrapping.Wrap;
            status.Margin = new Thickness(0, 6, 0, 0);
            summary.Children.Add(status);
            var legend = new WrapPanel { Margin = new Thickness(0, 9, 0, 0) };
            legend.Children.Add(DeliverySourceLabel("用户", false));
            legend.Children.Add(DeliverySourceLabel("Codex", true));
            summary.Children.Add(legend);
            hero.Children.Add(summary);
            var heroCard = FollowPanel(hero);
            heroCard.Margin = new Thickness(0, 0, 0, 16);
            heroCard.Padding = new Thickness(18, 13, 18, 13);
            page.Children.Add(heroCard);

            var rows = new StackPanel { Margin = new Thickness(0, 5, 0, 12) };
            var stack = new Grid();
            stack.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
            stack.ColumnDefinitions.Add(new ColumnDefinition());
            var rail = new StackPanel { Margin = new Thickness(0, 7, 6, 0) };
            var top = FollowCompact("栈顶", 11.5, "#475569");
            top.FontWeight = FontWeights.SemiBold;
            rail.Children.Add(top);
            rail.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M 9,2 V 32 M 3,25 L 9,32 L 15,25"),
                Stroke = CreateBrush("#94A3B8"), StrokeThickness = 1.5, Margin = new Thickness(1, 8, 0, 0) });
            stack.Children.Add(rail);
            Grid.SetColumn(rows, 1);
            stack.Children.Add(rows);
            page.Children.Add(stack);

            var historyRows = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            var history = new Expander { Header = "最近已处理", Content = historyRows, Margin = new Thickness(0, 4, 0, 0) };
            page.Children.Add(history);
            var relay = _services.Gemini;
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
            var clocks = new List<Action<DateTimeOffset>>();
            var nextExpiry = DateTimeOffset.MaxValue;
            string last = null;
            Action refresh = delegate {
                GeminiQueueSnapshot queue;
                try { queue = relay.ReadGeminiQueue(workId); }
                catch (IOException ex) { status.Text = "队列读取失败，稍后重试。 " + ex.Message; return; }
                catch (InvalidDataException ex) { status.Text = "队列读取失败，稍后重试。 " + ex.Message; return; }
                catch (InvalidOperationException ex) { status.Text = "队列读取失败，稍后重试。 " + ex.Message; return; }
                var active = queue.Messages.Where(row => row.InStack).ToList();
                nextExpiry = active.Select(row => {
                    DateTimeOffset deadline;
                    return SharedConversation.TryBeijingTime(row.ExpiresAt, out deadline) ? deadline : DateTimeOffset.MaxValue;
                }).DefaultIfEmpty(DateTimeOffset.MaxValue).Min();
                status.Text = active.Count + " 条在栈 · 用户优先，同类后进先出\n未送达保留 15 分钟，已送达等回复归集后离栈" +
                    (queue.GeminiUrl == null ? "\n本工作没有专用 Gemini 原对话" : "");
                var key = serializer.Serialize(queue.Messages);
                if (last == key) return;
                last = key;
                clocks.Clear();
                rows.Children.Clear();
                historyRows.Children.Clear();
                rail.Visibility = active.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                stack.ColumnDefinitions[0].Width = new GridLength(active.Count == 0 ? 0 : 60);
                if (active.Count == 0) rows.Children.Add(FollowPanel(FollowText("当前没有等待投递或回复的消息。")));
                for (int i = 0; i < active.Count; i++)
                {
                    var row = active[i];
                    var card = GeminiStackCard(row, row.Id == queue.NextSendId, clocks);
                    card.Margin = new Thickness(Math.Min(i, 3) * 5, 0, 0, 8);
                    rows.Children.Add(card);
                }
                foreach (var row in queue.Messages.Where(row => !row.InStack))
                    historyRows.Children.Add(GeminiStackCard(row, false, clocks));
                history.Visibility = historyRows.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            };
            var dialog = CreateFollowDetail("Gemini 消息栈", page, null, null);
            dialog.Width = 770;
            dialog.Height = 650;
            dialog.Owner = this;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            var nextRead = DateTimeOffset.UtcNow;
            timer.Tick += delegate {
                var now = DateTimeOffset.UtcNow;
                if (now >= nextRead || now >= nextExpiry)
                {
                    refresh();
                    nextRead = now.AddSeconds(4);
                }
                foreach (var clock in clocks) clock(now);
            };
            dialog.Closed += delegate { timer.Stop(); };
            refresh();
            timer.Start();
            dialog.ShowDialog();
        }

        private static FrameworkElement GeminiStackIllustration()
        {
            var layers = new Canvas { Width = 117, Height = 86 };
            var blue = SystemParameters.HighContrast ? SystemColors.HighlightBrush : CreateBrush("#C7DDF9");
            var gray = SystemParameters.HighContrast ? SystemColors.ControlBrush : CreateBrush("#E1E6EE");
            var outline = SystemParameters.HighContrast ? SystemColors.WindowTextBrush : CreateBrush("#647B98");
            layers.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M 9 57 L 57 32 L 108 57 L 57 82 Z"),
                Fill = blue, Stroke = outline, StrokeThickness = 1.4, StrokeLineJoin = PenLineJoin.Round });
            layers.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M 9 43 L 57 18 L 108 43 L 57 68 Z"),
                Fill = gray, Stroke = outline, StrokeThickness = 1.4, StrokeLineJoin = PenLineJoin.Round });
            layers.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M 9 29 L 57 4 L 108 29 L 57 54 Z"),
                Fill = SystemParameters.HighContrast ? SystemColors.WindowBrush : CreateBrush("#F1F4F8"),
                Stroke = outline, StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round });
            layers.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M 28 29 L 58 14 L 88 29 L 58 44 Z"),
                Stroke = outline, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 2, 3 } });
            return layers;
        }

        private Border DeliverySourceLabel(string label, bool codex)
        {
            var text = FollowCompact(label, 11.5, codex ? "#214C92" : "#3F4B5D");
            text.FontWeight = FontWeights.SemiBold;
            return new Border { Child = text, CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 3, 7, 3),
                Margin = new Thickness(0, 0, 6, 0), Background = SystemParameters.HighContrast ? SystemColors.ControlBrush :
                    CreateBrush(codex ? "#D9EAFF" : "#E8EDF4") };
        }

        private Border GeminiStackCard(GeminiQueueRow row, bool next, List<Action<DateTimeOffset>> clocks)
        {
            bool codex = row.Origin == "Codex 回传";
            var body = new StackPanel();
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
            DateTimeOffset deadline;
            if (row.InStack && SharedConversation.TryBeijingTime(row.ExpiresAt, out deadline))
            {
                var countdown = FollowCompact("", 15, codex ? "#214C92" : "#334155");
                countdown.FontFamily = new FontFamily("Consolas");
                countdown.FontWeight = FontWeights.SemiBold;
                countdown.Margin = new Thickness(8, 0, 0, 0);
                DockPanel.SetDock(countdown, Dock.Right);
                header.Children.Add(countdown);
                Action<DateTimeOffset> tick = now => {
                    int seconds = Math.Max(0, (int)Math.Ceiling((deadline - now).TotalSeconds));
                    countdown.Text = (seconds / 60).ToString("00") + ":" + (seconds % 60).ToString("00");
                    AutomationProperties.SetName(countdown, "剩余 " + countdown.Text);
                };
                clocks.Add(tick);
                tick(DateTimeOffset.UtcNow);
            }
            var identity = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            identity.Children.Add(DeliverySourceLabel(codex ? "Codex" : "用户", codex));
            var heading = FollowCompact(next ? "下一条 · " + row.State :
                row.Position.HasValue ? "第 " + row.Position + " 位 · " + row.State : row.State, 13, "#334155");
            heading.FontWeight = FontWeights.SemiBold;
            heading.VerticalAlignment = VerticalAlignment.Center;
            identity.Children.Add(heading);
            header.Children.Add(identity);
            body.Children.Add(header);
            if (!String.IsNullOrWhiteSpace(row.Text)) body.Children.Add(FollowText(row.Text));
            DateTimeOffset started;
            if (row.Progress != null && SharedConversation.TryBeijingTime(row.Progress.At, out started))
            {
                var step = FollowCompact("", 11.5, "#334155");
                step.TextWrapping = TextWrapping.Wrap;
                step.Margin = new Thickness(0, 5, 0, 0);
                string description = row.Progress.Attachment == 0 ? row.Progress.Step :
                    "附件 " + row.Progress.Attachment + "/" + row.Progress.Attachments + " · " + row.Progress.Step;
                bool active = row.InStack && row.ReceiptId == null &&
                    (row.State == "正在准备发送" || row.ClaimAt != null);
                Action<DateTimeOffset> tick = now => {
                    long seconds = Math.Max(0, (long)(now - started).TotalSeconds);
                    step.Text = active ? description + " · 已停留 " + (seconds / 60).ToString("00") + ":" +
                        (seconds % 60).ToString("00") : "最近步骤 · " + description;
                };
                if (active) clocks.Add(tick);
                tick(DateTimeOffset.UtcNow);
                body.Children.Add(step);
            }
            var detail = new[] {
                row.EnqueuedAt == null ? null : "入队 " + FormatConversationClock(row.EnqueuedAt, false),
                row.Reason, row.LatestCheck == null || row.LatestCheck.Detail == row.Reason ? null : row.LatestCheck.Detail,
                row.ReceiptId == null ? null : "回执 " + row.ReceiptId
            };
            var metadata = FollowCompact(String.Join(" · ", detail.Where(value => value != null)), 11.5, "#64748B");
            metadata.TextWrapping = TextWrapping.Wrap;
            metadata.Margin = new Thickness(0, 5, 0, 0);
            body.Children.Add(metadata);
            var card = FollowPanel(body);
            card.Margin = new Thickness(0, 0, 0, 7);
            card.Padding = new Thickness(12, 9, 12, 9);
            card.ToolTip = row.Id;
            if (!SystemParameters.HighContrast)
            {
                card.Background = CreateBrush(codex ? "#EDF5FF" : "#F1F3F6");
                card.BorderBrush = CreateBrush(next ? "#6B90C6" : codex ? "#ACCAF0" : "#CDD5DF");
            }
            return card;
        }

        private void OpenConversationSettings(WorkEvent work)
        {
            try
            {
                var binding = _services.Conversation.Binding(work.WorkId);
                var body = new StackPanel();
                body.Children.Add(BuildWorkListeningSettings(work.WorkId));
                var enable = MakeActionButton("启用本工作后台归集", "#EFF6FF", "#1D4ED8", "#CBD5E1");
                enable.HorizontalAlignment = HorizontalAlignment.Left;
                enable.Click += delegate {
                    try
                    {
                        if (!_services.UsesDemoData)
                        {
                            _services.Conversation.Authorize(work.WorkId);
                            _services.Conversation.EnableBackground();
                        }
                        ShowBanner("已启用后台归集。Gemini 随工作台回执同步。", false);
                    }
                    catch (Exception error) { ShowBanner(error.Message, true); }
                };
                body.Children.Add(enable);
                if (!_services.UsesDemoData && _services.Coordination.WebUrlFor(work.WorkId, "Gemini") != null)
                {
                    var target = _services.Coordination.WebUrlFor(work.WorkId, "Gemini");
                    string[] browserChoices = { "跟随全局默认", "日常 Chrome", "专用 Chrome" };
                    var routeChoice = _services.Conversation.GeminiBrowserRouteOverride(work.WorkId, target);
                    int savedRoute = routeChoice == true ? 1 : routeChoice == false ? 2 : 0;
                    var routeGrid = NewModelGrid();
                    var browser = ModelChoice(routeGrid, "本工作使用的 Gemini 浏览器", browserChoices, browserChoices[savedRoute]);
                    var route = FollowText("");
                    Action showEffectiveBrowser = delegate {
                        var actual = _services.Conversation.PrefersDailyGemini(work.WorkId, target) ? browserChoices[1] : browserChoices[2];
                        route.Text = savedRoute == 0 ? "跟随全局默认 · " + actual : "本工作已指定 · " + actual;
                    };
                    showEffectiveBrowser();
                    browser.SelectionChanged += async delegate {
                        var selected = browser.SelectedIndex;
                        if (selected < 0 || selected == savedRoute) return;
                        browser.IsEnabled = false;
                        try
                        {
                            if (_services.Coordination.WebUrlFor(work.WorkId, "Gemini") != target)
                                throw new InvalidDataException("Gemini 绑定有变化，请重新打开归集设置。");
                            await Task.Run(() => _services.Conversation.SetGeminiBrowserRoute(work.WorkId,
                                selected == 0 ? (bool?)null : selected == 1));
                            savedRoute = selected;
                            showEffectiveBrowser();
                        }
                        catch (Exception error)
                        {
                            browser.SelectedIndex = savedRoute;
                            ShowBanner(error.Message, true);
                        }
                        finally { browser.IsEnabled = true; }
                    };
                    body.Children.Add(routeGrid);
                    body.Children.Add(route);
                    bool dailyBackup = !_services.UsesMemberChrome;
                    var connect = MakeActionButton(dailyBackup ? "连接日常 Chrome" : "连接 Gemini 浏览器", "#EFF6FF", "#1D4ED8", "#CBD5E1");
                    connect.HorizontalAlignment = HorizontalAlignment.Left;
                    var connection = FollowText(dailyBackup
                        ? "请先在日常 Chrome 打开本工作的原对话，再主动连接。同一连接也可用于未切换工作的后备投递。"
                        : "先在日常 Chrome 打开本工作原对话。首次连接时，在授权页选中该标签。");
                    connect.Click += async delegate {
                        connect.IsEnabled = false;
                        connection.Text = "正在连接。若 Chrome 显示授权页，请选中本工作的 Gemini 原对话并确认。";
                        try
                        {
                            await System.Threading.Tasks.Task.Run(() => _services.ConnectMemberGemini(work.WorkId));
                            connection.Text = dailyBackup ? "日常 Chrome 后备已连接。" : "已连接绑定原页并核对网页模型。";
                        }
                        catch (Exception error) { connection.Text = error.Message; }
                        finally { connect.IsEnabled = true; }
                    };
                    body.Children.Add(connect);
                    body.Children.Add(connection);
                }
                foreach (var row in binding.Contacts.Where(c => SharedConversation.IsAgent(c.Agent)))
                {
                    body.Children.Add(FollowHeading(row.Agent + " · " + row.Status));
                    if (row.Target == null) continue;
                    if (row.Dedicated) continue;
                    var start = new TextBox { Margin = new Thickness(0, 4, 0, 4), MaxLength = 200 };
                    AutomationProperties.SetName(start, row.Agent + " 起始消息 ID 或一段唯一原文");
                    start.ToolTip = "可从原生会话复制起始消息里一段唯一原文。";
                    body.Children.Add(start);
                    var save = MakeActionButton("保存归集起点", "#FFFFFF", "#1D4ED8", "#CBD5E1");
                    save.HorizontalAlignment = HorizontalAlignment.Left;
                    save.Click += delegate {
                        try { _services.Conversation.SetStart(work.WorkId, row.Agent, start.Text); ShowBanner("已保存归集起点。", false); }
                        catch (Exception error) { ShowBanner(error.Message, true); }
                    };
                    body.Children.Add(save);
                }
                ShowFollowDetail("对话归集设置", body);
            }
            catch (Exception error) { ShowBanner(error.Message, true); }
        }

        private void CancelQueuedSharedDraft(ComposerState composer)
        {
            if (composer.QueuedBody == null || composer.Body.Text == composer.QueuedBody) return;
            composer.QueuedWork = composer.QueuedBody = composer.QueuedReference = null;
            if (composer.AnswerReady != null) composer.AnswerReady.Visibility = Visibility.Collapsed;
            SetHandoffNotice(composer, null);
        }

        private void CheckQueuedSharedDraft(ComposerState composer)
        {
            if (composer.ThreadRoot != null || composer.QueuedBody == null || composer.Checking || composer.Sending || composer.Work == null ||
                composer.Work.WorkId != composer.QueuedWork || composer.Body.Text != composer.QueuedBody) return;
            Dispatcher.BeginInvoke(new Action(async delegate {
                if (composer.QueuedBody != null && !composer.Sending) await SendSharedQuestion(composer, false);
            }));
        }

        private async Task SendSharedQuestion(ComposerState composer, bool allowReady)
        {
            if (composer.Checking || composer.Sending || composer.Work == null) return;
            var work = composer.Work;
            string body = composer.Body.Text;
            string root = composer.ThreadRoot;
            string recipient = SharedComposerRecipient(composer);
            string selectedRecipient = composer.Recipient;
            var draftFiles = composer.Files.ToArray();
            bool dotReply = root != null && recipient == "Dot";
            if (!dotReply && !SharedConversation.IsAgent(recipient)) return;
            string target = null;
            composer.Checking = true;
            try
            {
                var route = dotReply ? null : _services.Conversation.Binding(work.WorkId).Contacts.Single(c => c.Agent == recipient);
                target = route == null ? null : route.Target;
                if (target == null && recipient == "Gemini")
                {
                    composer.Sending = true;
                    SyncComposerSend(composer);
                    await PrepareGeminiForWork(work.WorkId, true);
                    return;
                }
                if (!dotReply && !_services.Conversation.CanCollect(work.WorkId, route))
                {
                    SetHandoffNotice(composer, "请先绑定这项工作的 " + recipient + " 专属对话，或在「归集设置」中指定同一对话的起点。");
                    return;
                }
                bool external = !dotReply && recipient != "Codex";
                if (external && recipient == selectedRecipient && !CheckDraftWebTarget(composer, target)) return;
                bool geminiDiscussion = recipient == "Gemini";
                var threadPlan = root == null ? (recipient == "DeepSeek" ? SharedConversation.BodyOnlyWebPlan(recipient, null) :
                    _services.Conversation.GeminiDirectPlan(work.WorkId, null, body, recipient, geminiDiscussion)) :
                    await Task.Run(() => _services.Conversation.PlanThreadReply(work, root, body, recipient, external));
                if (composer.Work == null || composer.Work.WorkId != work.WorkId || composer.Body.Text != body ||
                    composer.ThreadRoot != root || composer.Recipient != selectedRecipient) return;
                if (geminiDiscussion && (threadPlan == null || threadPlan.GeminiReplyTarget != target))
                {
                    SetHandoffNotice(composer, "Gemini 对话绑定已更新，请核对发送目标。");
                    return;
                }
                string picked = composer.QueuedWork == work.WorkId && composer.QueuedBody == body ? composer.QueuedReference : null;
                var plan = threadPlan ?? await Task.Run(() => _services.Conversation.Plan(work, body, recipient, picked, allowReady, limitToBudget: recipient != "Codex"));
                if (plan.Candidates.Count > 1 && plan.WaitReason == null)
                {
                    string choice = ChooseConversationReference(plan.Candidates);
                    if (choice == null) return;
                    picked = choice;
                    plan = await Task.Run(() => _services.Conversation.Plan(work, body, recipient, choice, allowReady, limitToBudget: recipient != "Codex"));
                }
                if (composer.Work == null || composer.Work.WorkId != work.WorkId || composer.ThreadRoot != root ||
                    composer.Body.Text != body || composer.Recipient != selectedRecipient || !composer.Files.SequenceEqual(draftFiles)) return;
                if (plan.WaitReason != null)
                {
                    composer.QueuedWork = work.WorkId;
                    composer.QueuedBody = body;
                    composer.QueuedReference = picked;
                    SetHandoffNotice(composer, plan.WaitReason);
                    composer.AnswerReady.Visibility = Visibility.Visible;
                    return;
                }

                composer.QueuedWork = composer.QueuedBody = composer.QueuedReference = null;
                composer.AnswerReady.Visibility = Visibility.Collapsed;
                var reference = plan.Candidates.SingleOrDefault();
                if (reference != null)
                    SetHandoffNotice(composer, "引用 " + reference.Author + " · " + SharedConversation.Abbreviate(reference.Text, 72));
                string title = GetHandoffTitle(body);
                var files = draftFiles.Concat(plan.Attachments).GroupBy(f => f.SourcePath ?? ("draft:" + f.Name),
                    StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
                composer.Sending = true;
                composer.Frame.IsEnabled = false;
                SyncComposerSend(composer);
                string ticket = await Task.Run(() => _services.Conversation.Register(work, plan, body, title, files, target));
                if (composer.Work != null && composer.Work.WorkId == work.WorkId && composer.ThreadRoot == root)
                {
                    composer.Body.Clear();
                    composer.Files.Clear();
                    RefreshHandoffFiles(composer);
                    if (root == null) _historyReplyModel = null;
                    if (root != null)
                    {
                        _conversationReplyFilter = "全部";
                        _scrollToNewThreadReply = HandoffDraftKey(work, root);
                    }
                }
                else _handoffDrafts.Remove(HandoffDraftKey(work, root));
                RefreshView();
                try
                {
                    if (recipient == "Codex") await Task.Run(() => _services.Coordination.Notify(ticket));
                    else if (!dotReply) await QueueWeb(ticket, recipient);
                    if (root == null) ShowBanner(reference == null ? "已登记交接" : "已登记交接 · 引用 " + reference.Author + " 的回复", false);
                }
                catch (Exception error) { ShowBanner("请求已保存，投递待核对。" + error.Message, true); }
            }
            catch (Exception error) { SetHandoffNotice(composer, "草稿已保留。" + error.Message); }
            finally
            {
                composer.Checking = false;
                composer.Sending = false;
                composer.Frame.IsEnabled = true;
                SyncComposerSend(composer);
            }
        }

        private string ChooseConversationReference(List<ConversationMessage> candidates)
        {
            var picker = new Window { Owner = this, Title = "确认引用哪条回复", Width = 620, Height = 410,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = FontFamily };
            string selected = null;
            var list = new StackPanel { Margin = new Thickness(14) };
            foreach (var item in candidates)
            {
                var pick = MakeActionButton(item.Author + " · " + SharedConversation.Abbreviate(item.Text, 125),
                    "#FFFFFF", "#1D4ED8", "#CBD5E1");
                pick.Height = Double.NaN;
                pick.Content = FollowText((string)pick.Content);
                pick.Margin = new Thickness(0, 0, 0, 6);
                pick.Click += delegate { selected = item.Id; picker.DialogResult = true; };
                list.Children.Add(pick);
            }
            picker.Content = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            picker.ShowDialog();
            return selected;
        }
    }
}
