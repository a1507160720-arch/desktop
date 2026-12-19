using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace DailyWorkDesk
{
    public partial class MainWindow : Window
    {

        private readonly ComposerState primaryComposer = new ComposerState();
        private readonly ComposerState threadComposer = new ComposerState { IsThread = true };

        private sealed class ComposerState
        {
            internal Border Frame, Context;
            internal TextBox Body;
            internal Button Send, Unlink, AnswerReady, ReuseMessageImage;
            internal TextBlock TransportHint, TitleHint, ContextTitle, Notice, WorkBuddyReceipt;
            internal WrapPanel FileTiles, MentionChips;
            internal CheckBox ShareAttachments;
            internal Popup MentionPopup;
            internal WorkEvent Work;
            internal string ThreadRoot, Recipient, WebTarget, WorkBuddyTarget, WorkBuddyOriginal, QueuedWork, QueuedBody, QueuedReference;
            internal bool IsThread, IsAssistantChat, IsTaskGroup, Sending, Checking, EnterSends, ComposingText, HasCurrentMessageImage;
            internal string AssistantRecipient;
            internal UIElement GroupRecipients;
            internal Func<string> GroupSendText;
            internal int GroupDraftVersion;
            internal Func<bool> CanSubmit;
            internal Func<Task> Submit;
            internal int MentionStart = -1, MentionEnd;
            internal string[] SentHistory = new string[0], RecalledHistory;
            internal string HistoryDraft;
            internal int HistoryIndex, HistoryDraftCaret;
            internal bool ApplyingHistory;
            internal Action RenderMentionMatches;
            internal Func<Key, ModifierKeys, bool> HandleMentionKeys;
            internal readonly Dictionary<string, RadioButton> Recipients = new Dictionary<string, RadioButton>();
            internal readonly List<RequestFileDraft> Files = new List<RequestFileDraft>();
            internal readonly Dictionary<string, string> MentionedWork = new Dictionary<string, string>();
        }

        private readonly Dictionary<string, HandoffDraft> _handoffDrafts = new Dictionary<string, HandoffDraft>(StringComparer.Ordinal);

        private sealed class HandoffDraft
        {
            internal string Body, Recipient;
            internal RequestFileDraft[] Files;
            internal KeyValuePair<string, string>[] Mentions;
        }

        private Border BuildComposer(ComposerState composer)
        {
            bool custom = composer.IsAssistantChat || composer.IsTaskGroup;
            var frame = new Border { Background = Brushes.White, BorderBrush = CreateBrush("#B4C9E4"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(PanelRadius),
                Padding = new Thickness(12, 7, 12, 7), Margin = composer.IsThread || custom ? new Thickness(0) : new Thickness(18, 4, 18, 9),
                Visibility = composer.IsThread || custom ? Visibility.Visible : Visibility.Collapsed };
            var body = new StackPanel();
            composer.Frame = frame;
            if (composer.IsTaskGroup)
            {
                frame.Background = CreateBrush("#FFFFFF");
                frame.BorderBrush = CreateBrush("#D4D2E2");
                frame.CornerRadius = new CornerRadius(11);
            }
            AutomationProperties.SetName(frame, composer.IsTaskGroup ? "T3code 群聊输入区" : composer.IsAssistantChat ? "工作助手输入区" : composer.IsThread ? "留言追问" : "新对话输入区");
            frame.Child = body;

            var contextRow = new Grid { Margin = new Thickness(0, 0, 0, 7),
                Visibility = custom ? Visibility.Collapsed : Visibility.Visible };
            contextRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            contextRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            composer.Context = new Border { Background = CreateBrush("#EFF6FF"), BorderBrush = CreateBrush("#BFDBFE"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 0, 3, 0),
                HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
            var contextPill = new DockPanel();
            composer.Context.Child = contextPill;
            var unlink = MakeActionButton("×", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            composer.Unlink = unlink;
            unlink.Height = 23;
            unlink.BorderThickness = new Thickness(0);
            unlink.Padding = new Thickness(5, 0, 5, 0);
            unlink.ToolTip = "取消关联工作";
            AutomationProperties.SetName(unlink, "取消关联工作");
            unlink.Click += delegate { ActivateHandoffDraft(composer, null, null, null); };
            DockPanel.SetDock(unlink, Dock.Right);
            contextPill.Children.Add(unlink);
            composer.ContextTitle = new TextBlock { Foreground = CreateBrush("#1E40AF"),
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 5, 0),
                FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            contextPill.Children.Add(composer.ContextTitle);
            contextRow.Children.Add(composer.Context);
            composer.TitleHint = new TextBlock { Text = "首行自动作为标题", Foreground = CreateBrush("#64748B"),
                FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            Grid.SetColumn(composer.TitleHint, 1);
            contextRow.Children.Add(composer.TitleHint);
            body.Children.Add(contextRow);

            string assistantRecipient = composer.AssistantRecipient ?? "Codex";
            var recipients = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
            var recipientCaption = new TextBlock { Text = composer.IsThread ? "追问" : "发给", VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, composer.IsThread ? 6 : 10, 3) };
            recipients.Children.Add(recipientCaption);
            foreach (string name in composer.IsTaskGroup ? new string[0] : composer.IsAssistantChat ? new[] { assistantRecipient } :
                DispatchQueue.Destinations)
            {
                var pill = BuildRecipientPill(composer, name);
                composer.Recipients.Add(name, pill);
                recipients.Children.Add(pill);
            }
            if (composer.IsAssistantChat)
            {
                composer.Recipient = assistantRecipient;
                composer.Recipients[assistantRecipient].IsChecked = true;
            }
            body.Children.Add(composer.GroupRecipients ?? recipients);

            composer.Body = new TextBox { AcceptsReturn = true, MaxLength = 4000, MinHeight = composer.IsThread ? 46 : 54, MaxHeight = 182,
                TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(8, 6, 8, 6), BorderBrush = CreateBrush(WorkSurfaceOutline),
                Margin = new Thickness(0, 0, 0, 7) };
            if (composer.IsTaskGroup)
            {
                composer.Body.Background = CreateBrush("#FFFFFF");
                composer.Body.Foreground = CreateBrush(WorkspacePalette.Ink);
                composer.Body.CaretBrush = CreateBrush(WorkspacePalette.AccentText);
                composer.Body.BorderBrush = Brushes.Transparent;
                composer.Body.BorderThickness = new Thickness(0);
                composer.Body.Padding = new Thickness(2,7,3,6);
                composer.Body.IsKeyboardFocusWithinChanged += delegate {
                    frame.BorderBrush=CreateBrush(composer.Body.IsKeyboardFocusWithin?WorkspacePalette.Accent:"#D4D2E2");
                };
            }
            AutomationProperties.SetName(composer.Body, composer.IsAssistantChat ? assistantRecipient + " 输入框" : "输入交接要求");
            composer.Body.TextChanged += delegate(object sender, TextChangedEventArgs args)
            {
                if (!composer.ApplyingHistory)
                {
                    composer.RecalledHistory = null;
                    if (!custom) UpdateMentionText(composer, args);
                }
                SyncComposerSend(composer);
                CancelQueuedSharedDraft(composer);
            };
            TextCompositionManager.AddPreviewTextInputStartHandler(composer.Body, delegate { composer.ComposingText = true; });
            Action finishComposition = delegate {
                if (!composer.ComposingText) return;
                composer.ComposingText = false;
                ResumeConversationRefresh();
            };
            composer.Body.AddHandler(TextCompositionManager.PreviewTextInputEvent,
                new TextCompositionEventHandler(delegate { finishComposition(); }), true);
            composer.Body.LostKeyboardFocus += delegate { finishComposition(); };
            composer.Body.PreviewKeyDown += async delegate(object sender, KeyEventArgs e)
            {
                if (e.Handled || composer.ComposingText || e.Key == Key.ImeProcessed) return;
                var modifiers = Keyboard.Modifiers;
                if (composer.HandleMentionKeys != null && composer.HandleMentionKeys(e.Key, modifiers))
                {
                    e.Handled = true;
                }
                else if (HandleComposerHistoryKey(composer, e.Key, modifiers))
                {
                    e.Handled = true;
                }
                else if (IsComposerSendShortcut(e.Key, modifiers, composer.EnterSends))
                {
                    e.Handled = true;
                    if (!e.IsRepeat) await SendComposer(composer);
                }
            };
            EnableComposerFileTransfers(composer);
            if (!custom) body.Children.Add(BuildMentionControls(composer));
            composer.FileTiles = new WrapPanel();
            var fileStrip = new ScrollViewer { MaxHeight = 116, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = composer.FileTiles };
            body.Children.Add(fileStrip);
            if (composer.IsTaskGroup)
            {
                body.Children.Add(new Border { Height=1, Background=CreateBrush(WorkspacePalette.Line) });
                body.Children.Add(WorkspacePlaceholder(composer.Body,"写消息，输入 @ 选择队友…"));
            }
            else body.Children.Add(composer.Body);
            composer.ShareAttachments = new CheckBox { Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 0, 0, 6), Foreground = CreateBrush("#334155") };
            body.Children.Add(composer.ShareAttachments);

            var toolbar = new Grid();
            toolbar.ColumnDefinitions.Add(new ColumnDefinition());
            toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            composer.Send = MakeActionButton("发送", "#2563EB", "#FFFFFF", "#2563EB");
            composer.Send.MinWidth = 116;
            composer.Send.FontWeight = FontWeights.SemiBold;
            composer.Send.Click += async delegate { await SendComposer(composer); };
            var sendGroup = new DockPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            composer.TransportHint = new TextBlock { Text = "存入本机待转交队列", Foreground = CreateBrush("#475569"),
                FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
            DockPanel.SetDock(composer.Send, Dock.Right);
            sendGroup.Children.Add(composer.Send);
            sendGroup.Children.Add(composer.TransportHint);
            toolbar.Children.Add(sendGroup);

            var addFiles = MakeActionButton("+ 添加文件或图片", "#F8FAFC", "#334155", "#CBD5E1");
            addFiles.Margin = new Thickness(0, 0, 7, 4);
            AutomationProperties.SetName(addFiles, "添加文件或图片");
            addFiles.Click += delegate { ChooseHandoffFiles(composer); };
            var paste = MakeActionButton("粘贴截图", "#F8FAFC", "#334155", "#CBD5E1");
            paste.Margin = new Thickness(0, 0, 9, 4);
            AutomationProperties.SetName(paste, "粘贴截图");
            paste.Click += delegate { TryAttachHandoffImage(composer, true); };
            var addActions = new WrapPanel();
            if (composer.IsTaskGroup)
            {
                foreach (var button in new[] { addFiles, paste })
                {
                    button.Background = CreateBrush("#F7F8FA");
                    button.BorderBrush = CreateBrush("#DADDE3");
                    button.Foreground = CreateBrush("#34373C");
                }
                composer.Send.Background = composer.Send.BorderBrush = CreateBrush(NavSelection);
            }
            addActions.Children.Add(addFiles);
            addActions.Children.Add(paste);
            if (composer.IsThread)
            {
                composer.ReuseMessageImage = MakeActionButton("带上本条截图", "#F8FAFC", "#334155", "#CBD5E1");
                composer.ReuseMessageImage.Margin = new Thickness(0, 0, 7, 4);
                composer.ReuseMessageImage.ToolTip = "从当前留言的工作台归档取图；不会发送，确认后点发送给 WorkBuddy。";
                composer.ReuseMessageImage.Visibility = Visibility.Collapsed;
                composer.ReuseMessageImage.Click += delegate {
                    if (composer.Recipient != WorkBuddyHistory.Provider || composer.Work == null ||
                        composer.WorkBuddyTarget == null || composer.Files.Count != 0 || composer.Sending) return;
                    try
                    {
                        var selected = WorkBuddyAttachmentHandoff.FromCurrentMessage(_dispatch, composer.Work.WorkId, composer.ThreadRoot);
                        composer.Files.AddRange(selected.Drafts());
                        RefreshHandoffFiles(composer);
                        SetHandoffNotice(composer, null);
                    }
                    catch (Exception error)
                    {
                        if (!(error is InvalidDataException || error is IOException || error is UnauthorizedAccessException)) throw;
                        SetHandoffNotice(composer, error.Message);
                    }
                };
                addActions.Children.Add(composer.ReuseMessageImage);
            }
            toolbar.Children.Add(addActions);
            bool compact = false;
            Action arrangeToolbar = delegate {
                bool stacked = toolbar.ActualWidth < (compact ? 244 :
                    composer.TransportHint.Visibility == Visibility.Visible ? 445 : 340);
                Grid.SetColumn(sendGroup, stacked ? 0 : 1);
                Grid.SetColumnSpan(sendGroup, stacked ? 2 : 1);
                Grid.SetRow(sendGroup, stacked ? 1 : 0);
                Grid.SetColumnSpan(addActions, stacked ? 2 : 1);
            };
            Action setDensity = delegate {
                bool next = frame.ActualWidth > 0 && frame.ActualWidth < 410;
                if (next == compact) return;
                compact = next;
                frame.Padding = compact ? new Thickness(8, 5, 8, 5) : new Thickness(12, 7, 12, 7);
                contextRow.MaxHeight = compact ? 0 : Double.PositiveInfinity;
                contextRow.Margin = new Thickness(0, 0, 0, compact ? 0 : 7);
                recipientCaption.Text = composer.IsThread ? "追问" : compact && !composer.IsAssistantChat ? "新对话" : "发给";
                foreach (var pill in composer.Recipients.Values)
                {
                    var label = (StackPanel)pill.Content;
                    label.Children.OfType<TextBlock>().Last().Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                    ((FrameworkElement)label.Children[0]).Margin = new Thickness(0, 0, compact ? 0 : 5, 0);
                    pill.Height = compact ? 26 : 30;
                }
                recipients.Margin = new Thickness(0, 0, 0, compact ? 2 : 5);
                composer.Body.MinHeight = compact ? 35 : composer.IsThread ? 46 : 54;
                composer.Body.Margin = new Thickness(0, 0, 0, compact ? 4 : 7);
                fileStrip.MaxHeight = compact ? 56 : 116;
                addFiles.Content = compact ? "＋ 附件" : "+ 添加文件或图片";
                paste.Content = compact ? "截图" : "粘贴截图";
                composer.Send.MinWidth = compact ? (composer.IsTaskGroup ? 106 : 90) : 116;
                addFiles.Height = paste.Height = composer.Send.Height = compact ? 27 : 30;
                if (composer.IsTaskGroup) { composer.Send.MinHeight=35; composer.Send.Height=35; }
                composer.TransportHint.MaxWidth = compact ? 0 : Double.PositiveInfinity;
                composer.TransportHint.Margin = new Thickness(0, 0, compact ? 0 : 9, 0);
                arrangeToolbar();
            };
            frame.SizeChanged += delegate(object sender, SizeChangedEventArgs args) {
                if (args.WidthChanged) setDensity();
            };
            frame.Loaded += delegate { setDensity(); };
            toolbar.SizeChanged += delegate { arrangeToolbar(); };
            toolbar.Loaded += delegate { arrangeToolbar(); };
            composer.TransportHint.IsVisibleChanged += delegate { arrangeToolbar(); };
            body.Children.Add(toolbar);

            composer.Notice = new TextBlock { Foreground = CreateBrush("#B91C1C"), TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed, Margin = new Thickness(0, 3, 0, 0) };
            AutomationProperties.SetLiveSetting(composer.Notice, AutomationLiveSetting.Polite);
            body.Children.Add(composer.Notice);
            composer.WorkBuddyReceipt = new TextBlock { TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed, Margin = new Thickness(0, 3, 0, 0) };
            AutomationProperties.SetLiveSetting(composer.WorkBuddyReceipt, AutomationLiveSetting.Polite);
            body.Children.Add(composer.WorkBuddyReceipt);
            composer.AnswerReady = MakeActionButton("按已有内容先答", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            composer.AnswerReady.HorizontalAlignment = HorizontalAlignment.Left;
            composer.AnswerReady.Visibility = Visibility.Collapsed;
            composer.AnswerReady.Click += async delegate { await SendSharedQuestion(composer, true); };
            body.Children.Add(composer.AnswerReady);
            SyncComposerSend(composer);
            return frame;
        }

        internal static bool IsComposerSendShortcut(Key key, ModifierKeys modifiers, bool enterSends)
        {
            return key == Key.Enter && (modifiers == ModifierKeys.Control || (enterSends && modifiers == ModifierKeys.None));
        }

        private RadioButton BuildRecipientPill(ComposerState composer, string name)
        {
            var pill = new RadioButton { GroupName = composer.IsAssistantChat ? "WorkAssistantAssignee" : composer.IsThread ? "ThreadAssignees" : "HandoffAssignees", Height = 30,
                Margin = new Thickness(0, 0, composer.IsThread ? 4 : 6, 4), Foreground = CreateBrush("#334155"), Padding = new Thickness(9, 2, 9, 2) };
            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var icon = BuildRecipientIcon(name);
            icon.Margin = new Thickness(0, 0, 5, 0);
            content.Children.Add(icon);
            content.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
            pill.Content = content;
            pill.ToolTip = name;
            AutomationProperties.SetName(pill, "选择 " + name);
            var template = new ControlTemplate(typeof(RadioButton));
            var border = new FrameworkElementFactory(typeof(Border));
            border.Name = "Pill";
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
            border.SetValue(Border.BackgroundProperty, CreateBrush("#F8FAFC"));
            border.SetValue(Border.BorderBrushProperty, CreateBrush("#CBD5E1"));
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            border.SetValue(Border.PaddingProperty, composer.IsThread ? new Thickness(6, 0, 6, 0) : new Thickness(9, 0, 9, 0));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(presenter);
            template.VisualTree = border;
            var selected = new Trigger { Property = RadioButton.IsCheckedProperty, Value = true };
            selected.Setters.Add(new Setter(Border.BackgroundProperty, CreateBrush("#DBEAFE"), "Pill"));
            selected.Setters.Add(new Setter(Border.BorderBrushProperty, CreateBrush("#2563EB"), "Pill"));
            selected.Setters.Add(new Setter(FontWeightProperty, FontWeights.SemiBold));
            template.Triggers.Add(selected);
            var focused = new Trigger { Property = Control.IsKeyboardFocusedProperty, Value = true };
            focused.Setters.Add(new Setter(Border.BorderBrushProperty, CreateBrush("#1D4ED8"), "Pill"));
            focused.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(2), "Pill"));
            template.Triggers.Add(focused);
            pill.Template = template;
            pill.Checked += delegate { SelectComposerRecipient(composer, name); };
            pill.Click += delegate {
                if (composer.Work == null || composer.Work.WorkId != _followWorkId || _followWorkId != _conversationViewWork) return;
                var filter = composer.IsThread ? _filterRepliesByModel : _filterHistoryByModel;
                if (filter != null) filter(name);
            };
            return pill;
        }

        private void SelectComposerRecipient(ComposerState composer, string name)
        {
            RadioButton pill;
            if (composer.Recipient == name || name == null || !composer.Recipients.TryGetValue(name, out pill)) return;
            bool switchesAssistant = composer.Recipient == "Codex" || name == "Codex";
            composer.Recipient = name;
            if (pill.IsChecked != true) pill.IsChecked = true;
            if (name == WorkBuddyHistory.Provider && composer.AnswerReady != null)
            {
                composer.QueuedWork = composer.QueuedBody = composer.QueuedReference = null;
                composer.AnswerReady.Visibility = Visibility.Collapsed;
                SetHandoffNotice(composer, null);
            }
            if (!composer.IsThread && _refreshFeedbackSelection != null) _refreshFeedbackSelection();
            SyncMentionControls(composer);
            SyncComposerAttachmentSharing(composer);
            SyncComposerSend(composer);
            if (!composer.IsThread && switchesAssistant && _currentView == 3 && _followWorkId == null) RefreshView();
        }

        private static FrameworkElement BuildRecipientIcon(string name)
        {
            var box = new Canvas { Width = 16, Height = 16 };
            if (name == "Gemini")
            {
                var color = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
                color.GradientStops.Add(new GradientStop(Color.FromRgb(66, 133, 244), 0));
                color.GradientStops.Add(new GradientStop(Color.FromRgb(155, 114, 203), 0.42));
                color.GradientStops.Add(new GradientStop(Color.FromRgb(217, 101, 112), 0.72));
                color.GradientStops.Add(new GradientStop(Color.FromRgb(244, 180, 0), 1));
                box.Children.Add(new System.Windows.Shapes.Path {
                    Data = Geometry.Parse("M8 0 C9.1 5.2 10.8 6.9 16 8 C10.8 9.1 9.1 10.8 8 16 C6.9 10.8 5.2 9.1 0 8 C5.2 6.9 6.9 5.2 8 0 Z"),
                    Fill = color
                });
            }
            else if (name == "Dot")
            {
                box.Children.Add(new Ellipse { Width = 16, Height = 16, Fill = CreateBrush("#10B981") });
                var spot = new Ellipse { Width = 5, Height = 5, Fill = CreateBrush("#D1FAE5") };
                Canvas.SetLeft(spot, 7);
                Canvas.SetTop(spot, 4);
                box.Children.Add(spot);
            }
            else if (name == "DeepSeek")
            {
                box.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M8 0 L16 8 L8 16 L0 8 Z"),
                    Fill = CreateBrush("#0284C7") });
                var spot = new Ellipse { Width = 4, Height = 4, Fill = Brushes.White };
                Canvas.SetLeft(spot, 6);
                Canvas.SetTop(spot, 6);
                box.Children.Add(spot);
            }
            else if (name == WorkBuddyHistory.Provider)
            {
                box.Children.Add(new Rectangle { Width = 16, Height = 16, RadiusX = 4, RadiusY = 4, Fill = CreateBrush("#B45309") });
                box.Children.Add(new System.Windows.Shapes.Path {
                    Data = Geometry.Parse("M4 5 H12 Q13 5 13 6 V10 Q13 11 12 11 H8 L6 13 V11 H4 Q3 11 3 10 V6 Q3 5 4 5 Z"),
                    Fill = Brushes.White });
                box.Children.Add(new Ellipse { Width = 2, Height = 2, Fill = CreateBrush("#B45309"),
                    RenderTransform = new TranslateTransform(5, 7) });
                box.Children.Add(new Ellipse { Width = 2, Height = 2, Fill = CreateBrush("#B45309"),
                    RenderTransform = new TranslateTransform(9, 7) });
            }
            else if (name == "Codex")
            {
                box.Children.Add(new Rectangle { Width = 16, Height = 16, RadiusX = 3, RadiusY = 3, Fill = CreateBrush("#4F46E5") });
                box.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M4 5 L7 8 L4 11 M9 11 H12"),
                    Stroke = Brushes.White, StrokeThickness = 1.3, StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round });
            }
            else box.Children.Add(new Ellipse { Width = 10, Height = 10, Margin = new Thickness(3), Fill = CreateBrush("#64748B") });
            return box;
        }

        private void OpenHandoffComposer(WorkEvent work)
        {
            if (primaryComposer.Sending) return;
            if (_currentView == 0 || _currentView == 1) _followReturnView = _currentView;
            _followWorkId = work.WorkId;
            ActivateWorkDraft(work);
            SwitchView(3);
            primaryComposer.Body.Focus();
        }

        private void ActivateWorkDraft(WorkEvent work)
        {
            ActivateHandoffDraft(primaryComposer, work, null, null);
        }

        private static string[] BuildComposerHistory(IEnumerable<ConversationThread> threads)
        {
            return threads.SelectMany(thread => new[] { thread.Question }.Concat(thread.Followups))
                .Where(message => message != null && message.Author == "用户" && !message.ObservedOnly &&
                    message.DelegatedBy == null && (message.Native || message.Delivered || message.ComposerText != null))
                .OrderByDescending(message => {
                    DateTimeOffset time;
                    return SharedConversation.TryBeijingTime(message.RecordedAt, out time) ? time : DateTimeOffset.MinValue;
                })
                .Select(message => message.ComposerText ?? message.Text)
                .Where(text => !String.IsNullOrWhiteSpace(text)).ToArray();
        }

        private static bool HandleComposerHistoryKey(ComposerState composer, Key key, ModifierKeys modifiers)
        {
            if (composer.Work == null || (composer.IsThread && composer.ThreadRoot == null) || composer.Sending ||
                modifiers != ModifierKeys.None || (key != Key.Up && key != Key.Down) ||
                composer.Body.SelectionLength != 0) return false;

            var box = composer.Body;
            if (box.CaretIndex != 0 && box.GetLineIndexFromCharacterIndex(box.CaretIndex) != 0)
                return false;
            if (composer.RecalledHistory == null)
            {
                if (key != Key.Up || composer.SentHistory.Length == 0)
                    return false;

                composer.RecalledHistory = composer.SentHistory;
                composer.HistoryDraft = box.Text;
                composer.HistoryDraftCaret = box.CaretIndex;
                composer.HistoryIndex = 0;
            }
            else
            {
                if (key == Key.Down && composer.HistoryIndex == 0)
                {
                    RestoreComposerHistoryDraft(composer);
                    return true;
                }
                composer.HistoryIndex = Math.Min(composer.RecalledHistory.Length - 1,
                    composer.HistoryIndex + (key == Key.Up ? 1 : -1));
            }

            SetComposerHistoryText(composer, composer.RecalledHistory[composer.HistoryIndex], 0);
            return true;
        }

        private static void RestoreComposerHistoryDraft(ComposerState composer)
        {
            if (composer.RecalledHistory == null) return;
            composer.RecalledHistory = null;
            SetComposerHistoryText(composer, composer.HistoryDraft, composer.HistoryDraftCaret);
        }

        private static void SetComposerHistoryText(ComposerState composer, string text, int caret)
        {
            composer.ApplyingHistory = true;
            try
            {
                composer.Body.Text = text;
                composer.Body.CaretIndex = caret;
            }
            finally { composer.ApplyingHistory = false; }
        }

        private static string HandoffDraftKey(WorkEvent work, string root)
        {
            return work == null ? "" : root == null ? work.WorkId : work.WorkId + "/" + root;
        }

        private void ActivateHandoffDraft(ComposerState composer, WorkEvent work, string root, string recipient)
        {
            string key = HandoffDraftKey(work, root);
            string previous = HandoffDraftKey(composer.Work, composer.ThreadRoot);
            if (key == previous) return;
            CloseMentionPicker(composer, false);
            RestoreComposerHistoryDraft(composer);
            if (!String.IsNullOrWhiteSpace(composer.Body.Text) || composer.Files.Count > 0 || composer.MentionedWork.Count > 0)
                _handoffDrafts[previous] = new HandoffDraft { Body = composer.Body.Text, Recipient = composer.Recipient,
                    Files = composer.Files.ToArray(), Mentions = composer.MentionedWork.ToArray() };

            composer.Work = work;
            composer.ThreadRoot = root;
            composer.Files.Clear();
            composer.MentionedWork.Clear();
            HandoffDraft draft;
            if (_handoffDrafts.TryGetValue(key, out draft))
            {
                _handoffDrafts.Remove(key);
                composer.Files.AddRange(draft.Files);
                foreach (var mention in draft.Mentions) composer.MentionedWork.Add(mention.Key, mention.Value);
            }
            string preferred = draft == null ? null : draft.Recipient;
            if (preferred == null || !composer.Recipients.ContainsKey(preferred)) preferred = recipient;
            if (preferred != null && composer.Recipients.ContainsKey(preferred)) SelectComposerRecipient(composer, preferred);
            else if (work != null) SelectComposerRecipient(composer, "Codex");
            composer.Body.Text = draft == null ? "" : draft.Body;
            composer.Body.CaretIndex = composer.Body.Text.Length;
            SetHandoffNotice(composer, null);
            SyncHandoffContext(composer);
            RefreshHandoffFiles(composer);
        }

        private void SyncHandoffContext(ComposerState composer)
        {
            composer.Context.Visibility = composer.Work == null || composer.MentionedWork.Count != 0 ? Visibility.Collapsed : Visibility.Visible;
            composer.ContextTitle.Text = composer.Work == null ? "" : (composer.ThreadRoot == null ? (_followWorkId == null ? "关联工作：" : "新对话 · ") : "追问 · ") + composer.Work.Title;
            AutomationProperties.SetName(composer.Body, composer.ThreadRoot == null ? "输入交接要求" : "输入追问");
            composer.ContextTitle.ToolTip = composer.ContextTitle.Text;
            SyncMentionControls(composer);
            SyncComposerAttachmentSharing(composer);
        }

        private static string SharedComposerRecipient(ComposerState composer)
        {
            return composer.ThreadRoot != null || composer.Recipient == "Gemini" || composer.Recipient == WorkBuddyHistory.Provider ? composer.Recipient :
                SharedConversation.Receiver(composer.Body.Text, composer.Recipient);
        }

        private void SyncComposerSend(ComposerState composer)
        {
            if (composer.Send == null) return;
            SyncWorkBuddyReceipt(composer);
            if (composer.ReuseMessageImage != null)
                composer.ReuseMessageImage.Visibility = composer.HasCurrentMessageImage &&
                    composer.Recipient == WorkBuddyHistory.Provider && composer.WorkBuddyTarget != null &&
                    !composer.Sending && composer.Files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            bool assistant = composer.Recipient == "Codex";
            composer.EnterSends = composer.IsTaskGroup || composer.IsAssistantChat || composer.IsThread || composer.Work != null || assistant;
            if (composer.IsTaskGroup || composer.IsAssistantChat)
            {
                composer.Body.MaxLength = composer.IsTaskGroup ? Int32.MaxValue : Coordination.AssistantBodyLimit;
                composer.Send.Content = composer.IsTaskGroup && composer.GroupSendText != null ? composer.GroupSendText() :
                    composer.Sending ? "正在发送…" : composer.IsTaskGroup ? "发送" : "发送给 " + (composer.AssistantRecipient ?? "Codex");
                composer.TransportHint.Visibility = Visibility.Collapsed;
                composer.Send.IsEnabled = !composer.Sending && composer.CanSubmit != null && composer.CanSubmit() &&
                    (!String.IsNullOrWhiteSpace(composer.Body.Text) || composer.Files.Count > 0);
                SyncComposerShortcuts(composer);
                return;
            }
            if (composer.Recipient == WorkBuddyHistory.Provider)
            {
                composer.Body.MaxLength = WorkBuddyDelivery.BodyLimit;
                composer.Send.Content = composer.Sending ? "正在提交…" : "发送给 WorkBuddy";
                composer.Send.IsEnabled = !composer.Sending && composer.WorkBuddyTarget != null &&
                    composer.MentionedWork.Count == 0 &&
                    composer.Body.Text.Length <= WorkBuddyDelivery.BodyLimit &&
                    (!String.IsNullOrWhiteSpace(composer.Body.Text) || composer.Files.Count > 0);
                composer.TransportHint.Visibility = Visibility.Visible;
                composer.TransportHint.Text = composer.Sending ? "正在提交，完成后可继续发送" :
                    composer.WorkBuddyTarget == null ?
                    (composer.WorkBuddyOriginal == null ? "请先绑定 WorkBuddy 原对话" : "请核对 WorkBuddy 原对话绑定") :
                    composer.MentionedWork.Count != 0 ? "请先移除跨工作引用" :
                    composer.Body.Text.Length > WorkBuddyDelivery.BodyLimit ?
                        "正文最多 " + WorkBuddyDelivery.BodyLimit + " 字符，草稿已保留" :
                    String.IsNullOrWhiteSpace(composer.Body.Text) && composer.Files.Count == 0 ?
                        "请输入正文或添加附件" : "发送到绑定的 WorkBuddy 原对话";
                composer.TransportHint.ToolTip = composer.TransportHint.Text;
                composer.TitleHint.Visibility = Visibility.Collapsed;
                composer.Unlink.Visibility = _followWorkId == null ? Visibility.Visible : Visibility.Collapsed;
                SyncComposerShortcuts(composer);
                return;
            }
            bool gemini = composer.Recipient == "Gemini";
            bool mentioning = composer.MentionedWork.Count > 0;
            bool needsBinding = gemini && !mentioning && composer.WebTarget == null && composer.Work != null;
            string setup = needsBinding ? _services.GeminiBinding.Status(composer.Work.WorkId) : null;
            composer.Body.MaxLength = assistant || gemini || mentioning ? 0 : 4000;
            composer.Send.Content = composer.Sending ? "正在保存…" : needsBinding ?
                (setup == GeminiBinding.Pending ? "正在准备对话" : "准备 Gemini 对话") :
                assistant ? "问 Codex" : composer.Recipient == null ? "发送" : "发送给 " + composer.Recipient;
            composer.TransportHint.Visibility = assistant ? Visibility.Collapsed : Visibility.Visible;
            composer.TransportHint.Text = gemini ? (composer.WebTarget == null ? setup ?? (composer.Work == null ? "请选择关联工作" : "") :
                "发送到绑定原对话") : "存入本机待转交队列";
            composer.TransportHint.ToolTip = gemini ? composer.WebTarget : null;
            if (mentioning)
            {
                composer.TransportHint.Visibility = Visibility.Visible;
                composer.TransportHint.Text = assistant ? "绑定对话总结 · Codex 核对" : "发送时读取所选工作的最新进展";
                composer.TransportHint.ToolTip = null;
            }
            composer.TitleHint.Visibility = assistant ? Visibility.Collapsed : Visibility.Visible;
            bool matches = _followWorkId == null || (composer.Work != null && composer.Work.WorkId == _followWorkId);
            bool hasInput = !String.IsNullOrWhiteSpace(composer.Body.Text) || ((assistant || gemini) && composer.Files.Count > 0);
            if (!mentioning && composer.Work != null && SharedConversation.IsAgent(composer.Recipient))
            {
                string receiver = SharedComposerRecipient(composer);
                bool preparing = receiver == "Gemini" && needsBinding;
                if (!preparing) composer.Send.Content = composer.Sending ? "正在保存…" :
                    receiver == "Codex" ? "问 Codex" : "发送给 " + receiver;
                composer.Send.IsEnabled = !composer.Sending && matches && (preparing ? setup != GeminiBinding.Pending :
                    !String.IsNullOrWhiteSpace(composer.Body.Text) || composer.Files.Count > 0);
            }
            else composer.Send.IsEnabled = !composer.Sending && (mentioning ?
                IsMentionRecipient(composer) && !String.IsNullOrWhiteSpace(composer.Body.Text) :
                matches && (needsBinding ? setup != GeminiBinding.Pending :
                    composer.Recipient != null && hasInput && (!gemini || composer.WebTarget != null)));
            if (!mentioning && composer.ThreadRoot != null)
            {
                if (!composer.Sending && !needsBinding) composer.Send.Content = "追问 " + composer.Recipient;
                composer.TransportHint.Visibility = Visibility.Collapsed;
                composer.TitleHint.Visibility = Visibility.Collapsed;
                composer.Send.IsEnabled = !composer.Sending && (needsBinding ? setup != GeminiBinding.Pending :
                    !String.IsNullOrWhiteSpace(composer.Body.Text) || composer.Files.Count > 0);
            }
            composer.Unlink.Visibility = _followWorkId == null ? Visibility.Visible : Visibility.Collapsed;
            SyncComposerShortcuts(composer);
        }

        private static void SyncComposerShortcuts(ComposerState composer)
        {
            AutomationProperties.SetName(composer.Send, (string)composer.Send.Content);
            if (composer.IsTaskGroup)
            {
                const string keys="Enter 开始待发送，倒计时内再按一次 Enter 立即发送，Esc 撤回，Shift+Enter 换行";
                composer.Send.ToolTip=keys;
                AutomationProperties.SetHelpText(composer.Body,keys+"。可粘贴或拖入文件作为附件。");
                return;
            }
            if (composer.Recipient == WorkBuddyHistory.Provider)
            {
                string action = composer.EnterSends ? "Enter 发送，Shift+Enter 换行" : "Ctrl+Enter 发送";
                composer.Send.ToolTip = action;
                AutomationProperties.SetHelpText(composer.Body, action + "。后台按顺序投递到本工作绑定的 WorkBuddy 原对话。");
                return;
            }
            string shortcuts = composer.EnterSends ? "Enter 发送，Shift+Enter 换行" : "Ctrl+Enter 发送";
            composer.Send.ToolTip = shortcuts;
            AutomationProperties.SetHelpText(composer.Body, shortcuts + "。可粘贴或拖入文件作为附件。首行自动作为标题。" +
                (composer.IsThread ? "在首行按 ↑ 调出本工作的发送历史，按 ↓ 返回草稿。" : ""));
        }

        private void SyncWorkBuddyReceipt(ComposerState composer)
        {
            if (composer.WorkBuddyReceipt == null) return;
            var request = composer.Recipient == WorkBuddyHistory.Provider && composer.Work != null && composer.WorkBuddyTarget != null ?
                _services.LatestWorkBuddyReceipt(composer.Work.WorkId, composer.WorkBuddyTarget, composer.ThreadRoot) : null;
            string text = WorkBuddyDelivery.ComposerReceipt(request);
            if (composer.WorkBuddyReceipt.Text != (text ?? ""))
            {
                composer.WorkBuddyReceipt.Text = text ?? "";
                composer.WorkBuddyReceipt.Foreground = CreateBrush(request != null && request.State == "受阻" ? "#B91C1C" : "#475569");
            }
            composer.WorkBuddyReceipt.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SetHandoffNotice(ComposerState composer, string message)
        {
            composer.Notice.Text = message ?? "";
            composer.Notice.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private async void ChooseHandoffFiles(ComposerState composer)
        {
            if (_loadingAttachmentPicker) return;
            _loadingAttachmentPicker = true;
            var selectedWork = composer.Work;
            string thread = composer.ThreadRoot;
            int groupVersion = composer.GroupDraftVersion;
            try
            {
                var history = await Task.Run(() => LoadFileHistorySnapshot());
                bool currentComposer = composer.IsTaskGroup
                    ? _currentView == TaskGroupView && composer.Frame.IsVisible && composer.Work != null && groupVersion == composer.GroupDraftVersion && !composer.Sending
                    : composer.IsAssistantChat
                    ? _currentView == WorkAssistantView && composer.Frame.IsVisible
                    : _currentView == 3 && ReferenceEquals(selectedWork, composer.Work) && thread == composer.ThreadRoot &&
                        (!composer.IsThread || composer.Frame.IsVisible);
                if (!_windowClosed && currentComposer)
                    ShowHistoryAttachmentPicker(composer, history.Item1, history.Item2);
            }
            catch (IOException ex) { SetHandoffNotice(composer, "读取文件记录失败：" + ex.Message); }
            catch (UnauthorizedAccessException ex) { SetHandoffNotice(composer, "读取文件记录失败：" + ex.Message); }
            catch (InvalidDataException ex) { SetHandoffNotice(composer, "读取文件记录失败：" + ex.Message); }
            finally { _loadingAttachmentPicker = false; }
        }

        private static string[] ChooseLocalFiles(Window owner)
        {
            var picker = new OpenFileDialog { Title = "选择文件或图片", Multiselect = true, CheckFileExists = true,
                Filter = "所有文件 (*.*)|*.*" };
            return picker.ShowDialog(owner) == true ? picker.FileNames : new string[0];
        }

        private void EnableComposerFileTransfers(ComposerState composer)
        {
            var input = composer.Body;
            Func<bool> available = () => input.IsEnabled && !input.IsReadOnly && !composer.Sending && !composer.Checking;
            EnableAttachmentDrop(input, available, data => AttachComposerFileTransfer(composer, data));
            CommandManager.AddPreviewCanExecuteHandler(input, (sender, args) => {
                if (args.Command != ApplicationCommands.Paste || !available()) return;
                try
                {
                    if (!Clipboard.ContainsFileDropList() && (Clipboard.ContainsText() || !Clipboard.ContainsImage())) return;
                    args.CanExecute = true;
                    args.Handled = true;
                }
                catch (System.Runtime.InteropServices.ExternalException) { }
            });
            CommandManager.AddPreviewExecutedHandler(input, (sender, args) => {
                if (args.Command == ApplicationCommands.Paste && available() && TryPasteComposerAttachment(composer)) args.Handled = true;
            });
        }

        private bool TryPasteComposerAttachment(ComposerState composer)
        {
            try
            {
                var data = Clipboard.GetDataObject();
                if (data != null && data.GetDataPresent(DataFormats.FileDrop, false))
                {
                    AttachComposerFileTransfer(composer, data);
                    return true;
                }
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                SetHandoffNotice(composer, "暂时无法读取剪贴板：" + ex.Message);
                return false;
            }
            return TryAttachHandoffImage(composer, false);
        }

        private int AttachComposerFileTransfer(ComposerState composer, IDataObject data)
        {
            int added = AddAttachmentDrop(composer.Files, data, message => SetHandoffNotice(composer, message));
            RefreshHandoffFiles(composer);
            return added;
        }

        private int AddComposerFiles(ComposerState composer, IEnumerable<RequestFileDraft> files)
        {
            int added = AddLocalAttachments(composer.Files, files, message => SetHandoffNotice(composer, message));
            RefreshHandoffFiles(composer);
            return added;
        }

        private bool TryAttachHandoffImage(ComposerState composer, bool showEmpty)
        {
            if (composer.IsTaskGroup && composer.Sending) return false;
            RequestFileDraft file;
            bool handled = TryCreateClipboardAttachment(showEmpty, message => SetHandoffNotice(composer, message), out file);
            if (file != null)
            {
                composer.Files.Add(file);
                RefreshHandoffFiles(composer);
            }
            return handled;
        }

        private static bool TryCreateClipboardAttachment(bool showEmpty, Action<string> notify, out RequestFileDraft file)
        {
            file = null;
            try
            {
                if (!showEmpty && Clipboard.ContainsText()) return false;
                var bitmap = Clipboard.ContainsImage() ? Clipboard.GetImage() : null;
                if (bitmap == null)
                {
                    if (showEmpty) notify("剪贴板中没有图片。");
                    return false;
                }
                file = EncodeBitmapAttachment(bitmap, "截图", notify);
                return true;
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                notify("暂时无法读取剪贴板：" + ex.Message);
                return false;
            }
            catch (OutOfMemoryException error)
            {
                Program.LogRuntimeFailure(error);
                notify("内存不足，未添加这张剪贴板图片。");
                return true;
            }
        }

        private static RequestFileDraft EncodeBitmapAttachment(BitmapSource bitmap, string prefix, Action<string> notify)
        {
            if (!CanPreviewImage(bitmap.PixelWidth, bitmap.PixelHeight))
            {
                notify("图片像素过大。可以通过「添加文件或图片」附上原文件。");
                return null;
            }
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new MemoryStream())
            {
                encoder.Save(stream);
                notify(null);
                return new RequestFileDraft { Name = prefix + "-" +
                    WorkStore.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + ".png", ImageBytes = stream.ToArray() };
            }
        }

        private void RefreshHandoffFiles(ComposerState composer)
        {
            composer.FileTiles.Children.Clear();
            foreach (var attachment in composer.Files)
            {
                composer.FileTiles.Children.Add(BuildWorkbenchAttachment(attachment.Name, attachment.SourcePath, attachment.ImageBytes,
                    delegate { composer.Files.Remove(attachment); RefreshHandoffFiles(composer); }));
            }
            SyncComposerAttachmentSharing(composer);
            SyncComposerSend(composer);
        }

        private void SyncComposerAttachmentSharing(ComposerState composer)
        {
            if (composer.ShareAttachments == null) return;
            composer.ShareAttachments.IsChecked = false;
            composer.ShareAttachments.Visibility = Visibility.Collapsed;
            composer.ShareAttachments.ToolTip = null;
            composer.WebTarget = null;
            composer.WorkBuddyTarget = null;
            string workId = composer.Work == null ? null : composer.Work.WorkId;
            if (composer.Recipient == WorkBuddyHistory.Provider && workId != null)
            {
                try
                {
                    var buddy = WorkBindings.WorkBuddyContact(_services.Coordination.Route(), workId);
                    if (buddy.Dedicated && !_services.UsesDemoData &&
                        (composer.WorkBuddyOriginal == null || buddy.Target == composer.WorkBuddyOriginal))
                        composer.WorkBuddyTarget = buddy.Target;
                }
                catch (Exception error)
                {
                    if (!(error is InvalidDataException || error is IOException || error is ArgumentException || error is InvalidOperationException)) throw;
                }
                return;
            }
            if (composer.MentionedWork.Count != 0)
            {
                if (composer.MentionedWork.Count != 1 || composer.Files.Count == 0) return;
                workId = composer.MentionedWork.Keys.Single();
                if (composer.Recipient == "Codex") ShowMentionAttachmentChoice(composer, workId);
            }
            if (!IsWebRecipient(composer) || workId == null) return;
            try { composer.WebTarget = _services.Coordination.WebUrlFor(workId, composer.Recipient); }
            catch (InvalidDataException) { return; }
            catch (IOException) { return; }
            catch (ArgumentException) { return; }
        }

        private bool CheckDraftWebTarget(ComposerState composer, string target)
        {
            if (composer.Files.Count == 0 || composer.WebTarget == target) return true;
            SyncComposerAttachmentSharing(composer);
            SetHandoffNotice(composer, "对话绑定已更新，附件草稿已保留。请核对新的发送目标后重试。");
            return false;
        }

        private static string GetHandoffTitle(string body)
        {
            string first = body.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0);
            if (first == null) return "请查看附件";
            if (first.Length <= 48) return first;
            int end = Char.IsHighSurrogate(first[47]) ? 47 : 48;
            return first.Substring(0, end) + "…";
        }

        private async Task SendComposer(ComposerState composer)
        {
            if (composer.Sending || !composer.Send.IsEnabled) return;
            if (composer.Submit != null)
            {
                await composer.Submit();
                return;
            }
            if (composer.Recipient == WorkBuddyHistory.Provider)
            {
                await QueueWorkBuddy(composer);
                return;
            }
            if (composer.MentionedWork.Count > 0)
            {
                await SendMentionedWork(composer);
                return;
            }
            if (composer.Work != null && (composer.ThreadRoot != null || SharedConversation.IsAgent(composer.Recipient)))
            {
                await SendSharedQuestion(composer, false);
                return;
            }
            string recipient = composer.Recipient;
            bool assistant = recipient == "Codex";
            bool gemini = recipient == "Gemini";
            bool relay = assistant || gemini;
            string body = relay ? composer.Body.Text : composer.Body.Text.Trim();
            WorkEvent work = composer.Work;
            if (gemini && composer.WebTarget == null && work != null)
            {
                composer.Sending = true;
                SyncComposerSend(composer);
                try { await PrepareGeminiForWork(work.WorkId, true); }
                finally { composer.Sending = false; SyncComposerSend(composer); }
                return;
            }
            string title = GetHandoffTitle(body);
            string geminiTarget = composer.WebTarget;
            string shareTarget = gemini && composer.Files.Count > 0 ? geminiTarget : null;
            int limit = assistant ? Coordination.AssistantBodyLimit : 4000;
            if (body.Length > limit)
            {
                SetHandoffNotice(composer, "正文最多 " + limit + " 字符。草稿已保留，可将长文作为附件发送。");
                return;
            }
            var files = composer.Files.ToArray();
            composer.Sending = true;
            composer.Frame.IsEnabled = false;
            SetHandoffNotice(composer, null);
            SyncComposerSend(composer);
            RequestItem created = null;
            CoordinationTicket question = null;
            try
            {
                string workId = work == null ? null : work.WorkId;
                if (assistant)
                    question = await Task.Run(() => _services.Coordination.RegisterAssistant(workId, title, body, files, shareTarget));
                else if (gemini)
                    created = await Task.Run(() => _services.Gemini.Publish(workId, title, body, files, geminiTarget, shareTarget, null));
                else created = await Task.Run(() => _dispatch.Publish(recipient, null, title, body, workId, files));
            }
            catch (Exception ex)
            {
                SetHandoffNotice(composer, "发送失败，草稿已保留：" + ex.Message);
                return;
            }
            finally
            {
                composer.Sending = false;
                composer.Frame.IsEnabled = true;
                SyncComposerSend(composer);
            }
            composer.Body.Clear();
            composer.Files.Clear();
            RefreshHandoffFiles(composer);
            composer.Work = question != null || _followWorkId != null ? work : null;
            SyncHandoffContext(composer);
            if (question != null)
            {
                if (_followWorkId == null) _requestAlert = AlertColor.None;
                RefreshView();
                composer.Body.Focus();
                try
                {
                    var sent = await Task.Run(() => _services.Coordination.Notify(question.Id));
                    if (sent.Latest.Status == Coordination.Unknown)
                        ShowBanner(sent.Latest.Note == CodexDesktopRelay.AwaitingDesktop ?
                            "原单已保存，等待 Codex 桌面送达回执。" : "已保存，提交结果待核对。", true);
                }
                catch (Exception error) { ShowBanner("问题已保存。" + error.Message, true); }
                return;
            }
            if (gemini)
            {
                RefreshView();
                await QueueWeb(created.Id, "Gemini");
                return;
            }
            bool hidden = (requestDestination != null && requestDestination != created.Destination) ||
                (requestState != null && requestState != created.State);
            ShowBanner("已加入本机队列 · " + created.Destination + " · 待转交" +
                (hidden ? "。当前筛选未显示该条。" : "。"), false);
            RefreshView();
            composer.Body.Focus();
        }

        private async Task PrepareGeminiForWork(string workId, bool retryAfterBlock)
        {
            try
            {
                var status = await Task.Run(() => _services.GeminiBinding.Request(workId, retryAfterBlock));
                if (status != null) ShowBanner(status, status == GeminiBinding.Blocked);
            }
            catch (Exception error) { ShowBanner(error.Message, true); }
        }

        private async Task QueueWorkBuddy(ComposerState composer)
        {
            if (composer.Work == null || composer.WorkBuddyTarget == null ||
                composer.MentionedWork.Count != 0 ||
                (String.IsNullOrWhiteSpace(composer.Body.Text) && composer.Files.Count == 0)) return;
            var work = composer.Work;
            string target = composer.WorkBuddyTarget;
            if (composer.WorkBuddyOriginal != null && composer.WorkBuddyOriginal != target) return;
            string root = composer.ThreadRoot;
            string body = composer.Body.Text.Trim();
            composer.Sending = true;
            composer.Frame.IsEnabled = false;
            SetHandoffNotice(composer, null);
            SyncComposerSend(composer);
            try
            {
                var files = composer.Files.ToArray();
                await Task.Run(() => _dispatch.Publish(WorkBuddyHistory.Provider, target, GetHandoffTitle(body), body, work.WorkId,
                    files, sharedWorkContext: root == null ? null : SharedConversation.BodyOnlyContext(root, null)));
                if (composer.Work != null && composer.Work.WorkId == work.WorkId && composer.ThreadRoot == root)
                {
                    composer.Body.Clear();
                    composer.Files.Clear();
                    RefreshHandoffFiles(composer);
                }
                else _handoffDrafts.Remove(HandoffDraftKey(work, root));
                RefreshView();
                composer.Body.Focus();
            }
            catch (Exception error) { SetHandoffNotice(composer, "草稿已保留。" + error.Message); }
            finally
            {
                composer.Sending = false;
                composer.Frame.IsEnabled = true;
                SyncComposerSend(composer);
            }
        }

        private async Task QueueWeb(string id, string provider, bool includeExistingAttachments = false)
        {
            try
            {
                var sent = await Task.Run(() => _services.Web(provider).Notify(id, includeExistingAttachments));
                ShowBanner(sent.Receipt ?? sent.State, sent.State == "受阻");
            }
            catch (Exception error) { ShowBanner("请求已保留。" + error.Message, true); }
            RefreshView();
        }
    }
}
