using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace DailyWorkDesk
{
    public partial class MainWindow : Window
    {
        private Border _handoffComposer;
        private TextBox _handoffBody;
        private Button _handoffSend;
        private WrapPanel _handoffFiles;
        private Border _handoffContext;
        private TextBlock _handoffContextTitle;
        private TextBlock _handoffNotice;
        private Button _handoffUnlink;
        private CheckBox _includeFollowContext;
        private Expander _followContextDetails;
        private TextBlock _followContextPreview;
        private readonly Dictionary<string, RadioButton> _recipientPills = new Dictionary<string, RadioButton>();
        private WorkEvent _handoffWork;
        private string _handoffRecipient;
        private bool _handoffSending;
        private readonly List<RequestFileDraft> _handoffDraftFiles = new List<RequestFileDraft>();

        private Border BuildHandoffComposer()
        {
            var frame = new Border { Background = Brushes.White, BorderBrush = CreateBrush("#93C5FD"),
                BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(18, 4, 18, 9),
                Visibility = Visibility.Collapsed };
            var body = new StackPanel();
            frame.Child = body;

            var contextRow = new Grid { Margin = new Thickness(0, 0, 0, 7) };
            contextRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            contextRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _handoffContext = new Border { Background = CreateBrush("#EFF6FF"), BorderBrush = CreateBrush("#BFDBFE"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 0, 3, 0),
                HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
            var contextPill = new DockPanel();
            _handoffContext.Child = contextPill;
            var unlink = MakeActionButton("×", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            _handoffUnlink = unlink;
            unlink.Height = 23;
            unlink.BorderThickness = new Thickness(0);
            unlink.Padding = new Thickness(5, 0, 5, 0);
            unlink.ToolTip = "取消关联工作";
            AutomationProperties.SetName(unlink, "取消关联工作");
            unlink.Click += delegate { _handoffWork = null; SyncHandoffContext(); SyncHandoffSend(); SyncFollowContextPreview(); };
            DockPanel.SetDock(unlink, Dock.Right);
            contextPill.Children.Add(unlink);
            _handoffContextTitle = new TextBlock { Foreground = CreateBrush("#1E40AF"),
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 5, 0),
                FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            contextPill.Children.Add(_handoffContextTitle);
            contextRow.Children.Add(_handoffContext);
            var titleHint = new TextBlock { Text = "首行自动作为标题", Foreground = CreateBrush("#64748B"),
                FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            Grid.SetColumn(titleHint, 1);
            contextRow.Children.Add(titleHint);
            body.Children.Add(contextRow);

            var recipients = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
            recipients.Children.Add(new TextBlock { Text = "接手方标签", VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 10, 3) });
            foreach (string name in DispatchQueue.Destinations)
            {
                var pill = BuildRecipientPill(name);
                _recipientPills.Add(name, pill);
                recipients.Children.Add(pill);
            }
            body.Children.Add(recipients);

            _includeFollowContext = new CheckBox { Content = "随附最新工作摘要", Margin = new Thickness(0, 0, 0, 5),
                Visibility = Visibility.Collapsed };
            _followContextPreview = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = CreateBrush("#475569"),
                FontSize = 12, Margin = new Thickness(0, 0, 0, 6), Visibility = Visibility.Collapsed };
            _includeFollowContext.Checked += delegate { SyncFollowContextPreview(); };
            _includeFollowContext.Unchecked += delegate { SyncFollowContextPreview(); };
            body.Children.Add(_includeFollowContext);
            _followContextDetails = new Expander { Header = "预览将附带的摘要", Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 0, 0, 4), Content = new ScrollViewer { MaxHeight = 94,
                    Content = _followContextPreview, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
            body.Children.Add(_followContextDetails);

            _handoffBody = new TextBox { AcceptsReturn = true, MaxLength = 4000, Height = 61,
                TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(8, 6, 8, 6), BorderBrush = CreateBrush("#CBD5E1"),
                Margin = new Thickness(0, 0, 0, 7) };
            AutomationProperties.SetName(_handoffBody, "输入交接要求");
            AutomationProperties.SetHelpText(_handoffBody, "Ctrl+Enter 存入本机队列。首行自动作为标题。");
            _handoffBody.TextChanged += delegate { SyncHandoffSend(); };
            _handoffBody.PreviewKeyDown += async delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
                {
                    e.Handled = true;
                    await SendHandoff();
                }
                else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && TryAttachHandoffImage(false))
                {
                    e.Handled = true;
                }
            };
            body.Children.Add(_handoffBody);
            _handoffFiles = new WrapPanel();
            body.Children.Add(new ScrollViewer { MaxHeight = 62, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _handoffFiles });

            var toolbar = new DockPanel();
            _handoffSend = MakeActionButton("存入本机队列", "#2563EB", "#FFFFFF", "#2563EB");
            _handoffSend.MinWidth = 116;
            _handoffSend.FontWeight = FontWeights.SemiBold;
            _handoffSend.Click += async delegate { await SendHandoff(); };
            var sendGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sendGroup.Children.Add(_handoffSend);
            DockPanel.SetDock(sendGroup, Dock.Right);
            toolbar.Children.Add(sendGroup);

            var addFiles = MakeActionButton("+ 添加文件或图片", "#F8FAFC", "#334155", "#CBD5E1");
            addFiles.Margin = new Thickness(0, 0, 7, 4);
            addFiles.Click += delegate { PickHandoffFiles(); };
            var paste = MakeActionButton("粘贴截图", "#F8FAFC", "#334155", "#CBD5E1");
            paste.Margin = new Thickness(0, 0, 9, 4);
            paste.Click += delegate { TryAttachHandoffImage(true); };
            var addActions = new WrapPanel();
            addActions.Children.Add(addFiles);
            addActions.Children.Add(paste);
            toolbar.Children.Add(addActions);
            body.Children.Add(toolbar);

            _handoffNotice = new TextBlock { Foreground = CreateBrush("#B91C1C"), TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed, Margin = new Thickness(0, 3, 0, 0) };
            AutomationProperties.SetLiveSetting(_handoffNotice, AutomationLiveSetting.Polite);
            body.Children.Add(_handoffNotice);
            _recipientPills[DispatchQueue.ManualDestination].IsChecked = true;
            SyncHandoffSend();
            return frame;
        }

        private RadioButton BuildRecipientPill(string name)
        {
            var pill = new RadioButton { GroupName = "HandoffAssignees", Height = 30,
                Margin = new Thickness(0, 0, 6, 4), Foreground = CreateBrush("#334155"), Padding = new Thickness(9, 2, 9, 2) };
            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var icon = BuildRecipientIcon(name);
            icon.Margin = new Thickness(0, 0, 5, 0);
            content.Children.Add(icon);
            content.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
            pill.Content = content;
            AutomationProperties.SetName(pill, "选择 " + name);
            var template = new ControlTemplate(typeof(RadioButton));
            var border = new FrameworkElementFactory(typeof(Border));
            border.Name = "Pill";
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
            border.SetValue(Border.BackgroundProperty, CreateBrush("#F8FAFC"));
            border.SetValue(Border.BorderBrushProperty, CreateBrush("#CBD5E1"));
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            border.SetValue(Border.PaddingProperty, new Thickness(9, 0, 9, 0));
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
            pill.Checked += delegate { _handoffRecipient = name; SyncHandoffSend(); SyncFollowContextPreview(); };
            return pill;
        }

        private static FrameworkElement BuildRecipientIcon(string name)
        {
            return new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(3),
                Background = CreateBrush("#DBEAFE"), Child = new TextBlock { Text = name.Substring(0, 1),
                    Foreground = CreateBrush("#1E40AF"), FontSize = 10,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        }

        private void OpenHandoffComposer(WorkEvent work)
        {
            if (_handoffSending) return;
            if (_currentView == 0 || _currentView == 1) _followReturnView = _currentView;
            if (_followWorkId != work.WorkId) _includeFollowContext.IsChecked = false;
            _followWorkId = work.WorkId;
            if (String.IsNullOrWhiteSpace(_handoffBody.Text) && _handoffDraftFiles.Count == 0)
            {
                _handoffWork = work;
                SyncHandoffContext();
                SetHandoffNotice(null);
            }
            else if (_handoffWork == null || _handoffWork.WorkId != work.WorkId)
            {
                SetHandoffNotice("已保留当前草稿及关联工作。存入队列后可从另一张工作卡发起交接。");
            }
            SwitchView(3);
            _handoffBody.Focus();
        }

        private void SyncHandoffContext()
        {
            _handoffContext.Visibility = _handoffWork == null ? Visibility.Collapsed : Visibility.Visible;
            _handoffContextTitle.Text = _handoffWork == null ? "" : "关联工作：" + _handoffWork.Title;
            _handoffContextTitle.ToolTip = _handoffContextTitle.Text;
        }

        private void SyncHandoffSend()
        {
            if (_handoffSend == null) return;
            _handoffSend.Content = _handoffSending ? "正在保存…" : "存入本机队列";
            bool matches = _followWorkId == null || (_handoffWork != null && _handoffWork.WorkId == _followWorkId);
            _handoffSend.IsEnabled = !_handoffSending && matches && _handoffRecipient != null &&
                (!String.IsNullOrWhiteSpace(_handoffBody.Text) || _handoffDraftFiles.Count > 0);
            _handoffUnlink.Visibility = _followWorkId == null ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(_handoffSend, (string)_handoffSend.Content);
        }

        private void SetHandoffNotice(string message)
        {
            _handoffNotice.Text = message ?? "";
            _handoffNotice.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private void PickHandoffFiles()
        {
            var picker = new OpenFileDialog { Title = "添加交接附件", Multiselect = true, CheckFileExists = true,
                Filter = "所有文件 (*.*)|*.*" };
            if (picker.ShowDialog(this) != true) return;
            foreach (string path in picker.FileNames)
            {
                if (!_handoffDraftFiles.Any(item => String.Equals(item.SourcePath, path, StringComparison.OrdinalIgnoreCase)))
                    _handoffDraftFiles.Add(new RequestFileDraft { Name = System.IO.Path.GetFileName(path), SourcePath = path });
            }
            SetHandoffNotice(null);
            RefreshHandoffFiles();
        }

        private bool TryAttachHandoffImage(bool showEmpty)
        {
            try
            {
                if (!showEmpty && Clipboard.ContainsText()) return false;
                var bitmap = Clipboard.ContainsImage() ? Clipboard.GetImage() : null;
                if (bitmap == null)
                {
                    if (showEmpty) SetHandoffNotice("剪贴板中没有图片。");
                    return false;
                }
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = new MemoryStream())
                {
                    encoder.Save(stream);
                    _handoffDraftFiles.Add(new RequestFileDraft { Name = "截图-" +
                        WorkStore.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".png", ImageBytes = stream.ToArray() });
                }
                SetHandoffNotice(null);
                RefreshHandoffFiles();
                return true;
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                SetHandoffNotice("暂时无法读取剪贴板：" + ex.Message);
                return false;
            }
        }

        private void RefreshHandoffFiles()
        {
            _handoffFiles.Children.Clear();
            SyncHandoffSend();
            foreach (var attachment in _handoffDraftFiles)
            {
                var chip = new Border { CornerRadius = new CornerRadius(5), Background = CreateBrush("#F1F5F9"),
                    BorderBrush = CreateBrush("#CBD5E1"), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 6, 5) };
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                content.Children.Add(new TextBlock { Text = attachment.Name, ToolTip = attachment.Name, MaxWidth = 220,
                    TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(7, 0, 5, 0) });
                var remove = MakeActionButton("×", "#F1F5F9", "#475569", "#F1F5F9");
                remove.Height = 23;
                remove.Padding = new Thickness(5, 0, 5, 0);
                AutomationProperties.SetName(remove, "移除附件 " + attachment.Name);
                remove.Click += delegate { _handoffDraftFiles.Remove(attachment); RefreshHandoffFiles(); };
                content.Children.Add(remove);
                chip.Child = content;
                _handoffFiles.Children.Add(chip);
            }
        }

        private static string GetHandoffTitle(string body)
        {
            string first = body.Split('\n').Select(line => line.Trim()).First(line => line.Length > 0);
            if (first.Length <= 48) return first;
            int end = Char.IsHighSurrogate(first[47]) ? 47 : 48;
            return first.Substring(0, end) + "…";
        }

        private async Task SendHandoff()
        {
            if (_handoffSending || !_handoffSend.IsEnabled) return;
            string body = _handoffBody.Text.Trim();
            string recipient = _handoffRecipient;
            WorkEvent work = _handoffWork;
            string title = GetHandoffTitle(String.IsNullOrWhiteSpace(body) ? _handoffDraftFiles[0].Name : body);
            if (_includeFollowContext.Visibility == Visibility.Visible && _includeFollowContext.IsChecked == true)
            {
                try
                {
                    string context = GetFollowContext();
                    if (context != _followContextPreview.Text)
                    {
                        ShowFollowContext(context);
                        _followContextDetails.IsExpanded = true;
                        SetHandoffNotice("工作摘要刚更新，请核对后再存入队列。");
                        return;
                    }
                    body += Environment.NewLine + Environment.NewLine + "工作摘要（入队时）" + Environment.NewLine + context;
                    if (body.Length > 4000)
                    {
                        SetHandoffNotice("要求和摘要合计超过 4000 字符，请缩短要求或取消随附摘要。");
                        return;
                    }
                }
                catch (Exception ex) { SetHandoffNotice("读取工作摘要失败：" + ex.Message); return; }
            }
            var files = _handoffDraftFiles.ToArray();
            _handoffSending = true;
            _handoffComposer.IsEnabled = false;
            SetHandoffNotice(null);
            SyncHandoffSend();
            RequestItem created;
            try
            {
                created = await Task.Run(() => _dispatch.Publish(recipient, null, title, body,
                    work == null ? null : work.WorkId, files));
            }
            catch (Exception ex)
            {
                SetHandoffNotice("保存失败，草稿已保留：" + ex.Message);
                return;
            }
            finally
            {
                _handoffSending = false;
                _handoffComposer.IsEnabled = true;
                SyncHandoffSend();
            }
            _handoffBody.Clear();
            _handoffDraftFiles.Clear();
            RefreshHandoffFiles();
            _handoffWork = _followWorkId == null ? null : work;
            SyncHandoffContext();
            bool hidden = (requestDestination != null && requestDestination != created.Destination) ||
                (requestState != null && requestState != created.State);
            ShowBanner("已加入本机队列 · " + created.Destination + " · 待转交" +
                (hidden ? "。当前筛选未显示该条。" : "。"), false);
            RefreshView();
            _handoffBody.Focus();
        }
    }
}
