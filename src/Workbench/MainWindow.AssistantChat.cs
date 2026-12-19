using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private UIElement _assistantChat;
        private string _assistantChatTarget;

        private void ShowWorkAssistantChat()
        {
            CoordinationRoute route;
            try { route = _services.Coordination.CodexRouteFor(null); }
            catch (InvalidDataException ex)
            {
                _contentHost.Content = FollowText(ex.Message, "#9F1239");
                return;
            }
            var target = WorkAssistantLink(route);
            if (_assistantChat == null || _assistantChatTarget != target)
            {
                _assistantChatTarget = target;
                _assistantChat = target == null ? (UIElement)FollowText("请先配置工作助手的 Codex 对话。", "#526075")
                    : BuildAssistantChat(route, target);
            }
            if (_contentHost.Content != _assistantChat) _contentHost.Content = _assistantChat;
        }

        private UIElement BuildAssistantChat(CoordinationRoute route, string target)
        {
            var panel = new DockPanel { Margin = new Thickness(18, 14, 18, 14), LastChildFill = true };
            AutomationProperties.SetName(panel, "工作助手对话");
            var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 10), MaxWidth = 1040 };
            DockPanel.SetDock(heading, Dock.Top);
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(actions, Dock.Right);
            heading.Children.Add(actions);
            var refresh = MakeActionButton("刷新", "#FFFFFF", "#334155", "#CBD5E1");
            var earlier = MakeActionButton("更早消息", "#FFFFFF", "#334155", "#CBD5E1");
            var open = MakeActionButton("在 Codex 打开 ↗", "#FFFFFF", "#334155", "#CBD5E1");
            refresh.Margin = new Thickness(6, 0, 6, 0);
            actions.Children.Add(earlier);
            actions.Children.Add(refresh);
            actions.Children.Add(open);
            var title = FollowHeading(route.ThreadTitle);
            title.VerticalAlignment = VerticalAlignment.Center;
            heading.Children.Add(title);
            panel.Children.Add(heading);

            var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0), MaxWidth = 1040, LastChildFill = true };
            DockPanel.SetDock(footer, Dock.Bottom);
            var notice = FollowText("", "#526075");
            DockPanel.SetDock(notice, Dock.Top);
            footer.Children.Add(notice);
            var chatComposer = new ComposerState { IsAssistantChat = true };
            footer.Children.Add(BuildComposer(chatComposer));
            panel.Children.Add(footer);

            var messages = new StackPanel { Margin = new Thickness(16, 12, 16, 12), MaxWidth = 1006 };
            var transcript = new ScrollViewer { Content = messages, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            AutomationProperties.SetName(transcript, "Codex 原对话消息");
            panel.Children.Add(new Border { Child = transcript, CornerRadius = new CornerRadius(12), Background = Brushes.White,
                BorderBrush = CreateBrush(WorkSurfaceOutline), BorderThickness = new Thickness(1) });

            var history = new List<CodexChatMessage>();
            string cursor = null, revisionPath = null;
            DateTime readRevision = DateTime.MinValue;
            bool reading = false, attemptedRead = false, hasRead = false;
            string pendingBody = null, pendingTicket = null;
            chatComposer.CanSubmit = () => !_services.UsesDemoData && hasRead;
            Action sync = () => {
                refresh.IsEnabled = !reading;
                earlier.IsEnabled = !reading && !String.IsNullOrEmpty(cursor);
                SyncComposerSend(chatComposer);
            };
            Func<bool, Task> load = async older => {
                if (reading || (older && cursor == null)) return;
                reading = attemptedRead = true;
                if (!hasRead) notice.Text = "正在读取 Codex 原对话…";
                sync();
                try
                {
                    var requestedCursor = older ? cursor : null;
                    var page = await Task.Run(() => CodexDirectDelivery.ReadChat(route, AppDomain.CurrentDomain.BaseDirectory, requestedCursor));
                    var ids = new HashSet<string>(page.Messages.Select(message => message.Id), StringComparer.Ordinal);
                    int overlap = history.FindIndex(message => ids.Contains(message.Id));
                    var next = older ? page.Messages.Concat(history.Where(message => !ids.Contains(message.Id))).ToList()
                        : history.Take(Math.Max(0, overlap)).Concat(page.Messages).ToList();
                    bool firstRead = !hasRead;
                    if (older || overlap <= 0) cursor = page.Cursor;
                    if (!older) { revisionPath = page.RevisionPath; readRevision = page.Revision; }
                    hasRead = true;
                    if (firstRead) notice.Text = next.Count == 0 ? "此对话暂无文字消息。" : "";
                    if (!older && (pendingBody != null || pendingTicket != null) && page.Messages.Any(message => message.IsUser &&
                        !history.Any(previous => previous.Id == message.Id) &&
                        (pendingTicket == null ? message.Text == pendingBody : AssistantAttachmentTicketId(message.Text) == pendingTicket)))
                    {
                        pendingBody = pendingTicket = null;
                        notice.Text = "已在原对话中看到消息。";
                    }
                    if (!history.Select(message => message.Id + "\n" + message.Text)
                        .SequenceEqual(next.Select(message => message.Id + "\n" + message.Text)))
                    {
                        var offset = transcript.VerticalOffset;
                        var oldHeight = transcript.ExtentHeight;
                        bool atBottom = transcript.ScrollableHeight - offset < 24;
                        history = next;
                        messages.Children.Clear();
                        foreach (var message in history) messages.Children.Add(RenderAssistantChatMessage(message, route.ThreadId));
                        await panel.Dispatcher.InvokeAsync(new Action(() => {
                            if (older) transcript.ScrollToVerticalOffset(offset + Math.Max(0, transcript.ExtentHeight - oldHeight));
                            else if (firstRead || atBottom) transcript.ScrollToEnd();
                            else transcript.ScrollToVerticalOffset(offset);
                        }), DispatcherPriority.Loaded);
                    }
                }
                catch (Exception ex) { notice.Text = "原对话读取失败。 " + ex.Message; }
                finally { reading = false; sync(); }
            };

            chatComposer.Submit = async () => {
                string body = chatComposer.Body.Text;
                var files = chatComposer.Files.ToArray();
                chatComposer.Sending = true;
                chatComposer.Frame.IsEnabled = false;
                SetHandoffNotice(chatComposer, null);
                notice.Text = "正在投递到 " + route.ThreadTitle + "…";
                sync();
                try
                {
                    var receipt = await Task.Run(() => SendAssistantChatMessage(route, body, files));
                    notice.Text = receipt.Item2;
                    if (receipt.Item1)
                    {
                        pendingTicket = receipt.Item3;
                        pendingBody = pendingTicket == null ? body : null;
                        chatComposer.Body.Clear();
                        chatComposer.Files.Clear();
                        RefreshHandoffFiles(chatComposer);
                        await load(false);
                    }
                }
                catch (Exception ex) { notice.Text = "投递失败，草稿已保留。 " + ex.Message; }
                finally
                {
                    chatComposer.Sending = false;
                    chatComposer.Frame.IsEnabled = true;
                    sync();
                    if (chatComposer.Body.IsVisible && IsActive) chatComposer.Body.Focus();
                }
            };
            refresh.Click += async (sender, args) => { await load(false); };
            earlier.Click += async (sender, args) => { await load(true); };
            open.Click += delegate {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true }); }
                catch (Exception ex) { notice.Text = "无法打开 Codex。 " + ex.Message; }
            };

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            timer.Tick += async (sender, args) => {
                var selection = System.Windows.Input.Keyboard.FocusedElement as TextBox;
                if (selection != null && selection.IsReadOnly && selection.SelectionLength > 0) return;
                if (!String.IsNullOrEmpty(revisionPath) && File.GetLastWriteTimeUtc(revisionPath) != readRevision)
                    await load(false);
            };
            panel.Loaded += async (sender, args) => {
                timer.Start();
                if (!attemptedRead || (!String.IsNullOrEmpty(revisionPath) && File.GetLastWriteTimeUtc(revisionPath) != readRevision))
                    await load(false);
            };
            panel.Unloaded += delegate { timer.Stop(); };
            sync();
            return panel;
        }

        private Tuple<bool, string, string> SendAssistantChatMessage(CoordinationRoute route, string body, RequestFileDraft[] files)
        {
            var current = _services.Coordination.CodexRouteFor(null);
            if (WorkAssistantLink(current) != WorkAssistantLink(route))
                throw new InvalidDataException("工作助手绑定已变更，请核对发送目标。");
            if (files.Length > 0 || ModelSettings.Read(_services.DataDirectory).AutoSteerCodex)
            {
                var ticket = _services.Coordination.RegisterAssistantChat(route.ThreadId, GetHandoffTitle(body), body, files);
                try
                {
                    var sent = _services.Coordination.Notify(ticket.Id, false);
                    bool received = sent.DesktopDelivery != null ||
                        sent.Latest.Note.StartsWith(CodexDirectDelivery.Started, StringComparison.Ordinal) ||
                        sent.Latest.Note.StartsWith(CodexDirectDelivery.Steered, StringComparison.Ordinal);
                    string status = received ? "Codex 已接收。" :
                        sent.Latest.Status == Coordination.Queued ? "已保存，等待原对话接收。" : "已保存，等待桌面送达回执。";
                    return Tuple.Create(true, status, ticket.Id);
                }
                catch (Exception error)
                {
                    return Tuple.Create(true, "原单已保存，投递待核对。 " + error.Message, ticket.Id);
                }
            }
            string receipt;
            var directory = AppDomain.CurrentDomain.BaseDirectory;
            bool accepted = _services.Coordination.GuideBoundCodex(current, directory, body, out receipt, openThread: false);
            bool waiting = accepted && Coordination.IsCodexQueueReceipt(receipt, current.ThreadId);
            return Tuple.Create(accepted, waiting ? "已进入原对话队列，等待原对话接收。" :
                accepted ? "Codex 已接收。" : receipt, (string)null);
        }

        internal static string AssistantAttachmentTicketId(string text)
        {
            string relayTicket = null;
            if (text.StartsWith("[DWD-CODEX-RELAY ", StringComparison.Ordinal))
            {
                var envelope = Regex.Match(text, @"\A\[DWD-CODEX-RELAY (work-[a-f0-9]{32})\]\r?\n");
                if (!envelope.Success) return null;
                relayTicket = envelope.Groups[1].Value;
                text = text.Substring(envelope.Length);
            }
            if (!text.StartsWith("任务 · 每日工作台「问 Codex」", StringComparison.Ordinal)) return null;
            var marker = Regex.Match(text, @" --coord-read (work-[0-9a-f]{32}) --with-guidance --as-thread ");
            return marker.Success && (relayTicket == null || relayTicket == marker.Groups[1].Value) ? marker.Groups[1].Value : null;
        }

        private Border RenderAssistantChatMessage(CodexChatMessage message, string thread)
        {
            var stack = new StackPanel();
            stack.Children.Add(FollowCompact(message.IsUser ? "你" : "Codex", 12, "#4338CA"));
            var id = message.IsUser ? AssistantAttachmentTicketId(message.Text) : null;
            var ticket = id == null ? null : _services.Coordination.FindAssistantAttachmentMessage(id, thread);
            string body = ticket == null ? message.Text : ticket.Request.Body ?? "";
            Func<UIElement> render = () => message.IsUser
                ? (UIElement)ConversationSelectableText(body, "工作助手提问正文")
                : ConversationMarkdownBody(body, "Codex", "工作助手回复正文");
            string preview = ReplyMarkdown.InlineExcerpt(body);
            if (preview.Length < body.Length)
            {
                stack.Children.Add(ConversationSelectableText(preview + "…", "工作助手消息预览"));
                stack.Children.Add(DeferredDetail("查看全文", render));
            }
            else if (body.Length > 0) stack.Children.Add(render());
            if (ticket != null && ticket.AttachmentDirectory != null)
            {
                var attachments = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
                foreach (var file in ticket.Request.Attachments)
                    attachments.Children.Add(BuildWorkbenchAttachment(file.Name,
                        Path.Combine(ticket.AttachmentDirectory, Path.GetFileName(file.StorageKey)), null, null));
                stack.Children.Add(attachments);
            }
            return new Border { Child = stack, CornerRadius = new CornerRadius(10),
                HorizontalAlignment = message.IsUser ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                MaxWidth = message.IsUser ? 670 : 850,
                Margin = message.IsUser ? new Thickness(36, 4, 0, 4) : new Thickness(0, 4, 36, 4),
                Background = CreateBrush(message.IsUser ? "#EEF4FF" : "#FFFFFF"),
                BorderBrush = CreateBrush(message.IsUser ? "#D6E4FC" : WorkSurfaceOutline), BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 8, 12, 8) };
        }
    }
}
