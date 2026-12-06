using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private Button _dotChatNavigation;
        private UIElement _dotChat;

        private Button BuildDotChatNavigation(ControlTemplate template)
        {
            var label = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            var icon = BuildRecipientIcon("Dot");
            icon.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(icon, Dock.Left);
            label.Children.Add(icon);
            label.Children.Add(new TextBlock { Text = "Dot", VerticalAlignment = VerticalAlignment.Center });
            var button = new Button {
                Content = label, Template = template, Tag = false, Height = 38,
                Cursor = Cursors.Hand, FontSize = 13.5, Padding = new Thickness(12, 0, 12, 0),
                Margin = new Thickness(0, 0, 0, 6), HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Center, Background = Brushes.Transparent, Foreground = CreateBrush("#CBD5E1")
            };
            AutomationProperties.SetName(button, "Dot");
            button.ToolTip = "打开内置 Dot 对话";
            button.Click += delegate { SwitchView(DotChatView); };
            return _dotChatNavigation = button;
        }

        private void SetDotChatSelected(bool active)
        {
            if (_dotChatNavigation == null) return;
            _dotChatNavigation.Tag = active;
            _dotChatNavigation.Background = active ? CreateBrush("#2563EB") : Brushes.Transparent;
            _dotChatNavigation.Foreground = active ? Brushes.White : CreateBrush("#CBD5E1");
            _dotChatNavigation.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            AutomationProperties.SetItemStatus(_dotChatNavigation, active ? "当前视图" : "");
        }

        private void ShowDotChat()
        {
            if (_dotChat == null) _dotChat = BuildDotChat();
            if (_contentHost.Content != _dotChat) _contentHost.Content = _dotChat;
        }

        private UIElement BuildDotChat()
        {
            var queue = _services.Dispatch;
            var panel = new DockPanel { Margin = new Thickness(18, 14, 18, 14), LastChildFill = true };
            AutomationProperties.SetName(panel, "内置 Dot 对话");
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10), MaxWidth = 1040 };
            DockPanel.SetDock(header, Dock.Top);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(actions, Dock.Right);
            var earlier = MakeActionButton("更早消息", "#FFFFFF", "#334155", "#CBD5E1");
            var refresh = MakeActionButton("刷新", "#FFFFFF", "#334155", "#CBD5E1");
            refresh.Margin = new Thickness(6, 0, 0, 0);
            actions.Children.Add(earlier);
            actions.Children.Add(refresh);
            header.Children.Add(actions);
            var heading = FollowHeading("Dot");
            heading.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(heading);
            panel.Children.Add(header);

            var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0), MaxWidth = 1040, LastChildFill = true };
            DockPanel.SetDock(footer, Dock.Bottom);
            var notice = FollowText("发给 Dot 的内容不会转给其他助手。", "#526075");
            DockPanel.SetDock(notice, Dock.Top);
            footer.Children.Add(notice);
            var composer = new ComposerState { IsAssistantChat = true, AssistantRecipient = "Dot" };
            composer.CanSubmit = () => !_services.UsesDemoData;
            footer.Children.Add(BuildComposer(composer));
            panel.Children.Add(footer);

            var messages = new StackPanel { Margin = new Thickness(16, 12, 16, 12), MaxWidth = 1006 };
            var transcript = new ScrollViewer { Content = messages, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            AutomationProperties.SetName(transcript, "Dot 对话记录");
            panel.Children.Add(new Border { Child = transcript, CornerRadius = new CornerRadius(12), Background = Brushes.White,
                BorderBrush = CreateBrush(WorkSurfaceOutline), BorderThickness = new Thickness(1) });

            int limit = 50;
            bool loading = false;
            string revision = null;
            Func<bool, bool, Task> load = async (force, older) => {
                if (loading) return;
                loading = true;
                try
                {
                    var next = queue.Revision();
                    if (!force && next == revision) return;
                    var data = await Task.Run(() => {
                        var rows = queue.Read().Where(DispatchQueue.IsDotChatMessage)
                            .OrderByDescending(row => row.CreatedAt, StringComparer.Ordinal).Take(limit + 1).ToList();
                        var replies = queue.ReadFeedback(DispatchQueue.DotChatWorkId)
                            .Where(row => row.Next != null && row.Project == "Dot")
                            .GroupBy(row => row.Next).ToDictionary(group => group.Key, group => group.First());
                        return Tuple.Create(rows, replies);
                    });
                    if (!panel.IsLoaded) return;
                    double offset = transcript.VerticalOffset, height = transcript.ExtentHeight;
                    bool bottom = transcript.ScrollableHeight - offset < 24;
                    earlier.IsEnabled = data.Item1.Count > limit;
                    messages.Children.Clear();
                    if (data.Item1.Count == 0) messages.Children.Add(FollowText("发一条消息给 Dot，也可以直接粘贴截图或拖入文件。", "#526075"));
                    foreach (var row in data.Item1.Take(limit).Reverse())
                    {
                        messages.Children.Add(RenderDotChatMessage(row, null));
                        WorkEvent reply;
                        if (data.Item2.TryGetValue(row.Id, out reply)) messages.Children.Add(RenderDotChatMessage(row, reply));
                    }
                    revision = next;
                    await panel.Dispatcher.InvokeAsync(new Action(() => {
                        if (older) transcript.ScrollToVerticalOffset(offset + Math.Max(0, transcript.ExtentHeight - height));
                        else if (bottom) transcript.ScrollToEnd();
                        else transcript.ScrollToVerticalOffset(offset);
                    }), DispatcherPriority.Loaded);
                }
                catch (Exception ex) { notice.Text = "暂时无法读取 Dot 对话：" + ex.Message; }
                finally { loading = false; }
            };
            composer.Submit = async () => {
                var body = composer.Body.Text;
                var files = composer.Files.ToArray();
                composer.Sending = true;
                composer.Frame.IsEnabled = false;
                SyncComposerSend(composer);
                try
                {
                    await Task.Run(() => queue.SendDotChat(body, files));
                    composer.Body.Clear();
                    composer.Files.Clear();
                    RefreshHandoffFiles(composer);
                    notice.Text = "已加入 Dot 收件队列，回复会显示在这里。";
                    await load(true, false);
                    transcript.ScrollToEnd();
                }
                catch (Exception ex) { notice.Text = "未投递，草稿已保留：" + ex.Message; }
                finally
                {
                    composer.Sending = false;
                    composer.Frame.IsEnabled = true;
                    SyncComposerSend(composer);
                    if (panel.IsVisible && IsActive) composer.Body.Focus();
                }
            };
            earlier.IsEnabled = false;
            earlier.Click += async (sender, args) => { if (!loading) { limit += 50; await load(true, true); } };
            refresh.Click += async (sender, args) => { await load(true, false); };
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            timer.Tick += async (sender, args) => {
                var selection = Keyboard.FocusedElement as TextBox;
                if (selection == null || !selection.IsReadOnly || selection.SelectionLength == 0) await load(false, false);
            };
            panel.Loaded += async (sender, args) => { timer.Start(); await load(true, false); };
            panel.Unloaded += delegate { timer.Stop(); };
            SyncComposerSend(composer);
            return panel;
        }

        private Border RenderDotChatMessage(RequestItem request, WorkEvent reply)
        {
            bool yours = reply == null;
            var stack = new StackPanel();
            stack.Children.Add(FollowCompact(yours ? "你 · " + request.State : "Dot", 12, yours ? "#4338CA" : "#047857"));
            var body = yours ? request.Body : ReplyMarkdown.FullEventText(_services.DataDirectory, reply);
            if (!String.IsNullOrWhiteSpace(body))
                stack.Children.Add(yours ? (UIElement)ConversationSelectableText(body, "发给 Dot 的消息")
                    : ConversationMarkdownBody(body, "Dot", "Dot 回复"));
            var tiles = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            if (yours && request.Attachments.Count > 0)
                foreach (var file in request.Attachments)
                    tiles.Children.Add(BuildWorkbenchAttachment(file.Name,
                        Path.Combine(_services.Dispatch.AttachmentFolder(request), Path.GetFileName(file.StorageKey)), null, null));
            Uri uri;
            if (!yours && Uri.TryCreate(reply.Link, UriKind.Absolute, out uri) && uri.IsFile)
                tiles.Children.Add(BuildWorkbenchAttachment(Path.GetFileName(uri.LocalPath), uri.LocalPath, null, null));
            if (tiles.Children.Count > 0) stack.Children.Add(tiles);
            return new Border { Child = stack, CornerRadius = new CornerRadius(10),
                HorizontalAlignment = yours ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                MaxWidth = yours ? 670 : 850, Margin = yours ? new Thickness(36, 4, 0, 4) : new Thickness(0, 4, 36, 4),
                Background = CreateBrush(yours ? "#EEF4FF" : "#FFFFFF"),
                BorderBrush = CreateBrush(yours ? "#D6E4FC" : WorkSurfaceOutline), BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 8, 12, 8) };
        }
    }
}
