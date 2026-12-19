using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private UIElement BuildCoordinationActivity(WorkEvent current, IList<WorkEvent> work)
        {
            var root = new StackPanel { Margin = new Thickness(0, 9, 0, 6) };
            var title = new DockPanel();
            var create = MakeActionButton("跨任务协作", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            create.IsEnabled = work.Count > 1;
            create.Click += delegate { OpenCoordinationDialog(current, work); };
            DockPanel.SetDock(create, Dock.Right);
            title.Children.Add(create);
            title.Children.Add(FollowHeading("关联事项"));
            root.Children.Add(title);

            foreach (var ticket in _services.Coordination.Read(current.WorkId))
                root.Children.Add(BuildCoordinationCard(ticket, current, work));
            return root;
        }

        private UIElement BuildCoordinationCard(CoordinationTicket ticket, WorkEvent current, IList<WorkEvent> work)
        {
            var summary = new StackPanel();
            var headline = new DockPanel();
            string state = CoordinationStageLabel(ticket.Latest.Status);
            var stageColor = ticket.Latest.Status == Coordination.Resolved ? "#14634C" :
                ticket.Latest.Status == Coordination.Unknown ? "#9F1239" : "#1D4ED8";
            var stage = FollowText(state, stageColor);
            stage.FontWeight = FontWeights.SemiBold;
            stage.Margin = new Thickness(8, 3, 0, 3);
            DockPanel.SetDock(stage, Dock.Right);
            headline.Children.Add(stage);
            headline.Children.Add(FollowHeading(ticket.Request.Title));
            summary.Children.Add(headline);
            summary.Children.Add(FollowText("处理方  ·  " + CoordinationHandler(ticket), "#475569"));

            var result = ticket.Events.LastOrDefault(entry => entry.Status == Coordination.Resolved);
            summary.Children.Add(FollowText(result == null ? "暂无结果" : ShortFeedback(result.Note),
                result == null ? "#64748B" : "#0F172A"));

            var details = new StackPanel { Margin = new Thickness(0, 5, 0, 0) };
            if (result != null && result.Note.Length > 280) details.Children.Add(FollowText(result.Note));
            bool fromOrigin = ticket.OriginWorkId == current.WorkId;
            string otherId = fromOrigin ? ticket.OwnerWorkId : ticket.OriginWorkId;
            var other = work.SingleOrDefault(item => item.WorkId == otherId);
            if (other != null)
            {
                var destination = MakeActionButton((fromOrigin ? "执行任务  →  " : "←  来源任务  ") + other.Title,
                    "#FFFFFF", "#1D4ED8", "#BFDBFE");
                destination.HorizontalAlignment = HorizontalAlignment.Left;
                destination.Click += delegate { OpenHandoffComposer(other); };
                details.Children.Add(destination);
            }
            foreach (var entry in ticket.Events.Where(item => item.Status != Coordination.Sending))
            {
                string raw;
                details.Children.Add(FollowText("●  " + CoordinationStageLabel(entry.Status) + "  ·  " +
                    FormatRequestTimestamp(entry.RecordedAt, out raw), "#475569"));
                if (entry.Link != null)
                {
                    var link = MakeActionButton(entry.Status == Coordination.Resolved ? "查看结果来源" : "查看回执来源",
                        "#FFFFFF", "#1D4ED8", "#BFDBFE");
                    link.HorizontalAlignment = HorizontalAlignment.Left;
                    link.Click += delegate { UseWorkLink(entry.Link, true); };
                    details.Children.Add(link);
                }
            }
            details.Children.Add(DeferredDetail("交接原文与附件", () => {
                var request = new StackPanel();
                request.Children.Add(FollowText(ticket.Request.Body));
                if (ticket.Request.Attachments.Count > 0)
                    request.Children.Add(BuildSavedAttachments(ticket.AttachmentDirectory, ticket.Request.Attachments));
                return request;
            }));
            summary.Children.Add(new Expander { Header = "过程与材料", Content = details, Margin = new Thickness(0, 4, 0, 0) });
            return FollowPanel(summary);
        }

        private static string CoordinationStageLabel(string state)
        {
            switch (state)
            {
                case Coordination.Pending: return "待转交";
                case Coordination.Sending: return "转交中";
                case Coordination.Queued: return "待接手";
                case Coordination.Unknown: return "投递待核对";
                case Coordination.Accepted: return "已接手";
                case Coordination.Forwarded: return "等待反馈";
                default: return state;
            }
        }

        private static string CoordinationHandler(CoordinationTicket ticket)
        {
            foreach (var entry in ticket.Events.Where(item => item.Status == Coordination.Forwarded || item.Status == Coordination.Resolved).Reverse())
            {
                Uri uri;
                if (!Uri.TryCreate(entry.Link, UriKind.Absolute, out uri)) continue;
                if (uri.Host == "gemini.google.com") return "Gemini · 本地 Codex 协调";
                if (uri.Host == "chat.deepseek.com") return "DeepSeek · 本地 Codex 协调";
            }
            return "本地 Codex";
        }

        private UIElement BuildAssistantConversation(string workId, List<CoordinationTicket> turns,
            List<WorkEvent> legacyReplies = null, List<RequestItem> legacyRequests = null)
        {
            var body = new StackPanel();
            var heading = new DockPanel();
            if (workId != null)
            {
                var bindings = MakeActionButton("联络与记忆", "#FFFFFF", "#1D4ED8", "#BFDBFE");
                bindings.Click += delegate { OpenWorkContactDialog(workId); };
                DockPanel.SetDock(bindings, Dock.Right);
                heading.Children.Add(bindings);
            }
            heading.Children.Add(FollowHeading("Codex 助手"));
            body.Children.Add(heading);
            try
            {
                var destination = _services.Coordination.CodexRouteFor(workId);
                if (destination != null)
                    body.Children.Add(FollowCompact("Codex 对话 · " + destination.ThreadTitle, 12, "#475569"));
            }
            catch (IOException) { body.Children.Add(FollowCompact("Codex 绑定暂不可读", 12, "#9A3412")); }
            catch (InvalidDataException) { body.Children.Add(FollowCompact("Codex 绑定需修正", 12, "#9A3412")); }
            catch (UnauthorizedAccessException) { body.Children.Add(FollowCompact("Codex 绑定暂不可读", 12, "#9A3412")); }
            var earlierTurns = turns.Skip(1).ToList();
            if (turns.Count == 0) body.Children.Add(FollowText("暂无交接", "#64748B"));
            else
            {
                var current = turns[0];
                body.Children.Add(BuildAssistantTurn(current));
                if (current.Latest.Status != Coordination.Resolved || ResultPaths(current.Latest).Count == 0)
                {
                    var previousOutput = earlierTurns.FirstOrDefault(turn =>
                        turn.Latest.Status == Coordination.Resolved && ResultPaths(turn.Latest).Count > 0);
                    if (previousOutput != null)
                    {
                        body.Children.Add(BuildAssistantTurn(previousOutput, true));
                        earlierTurns.Remove(previousOutput);
                    }
                }
            }
            if (earlierTurns.Count > 0)
            {
                body.Children.Add(DeferredDetail("以往交接 (" + earlierTurns.Count + ")", () => {
                    var earlier = new StackPanel();
                    foreach (var turn in earlierTurns) earlier.Children.Add(BuildAssistantTurn(turn));
                    return earlier;
                }));
            }
            if (legacyReplies != null && (legacyReplies.Count != 0 || legacyRequests.Count != 0))
            {
                var history = MakeActionButton("查看以往反馈", "#FFFFFF", "#334155", "#CBD5E1");
                history.HorizontalAlignment = HorizontalAlignment.Left;
                history.Click += delegate { OpenAgentHistory("Codex", legacyReplies, legacyRequests); };
                body.Children.Add(history);
            }
            return FollowPanel(body);
        }

        private UIElement BuildAssistantTurn(CoordinationTicket turn, bool previousOutput = false)
        {
            var card = new StackPanel();
            var last = turn.Latest;
            bool returned = last.Status == Coordination.Resolved;
            bool needsAnswer = turn.NeedsUserAnswer;
            string phase = returned ? "已返回" : needsAnswer ? "待你确认" :
                last.Status == Coordination.AssistantBlocked || last.Status == Coordination.Unknown ? "需处理" :
                last.Status == Coordination.Pending || last.Status == Coordination.Sending || last.Status == Coordination.Queued ? "待处理" : "处理中";
            var header = new DockPanel();
            var badge = CreateRequestStateBadge(returned ? "完成" : phase == "需处理" || needsAnswer ? "受阻" :
                phase == "待处理" ? "待转交" : "处理中", phase);
            DockPanel.SetDock(badge, Dock.Left);
            header.Children.Add(badge);
            var detailToggle = MakeActionButton("查看详情", "#FFFFFF", "#334155", "#DCE2EC");
            detailToggle.Height = 25;
            DockPanel.SetDock(detailToggle, Dock.Right);
            header.Children.Add(detailToggle);
            string shortTitle = ResultGlance(turn.Request.Title, "交接事项");
            var title = FollowCompact(previousOutput ? "上一轮产出 · " + shortTitle : shortTitle, 13, "#0F172A");
            title.FontWeight = FontWeights.SemiBold;
            title.VerticalAlignment = VerticalAlignment.Center;
            title.Margin = new Thickness(0, 0, 8, 0);
            header.Children.Add(title);
            card.Children.Add(header);

            if (returned)
            {
                if (turn.DesignPartner == "Gemini")
                    AddDotSummary(card, turn.OwnerWorkId, new ConversationMessage { Id = turn.Id + ":response", Author = "Gemini",
                        QuestionId = turn.Id + ":request", Text = last.Note, Result = last });
                var files = ResultPaths(last, includeReply: turn.Request.AssistantAction != Coordination.CreateWorkAction,
                    author: turn.DesignPartner ?? "Codex");
                if (files.Count > 0) card.Children.Add(BuildFeedbackResults(files));
                var summary = FollowCompact(ResultGlance(last.Note, "查看完整回复"), 12, "#475569");
                summary.Margin = new Thickness(0, 5, 0, 0);
                card.Children.Add(summary);
                if (turn.Request.AssistantAction == Coordination.CreateWorkAction)
                {
                    var open = MakeActionButton("查看新工作", "#FFFFFF", "#1D4ED8", "#BFDBFE");
                    open.HorizontalAlignment = HorizontalAlignment.Left;
                    open.Margin = new Thickness(0, 5, 0, 0);
                    open.Click += delegate {
                        var created = _services.Read(_services.Today.Date).Work.FirstOrDefault(item => item.WorkId == turn.Id);
                        if (created == null) return;
                        _followReturnView = 3;
                        OpenHandoffComposer(created);
                    };
                    card.Children.Add(open);
                }
            }
            if (needsAnswer)
            {
                card.Children.Add(FollowText(last.Note.Substring(Coordination.UserQuestionPrefix.Length)));
                var reply = MakeActionButton("回复 Codex", "#EFF6FF", "#1D4ED8", "#BFDBFE");
                reply.HorizontalAlignment = HorizontalAlignment.Left;
                reply.Click += delegate {
                    var current = _services.Read(_services.Today).Work.SingleOrDefault(item => item.WorkId == turn.Request.WorkId);
                    if (current == null || primaryComposer.Sending) return;
                    OpenHandoffComposer(current);
                    SelectComposerRecipient(primaryComposer, "Codex");
                };
                if (turn.Request.WorkId != null) card.Children.Add(reply);
            }
            var detail = new ScrollViewer { Visibility = Visibility.Collapsed, MaxHeight = 240,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 6, 0, 0) };
            detailToggle.Click += delegate {
                bool open = detail.Visibility != Visibility.Visible;
                detail.Content = open ? BuildAssistantDetails(turn) : null;
                detail.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                detailToggle.Content = open ? "收起详情" : "查看详情";
            };
            card.Children.Add(detail);
            return FollowPanel(card);
        }

        private UIElement BuildAssistantDetails(CoordinationTicket turn)
        {
            var content = new StackPanel();
            var last = turn.Latest;
            if (last.Status == Coordination.Resolved)
            {
                content.Children.Add(FollowHeading(turn.DesignPartner == null ? "结果原文" : turn.DesignPartner + " 总结"));
                content.Children.Add(FollowText(last.Note));
                if (!String.IsNullOrWhiteSpace(turn.CodexReview))
                {
                    content.Children.Add(FollowHeading("Codex 核对与补充"));
                    content.Children.Add(FollowText(turn.CodexReview));
                }
                if (last.Link != null && ResultLocalPath(last.Link) == null)
                {
                    var source = MakeActionButton("查看总结来源", "#FFFFFF", "#1D4ED8", "#BFDBFE");
                    source.HorizontalAlignment = HorizontalAlignment.Left;
                    source.Click += delegate { UseWorkLink(last.Link, true); };
                    content.Children.Add(source);
                }
            }
            else content.Children.Add(FollowText(turn.NeedsUserAnswer ? last.Note : AssistantPhase(turn), "#475569"));
            content.Children.Add(new Expander { Header = "提问原文", Content = FollowText(turn.Request.Body),
                Margin = new Thickness(0, 8, 0, 4) });
            if (turn.Request.SharedWorkContext != null)
                content.Children.Add(new Expander { Header = "发送时的工作进展", Content = FollowText(turn.Request.SharedWorkContext) });
            if (turn.Request.Attachments != null && turn.Request.Attachments.Count != 0)
                content.Children.Add(DeferredDetail("原始附件 (" + turn.Request.Attachments.Count + ")",
                    () => BuildAssistantAttachments(turn)));
            return content;
        }

        private UIElement BuildAssistantAttachments(CoordinationTicket turn)
        {
            var assets = new StackPanel();
            assets.Children.Add(BuildSavedAttachments(turn.AttachmentDirectory, turn.Request.Attachments));
            var open = MakeActionButton("打开原始附件文件夹", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            open.HorizontalAlignment = HorizontalAlignment.Left;
            open.Click += delegate {
                try
                {
                    if (!Directory.Exists(turn.AttachmentDirectory)) throw new DirectoryNotFoundException("本机附件文件夹已不存在。");
                    Process.Start(new ProcessStartInfo(turn.AttachmentDirectory) { UseShellExecute = true });
                }
                catch (Exception error) { ShowBanner("无法打开本机附件：" + error.Message, true); }
            };
            assets.Children.Add(open);
            return assets;
        }

        private static string AssistantPhase(CoordinationTicket turn)
        {
            switch (turn.Latest.Status)
            {
                case Coordination.Pending: return "已保存";
                case Coordination.Sending: return "提交给 Codex 中";
                case Coordination.Queued:
                    if (turn.Latest.Note.StartsWith(CodexDirectDelivery.Steered, StringComparison.Ordinal)) return "已引导";
                    if (turn.Latest.Note.StartsWith(CodexDesktopSteer.Invoked, StringComparison.Ordinal)) return "已触发引导";
                    if (turn.Latest.Note.StartsWith(CodexDesktopSteer.Unconfirmed, StringComparison.Ordinal)) return "引导待核对";
                    if (turn.DesktopDelivery != null) return "已送达";
                    if (turn.Latest.Note.StartsWith(CodexDirectDelivery.Started, StringComparison.Ordinal)) return "已启动回合";
                    return "等待 Codex";
                case Coordination.Unknown: return "提交待核对";
                case Coordination.Accepted: return "Codex 已接手";
                case Coordination.AwaitOptimization: return "摘要整理中…";
                case Coordination.SummaryOptimized: return "摘要已优化";
                case Coordination.AwaitPlan: return turn.Request.MentionContext == null ? "待出设计建议" : "等待 " + turn.DesignPartner + " 初稿";
                case Coordination.PlanReady: return turn.Request.MentionContext == null ? "Codex 实现中" : "Codex 核对中";
                case Coordination.Implemented: return turn.Request.MentionContext == null ? "实现已验证" : "Codex 已核对";
                case Coordination.AwaitSummary: return "待出结果总结";
                case Coordination.AssistantBlocked: return turn.NeedsUserAnswer ? "待你确认" : "需要处理";
                case Coordination.Resolved: return "已回复";
                default: return turn.Latest.Status;
            }
        }

        private UIElement LocalImagePreview(string path, string label)
        {
            var bitmap = ReadAttachmentBitmap(path, null, 1000);
            if (bitmap == null && !File.Exists(path)) return FollowText("结果图片暂不可读。", "#64748B");
            var open = MakeActionButton(label, "#FFFFFF", "#1D4ED8", "#BFDBFE");
            if (bitmap != null)
            {
                open.Content = new Image { Source = bitmap, MaxHeight = 245, Stretch = Stretch.Uniform };
                open.Height = Double.NaN;
            }
            open.HorizontalAlignment = HorizontalAlignment.Left;
            AutomationProperties.SetName(open, label);
            open.ToolTip = label;
            open.Click += delegate { UseWorkLink(path, true); };
            return open;
        }

        private void OpenWorkContactDialog(string workId)
        {
            WorkContactReport report;
            string saved;
            try
            {
                report = _services.Coordination.ReadWorkBindings(workId).Single();
                saved = _services.Coordination.ReadSharedMemory(workId);
            }
            catch (Exception error) { ShowBanner(error.Message, true); return; }

            var dialog = new Window { Owner = this, Title = "联络与记忆", Width = 650, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = FontFamily, FontSize = 14,
                Background = CreateBrush("#F8FAFC") };
            var form = new StackPanel { Margin = new Thickness(18) };
            form.Children.Add(FollowHeading(report.Title));
            var connectionStatus = new Dictionary<string, TextBlock>(StringComparer.Ordinal);
            foreach (var contact in report.Contacts.Concat(new[] { WorkBindings.Dot() }))
            {
                var row = new DockPanel { Margin = new Thickness(0, 4, 0, 6) };
                if (contact.Target != null)
                {
                    var open = MakeActionButton(contact.Agent == DispatchQueue.DotDestination ? "打开 Dot" : "打开对话",
                        "#FFFFFF", "#1D4ED8", "#BFDBFE");
                    open.ToolTip = contact.Target;
                    open.Click += delegate {
                        if (contact.Agent != "WorkBuddy") { OpenConversationSource(contact.Target); return; }
                        try { _services.Coordination.OpenBoundConversation(workId, contact.Agent); }
                        catch (Exception error) { ShowBanner(error.Message, true); }
                    };
                    DockPanel.SetDock(open, Dock.Right);
                    row.Children.Add(open);
                }
                var text = new StackPanel();
                text.Children.Add(FollowText(contact.Agent + " · " + contact.Status +
                    (contact.Title == null ? "" : " · " + contact.Title)));
                text.Children.Add(FollowCompact(contact.Method, 12, "#475569"));
                var state = FollowCompact(contact.LiveStatus ?? "", 12, "#475569");
                connectionStatus.Add(contact.Agent, state);
                text.Children.Add(state);
                row.Children.Add(text);
                form.Children.Add(row);
            }
            var check = MakeActionButton("核查连接", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            check.Click += async delegate {
                check.IsEnabled = false;
                try
                {
                    var checkedReport = await Task.Run(() => _services.Coordination.ReadWorkBindings(workId, true).Single());
                    foreach (var contact in checkedReport.Contacts)
                        connectionStatus[contact.Agent].Text = contact.LiveStatus ?? contact.Status;
                    connectionStatus[DispatchQueue.DotDestination].Text = WorkBindings.Dot(true).LiveStatus;
                }
                catch (Exception error) { ShowBanner(error.Message, true); }
                finally { check.IsEnabled = true; }
            };
            form.Children.Add(check);
            form.Children.Add(FollowHeading("共享记忆"));
            form.Children.Add(FollowCompact("保存拟随该工作交接发送的目标、已核实证据、决定和待决问题。附件在输入区按本轮选择。", 12, "#475569"));
            var memory = new TextBox { Text = saved ?? "", Height = 132, MaxLength = Coordination.SharedMemoryLimit,
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(6),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            AutomationProperties.SetName(memory, "共享记忆");
            form.Children.Add(memory);
            var errorText = FollowText("", "#9F1239");
            form.Children.Add(errorText);
            var save = MakeActionButton("保存共享记忆", "#2563EB", "#FFFFFF", "#1D4ED8");
            save.HorizontalAlignment = HorizontalAlignment.Right;
            save.Click += delegate {
                try { _services.Coordination.SetSharedMemory(workId, memory.Text); }
                catch (Exception error) { errorText.Text = error.Message; return; }
                dialog.Close();
            };
            form.Children.Add(save);
            dialog.Content = form;
            dialog.ShowDialog();
        }

        private Button BuildWorkBindingsButton(string workId)
        {
            var button = MakeActionButton("绑定对话", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            var face = new StackPanel { Orientation = Orientation.Horizontal };
            face.Children.Add(new System.Windows.Shapes.Path {
                Data = Geometry.Parse("M 2,2 L 14,2 Q 16,2 16,4 L 16,10 Q 16,12 14,12 L 8,12 4,15 4,12 2,12 Q 1,12 1,10 L 1,4 Q 1,2 2,2 M 5,6 L 12,6 M 5,9 L 10,9"),
                Stroke = button.Foreground, StrokeThickness = 1.25, Stretch = Stretch.Uniform,
                Width = 15, Height = 15, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center
            });
            face.Children.Add(new TextBlock { Text = "绑定对话", VerticalAlignment = VerticalAlignment.Center });
            button.Content = face;
            button.HorizontalAlignment = HorizontalAlignment.Right;
            button.Margin = new Thickness(0, 9, 0, 0);
            AutomationProperties.SetName(button, "绑定对话");
            button.Click += delegate { OpenWorkBindingsEditor(workId); };
            return button;
        }

        private void OpenWorkBindingsEditor(string workId)
        {
            WorkContactReport report;
            try { report = _services.Coordination.ReadWorkBindings(workId).Single(); }
            catch (Exception error) { ShowBanner(error.Message, true); return; }
            var dialog = new Window { Owner = this, Title = "绑定对话", Width = 880, Height = 610, MinWidth = 610,
                MaxHeight = SystemParameters.WorkArea.Height - 24,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                FontFamily = FontFamily, FontSize = 14, Background = CreateBrush("#F8FAFC") };
            var form = new DockPanel { Margin = new Thickness(18) };
            var heading = FollowHeading(report.Title);
            heading.Margin = new Thickness(0, 0, 0, 12);
            DockPanel.SetDock(heading, Dock.Top);
            form.Children.Add(heading);
            var close = MakeActionButton("关闭", "#FFFFFF", "#334155", "#CBD5E1");
            close.IsCancel = true;
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.Margin = new Thickness(0, 9, 0, 0);
            close.Click += delegate { dialog.Close(); };
            DockPanel.SetDock(close, Dock.Bottom);
            form.Children.Add(close);
            try { form.Children.Add(BuildWorkBindingPages(report)); }
            catch (Exception error) { ShowBanner("群成员绑定读取失败。"+error.Message,true); return; }
            dialog.Content = form;
            dialog.ShowDialog();
        }

        private FrameworkElement BuildWorkBindingPages(WorkContactReport report)
        {
            var work = report.WorkId;
            var snapshot = _services.BotWorkspace.Open(work, report.Title);
            var members = TaskGroupMember.ListFor(work, report.Title, snapshot.Roster,
                provider => _services.AvailableBotTarget(work, provider));
            var panel = new DockPanel();
            var rail = new ListBox { Width = 212, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0,0,10,0) };
            AutomationProperties.SetName(rail, "群成员绑定");
            ScrollViewer.SetHorizontalScrollBarVisibility(rail, ScrollBarVisibility.Disabled);
            DockPanel.SetDock(rail, Dock.Left);
            panel.Children.Add(rail);
            var pane = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            panel.Children.Add(pane);
            var pages = new Dictionary<string,UIElement>();
            rail.SelectionChanged += (sender,args) => {
                if (args.OriginalSource != rail || rail.SelectedItem == null) return;
                pane.Content = pages[(string)((ListBoxItem)rail.SelectedItem).Tag];
                pane.ScrollToTop();
            };
            Action<string,string,string,string,UIElement> add = (key,name,provider,kind,element) => {
                var title = new TextBlock { Text=name, TextWrapping=TextWrapping.Wrap, FontWeight=FontWeights.SemiBold };
                var header = new StackPanel { Margin = new Thickness(6,5,6,5) };
                header.Children.Add(title);
                header.Children.Add(FollowCompact(provider+" · "+kind,11,"#475569"));
                var item = new ListBoxItem { Tag=key, Content=header, ToolTip=name+" · "+provider+" · "+kind };
                AutomationProperties.SetName(item,name+" · "+provider+" · "+kind);
                pages.Add(key,element);
                rail.Items.Add(item);
            };
            foreach (var member in members.Where(m => m.IsRole))
            {
                var choice = snapshot.Manage.Single(c => c.Key == member.Key);
                add(member.Key, member.Name, member.Provider, "独立对话", BuildMemberBinding(report, choice));
            }
            foreach (var contact in report.Contacts)
            {
                var member = members.SingleOrDefault(m => m.Key == contact.Agent);
                var name = member == null ? contact.Agent : member.Name;
                var card = new StackPanel();
                var state = FollowCompact("",12,"#475569");
                state.Margin = new Thickness(12,10,12,0);
                card.Children.Add(state);
                card.Children.Add(BuildWorkBindingRow(work,contact,binding => {
                    state.Text = name+" · "+(binding.Dedicated ? "工作主对话" : "配置工作主对话");
                }));
                add(contact.Agent,name,contact.Agent,"工作主对话",card);
            }
            var dot = new StackPanel { Margin = new Thickness(12) };
            dot.Children.Add(FollowHeading("Dot · 全局入口"));
            var open = MakeActionButton("打开 Dot", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            open.HorizontalAlignment = HorizontalAlignment.Left;
            open.Margin = new Thickness(0, 8, 0, 0);
            open.IsEnabled = !_services.UsesDemoData;
            open.Click += delegate { OpenConversationSource(WorkBindings.Dot().Target); };
            dot.Children.Add(open);
            var local = members.SingleOrDefault(m => m.Key == "Dot");
            add("Dot",local == null ? "Dot" : local.Name,"Dot","全局入口",dot);
            rail.SelectedIndex = 0;
            return panel;
        }

        private FrameworkElement BuildMemberBinding(WorkContactReport report, BotChoice choice)
        {
            string work=report.WorkId, provider=choice.Agent.Provider, key=choice.Key;
            var bot = choice.Existing;
            bool codex = choice.Agent.Independent;
            var body = new StackPanel { Margin=new Thickness(12) };
            body.Children.Add(FollowHeading(bot.Name));
            body.Children.Add(FollowCompact(provider+" · 独立对话",12,"#475569"));
            var input = new TextBox { Text=bot.Target, IsReadOnly=codex, Padding=new Thickness(7),
                Margin=new Thickness(0,10,0,7), TextWrapping=TextWrapping.Wrap };
            AutomationProperties.SetName(input,bot.Name+" 原对话链接");
            body.Children.Add(input);
            var actions=new WrapPanel();
            var threads = new ComboBox { Visibility=Visibility.Collapsed, Margin=new Thickness(0,0,0,7), MaxDropDownHeight=300 };
            AutomationProperties.SetName(threads,"选择 "+bot.Name+" 的对话");
            body.Children.Add(threads);
            var save = MakeActionButton(codex ? "选择已有对话" : "保存绑定","#2563EB","#FFFFFF","#2563EB");
            var open = MakeActionButton("打开原对话","#FFFFFF","#1D4ED8","#BFDBFE");
            var check = MakeActionButton("核对成员绑定","#FFFFFF","#1D4ED8","#BFDBFE");
            foreach (var button in new[] { save, open, check }) {
                button.Margin=new Thickness(0,0,7,5);
                actions.Children.Add(button);
            }
            actions.IsEnabled=!_services.UsesDemoData;
            body.Children.Add(actions);
            var status=FollowText("","#475569");
            var details=FollowText("","#475569");
            body.Children.Add(status);
            body.Children.Add(details);
            var workspace=_services.BotWorkspace;
            Func<BotWorkspaceSnapshot,BotChoice> current = snapshot => {
                var live = snapshot.Manage.SingleOrDefault(c => c.Key==key && c.Agent.Provider==provider);
                if (live==null || live.Existing==null || !live.Existing.Joined ||
                    live.Binding!=bot.BindingKey || live.Caption!=bot.Name || live.Existing.Role!=bot.Role)
                    throw new InvalidDataException("成员或原对话已变化，请重新打开绑定窗口。");
                return live;
            };
            Action refresh = () => {
                details.Text="";
                current(workspace.Open(work,report.Title));
                if (codex) { details.Text=bot.ThreadTitle ?? ""; return; }
                var chat=_services.Conversation;
                chat.BotRoutes.Check(work,bot);
                var source=chat.SourceForTarget(work,provider,bot.Target);
                string channel = provider=="Gemini" ? (chat.PrefersDailyGemini(work,bot.Target) ? "日常 Chrome" : "专用 Chrome") :
                    provider=="DeepSeek" ? "日常 Chrome" : "本机应用";
                details.Text = "当前通道 · "+channel+"\n该成员最近归集 · "+(source==null ? "暂无记录" : source.State);
            };
            check.Click += delegate {
                try {
                    refresh();
                    status.Text = input.Text.Trim()==bot.Target && threads.SelectedItem==null ? "已核对该成员的绑定，未操作网页。" : "链接尚未保存，显示的是当前绑定。";
                } catch (Exception error) { status.Text=error.Message; }
            };
            open.Click += async delegate {
                actions.IsEnabled=input.IsEnabled=false;
                try {
                    if (input.Text.Trim()!=bot.Target || (threads.Visibility==Visibility.Visible && threads.SelectedItem!=null)) throw new InvalidDataException("请先保存该成员的原对话链接。");
                    refresh();
                    var target=bot.Target;
                    if (codex) OpenConversationSource(target,work);
                    else await Task.Run(() => _services.Coordination.OpenBoundWebSource(provider,target,work));
                    status.Text="已请求打开「"+bot.Name+"」的原对话。";
                } catch (Exception error) { status.Text=error.Message; }
                finally { actions.IsEnabled=input.IsEnabled=true; }
            };
            save.Click += async delegate {
                var dialog=Window.GetWindow(body);
                System.ComponentModel.CancelEventHandler waitForSave=(sender,args)=>args.Cancel=true;
                dialog.Closing+=waitForSave;
                actions.IsEnabled=input.IsEnabled=threads.IsEnabled=false;
                try {
                    var snapshot=workspace.Open(work,report.Title);
                    var live=current(snapshot);
                    if (codex) {
                        if (threads.Visibility!=Visibility.Visible) {
                            status.Text="正在读取本机可用对话…";
                            threads.ItemsSource=await Task.Run(()=>workspace.Available(snapshot,live));
                            threads.SelectedIndex=-1;
                            threads.Visibility=Visibility.Visible;
                            save.Content="保存绑定";
                            threads.IsEnabled=true;
                            if (body.IsVisible) threads.IsDropDownOpen=true;
                            status.Text="选择一条可用对话后保存。";
                            return;
                        }
                        var picked=threads.SelectedItem as RoleThread;
                        if (picked==null) throw new InvalidDataException("请先选择对话。");
                        var change=new BotSetup {
                            Name=bot.Name, Join=bot.Joined, Duties=bot.Role, Conversation=BotConversation.Pick, Thread=picked
                        };
                        status.Text="正在保存成员绑定…";
                        bot=await Task.Run(()=>workspace.Save(snapshot,live,change));
                        threads.ItemsSource=null;
                        threads.Visibility=Visibility.Collapsed;
                        save.Content="选择已有对话";
                    } else {
                        bot=workspace.Save(snapshot,live,new BotSetup {
                            Name=bot.Name, Join=bot.Joined, Conversation=BotConversation.Link, Link=input.Text
                        });
                    }
                    input.Text=bot.Target;
                    refresh();
                    status.Text="已保存「"+bot.Name+"」的独立绑定。";
                } catch (Exception error) { status.Text=error.Message; }
                finally {
                    dialog.Closing-=waitForSave;
                    actions.IsEnabled=input.IsEnabled=threads.IsEnabled=true;
                }
            };
            body.Loaded += delegate {
                try { refresh(); } catch (Exception error) { status.Text=error.Message; }
            };
            return body;
        }



        private UIElement BuildGeminiWorkflowEditor(bool expanded = false)
        {
            return BuildGlobalWorkflowEditor("全局 Gemini 调用工作规程", "全局 Gemini 工作规程正文",
                Coordination.GeminiWorkflowLimit, _services.Coordination.ReadGeminiWorkflow(),
                _services.Coordination.ApplyGeminiWorkflow, expanded);
        }

        private UIElement BuildWorkBuddyWorkflowEditor()
        {
            return BuildGlobalWorkflowEditor("全局 WorkBuddy 工作流程", "全局 WorkBuddy 工作流程正文",
                Coordination.WorkBuddyWorkflowLimit, _services.Coordination.ReadWorkBuddyWorkflow(),
                _services.Coordination.ApplyWorkBuddyWorkflow, true, Coordination.WorkBuddyWorkflowTemplate);
        }

        private UIElement BuildGlobalWorkflowEditor(string title, string editorName, int limit, string applied,
            Func<string, string, string> apply, bool expanded, string template = null)
        {
            var panel = new StackPanel { Margin = new Thickness(4, 6, 4, 8) };
            var editor = new TextBox { Text = applied ?? "", Height = 210, AcceptsReturn = true,
                MaxLength = limit, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(7) };
            AutomationProperties.SetName(editor, editorName);
            panel.Children.Add(editor);
            var save = MakeActionButton("保存并应用", "#2563EB", "#FFFFFF", "#1D4ED8");
            save.HorizontalAlignment = HorizontalAlignment.Left;
            save.Margin = new Thickness(0, 6, 0, 2);
            if (template == null) panel.Children.Add(save);
            else
            {
                var actions = new WrapPanel();
                actions.Children.Add(save);
                var loadTemplate = MakeActionButton("填入默认模板", "#EFF6FF", "#1D4ED8", "#BFDBFE");
                loadTemplate.Margin = new Thickness(8, 6, 0, 2);
                loadTemplate.ToolTip = "用默认模板替换编辑区内容，保存后应用。";
                loadTemplate.Click += delegate { editor.Text = template; };
                actions.Children.Add(loadTemplate);
                panel.Children.Add(actions);
            }
            var status = FollowText(applied == null ? "尚未设置全局工作规程。" : "所有已有工作和新建工作共用此规程。", "#475569");
            panel.Children.Add(status);
            editor.TextChanged += delegate { status.Text = "编辑待应用。"; };
            save.Click += delegate {
                try
                {
                    applied = apply(editor.Text, applied);
                    status.Text = applied == null ? "已清除全局工作规程。" : "已应用到所有工作（包括今后新建的工作）。";
                }
                catch (Exception error) { status.Text = error.Message; }
            };
            return new Expander { Header = title, IsExpanded = expanded, Content = panel, Margin = new Thickness(0, 5, 0, 6) };
        }

        private UIElement BuildWorkBindingRow(string workId, WorkContact contact, Action<WorkContact> updateState)
        {
            var provider = contact.Agent;
            bool web = provider == "Gemini" || provider == "DeepSeek";
            var body = new StackPanel { Margin = new Thickness(12) };
            var heading = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            heading.Children.Add(FollowHeading(provider));
            var label = FollowCompact("", 12);
            var chip = new Border { Child = label, CornerRadius = new CornerRadius(11),
                Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(9, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center };
            heading.Children.Add(chip);
            body.Children.Add(heading);
            body.Children.Add(FollowCompact("原对话链接或会话编号", 11.5, "#475569"));
            var controls = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
            var open = MakeActionButton(web ? "核对或恢复原对话" : "打开对话", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            var save = MakeActionButton("保存绑定", "#2563EB", "#FFFFFF", "#2563EB");
            var dailyOpen = web ? MakeActionButton("打开原对话", "#FFFFFF", "#1D4ED8", "#BFDBFE") : null;
            if (dailyOpen != null)
            {
                dailyOpen.Margin = new Thickness(0, 0, 7, 4);
                AutomationProperties.SetName(dailyOpen, "在日常 Chrome 打开 " + provider + " 原对话");
                dailyOpen.ToolTip = "打开本工作已保存的原页，不发送消息。";
            }
            foreach (var button in new[] { save, open, dailyOpen }.Where(row => row != null))
            {
                button.Margin = new Thickness(0, 0, 7, 4);
                controls.Children.Add(button);
            }
            var input = new TextBox { Padding = new Thickness(7, 4, 7, 4), MaxLength = 320, VerticalContentAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(input, provider + " 对话链接");
            AutomationProperties.SetName(open, "打开 " + provider + " 对话");
            AutomationProperties.SetName(save, "保存 " + provider + " 绑定");
            body.Children.Add(input);
            body.Children.Add(controls);
            var status = FollowText("", "#475569");
            body.Children.Add(status);
            Action refresh = delegate { };
            Action<WorkContact> updateBrowserControls = delegate { };
            Action<bool> enableBrowserControls = delegate { };
            if (web) refresh = AddBoundWebMonitor(body, workId, provider, () => contact);
            if (provider == "Gemini")
            {
                var advanced = new StackPanel { Margin = new Thickness(9, 5, 0, 0) };
                var browserChoice = new ComboBox { ItemsSource = new[] { "跟随全局默认", "日常 Chrome", "专用 Chrome" },
                    Width = 150, Margin = new Thickness(0, 4, 0, 4) };
                AutomationProperties.SetName(browserChoice, "Gemini 浏览器");
                var applyBrowser = MakeActionButton("应用浏览器", "#EFF6FF", "#1D4ED8", "#BFDBFE");
                applyBrowser.Margin = new Thickness(6, 0, 0, 0);
                var browserRow = new StackPanel { Orientation = Orientation.Horizontal };
                browserRow.Children.Add(browserChoice);
                browserRow.Children.Add(applyBrowser);
                advanced.Children.Add(browserRow);
                var extensionSettings = MakeActionButton("打开 Playwright Extension 全局设置", "#FFFFFF", "#1D4ED8", "#CBD5E1");
                extensionSettings.HorizontalAlignment = HorizontalAlignment.Left;
                extensionSettings.Margin = new Thickness(0, 4, 0, 4);
                extensionSettings.Click += delegate { OpenWorkbenchSettings("Playwright Extension"); };
                advanced.Children.Add(extensionSettings);
                advanced.Children.Add(BuildGeminiWorkflowEditor());
                body.Children.Add(new Expander { Header = "浏览器与全局规程", Content = advanced,
                    Margin = new Thickness(0, 7, 0, 0) });
                enableBrowserControls = enabled => browserRow.IsEnabled = enabled && !_services.UsesDemoData && contact.Dedicated;
                updateBrowserControls = binding => {
                    var route = _services.Conversation.GeminiBrowserRouteOverride(workId, binding.Target);
                    browserChoice.SelectedIndex = route == true ? 1 : route == false ? 2 : 0;

                    enableBrowserControls(true);
                };
                applyBrowser.Click += async delegate {
                    if (browserChoice.SelectedIndex < 0) return;
                    bool? daily = browserChoice.SelectedIndex == 0 ? (bool?)null : browserChoice.SelectedIndex == 1;
                    if (daily == _services.Conversation.GeminiBrowserRouteOverride(workId, contact.Target)) return;
                    enableBrowserControls(false);
                    open.IsEnabled = save.IsEnabled = false;
                    try
                    {
                        if (input.Text.Trim() != contact.Target)
                            throw new InvalidDataException("请先保存链接，再切换浏览器。");
                        await Task.Run(() => _services.Conversation.SetGeminiBrowserRoute(workId, daily));
                        contact.GeminiDaily = _services.Conversation.PrefersDailyGemini(workId, contact.Target);
                        status.Text = "已保存 · " + (contact.GeminiDaily ? "日常 Chrome" : "专用 Chrome") +
                            (daily.HasValue ? "" : "（跟随全局默认）");
                        refresh();
                    }
                    catch (Exception error) { status.Text = error.Message; }
                    finally
                    {
                        updateBrowserControls(contact);
                        open.IsEnabled = save.IsEnabled = true;
                    }
                };
            }
            Func<WorkContact> read = () => _services.Coordination.ReadWorkBindings(workId).Single()
                .Contacts.Single(row => row.Agent == provider);
            Action<WorkContact> render = binding => {
                contact = binding;
                updateState(binding);
                label.Text = "●  " + (binding.Status == "默认联络" ? "未绑定" : binding.Status);
                label.Foreground = CreateBrush(binding.Dedicated ? "#166534" : "#475569");
                chip.Background = CreateBrush(binding.Dedicated ? "#DCFCE7" : "#F1F5F9");
                chip.ToolTip = binding.Title;
                input.Text = binding.Status == "默认联络" ? "" : binding.Target ?? "";
                open.IsEnabled = binding.Dedicated && !_services.UsesDemoData;
                if (dailyOpen != null) dailyOpen.IsEnabled = open.IsEnabled && binding.Target != null;
                status.Text = provider == "WorkBuddy" ? "本机原对话" :
                    web ? "当前通道 · " + (provider == "DeepSeek" || binding.GeminiDaily ? "日常 Chrome" : "专用 Chrome") : "";
                updateBrowserControls(binding);
            };
            render(contact);
            if (provider == "DeepSeek")
            {
                var dailyInfo = FollowText("DeepSeek 与 Gemini 共用日常 Chrome 授权；DeepSeek 固定使用日常 Chrome。");
                body.Children.Add(new Expander { Header = "浏览器与全局规程", Content = dailyInfo,
                    Margin = new Thickness(0, 7, 0, 0) });
            }
            if (provider == WorkBuddyHistory.Provider)
            {
                var designReview = new CheckBox { Content = "主动送交 WorkBuddy 设计复核",
                    ToolTip = "Codex 可将这个工作中的工作台设计短稿发到本页绑定的原对话。", Margin = new Thickness(0, 7, 0, 3) };
                body.Children.Add(designReview);
                updateBrowserControls = binding => {
                    designReview.IsEnabled = binding.Dedicated && !_services.UsesDemoData;
                    designReview.IsChecked = designReview.IsEnabled &&
                        Coordination.WorkBuddyDesignReviewTarget(_services.Coordination.Route(), workId) == binding.Target;
                };
                updateBrowserControls(contact);
                designReview.Click += delegate {
                    bool enabled = designReview.IsChecked == true;
                    try
                    {
                        _services.Coordination.SetWorkBuddyDesignReview(workId, enabled, contact.Target);
                        status.Text = enabled ? "已允许 Codex 送交本工作的设计短稿。" : "已关闭设计复核。";
                    }
                    catch (Exception error)
                    {
                        updateBrowserControls(contact);
                        status.Text = error.Message;
                    }
                };
                var verify = MakeActionButton("核查原对话", "#FFFFFF", "#334155", "#CBD5E1");
                verify.Margin = new Thickness(0, 0, 7, 4);
                controls.Children.Add(verify);
                verify.Click += async delegate {
                    verify.IsEnabled = false;
                    try
                    {
                        var current = read();
                        if (!current.Dedicated) throw new InvalidDataException("请先保存这项工作的独立原对话。");
                        await Task.Run(() => WorkBuddySessions.Probe(current, _services.UsesDemoData));
                        var source = _services.Conversation.Source(workId, WorkBuddyHistory.Provider);
                        status.Text = current.LiveStatus + (source != null && source.Thread == current.Target
                            ? " · " + source.State : "");
                    }
                    catch (Exception error) { status.Text = error.Message; }
                    finally { verify.IsEnabled = true; }
                };
            }
            save.Click += delegate {
                try
                {
                    _services.Coordination.SaveBoundConversation(workId, provider, input.Text);
                    render(read());
                    status.Text = String.IsNullOrEmpty(input.Text) ? "已清空" : "已保存";
                    refresh();
                }
                catch (Exception error) { status.Text = error.Message; }
            };
            if (dailyOpen != null) dailyOpen.Click += async delegate {
                dailyOpen.IsEnabled = open.IsEnabled = save.IsEnabled = false;
                enableBrowserControls(false);
                try
                {
                    var bound = read();
                    if (!bound.Dedicated || bound.Target == null || input.Text.Trim() != bound.Target)
                        throw new InvalidDataException("请先保存本工作的原对话链接。");
                    status.Text = "正在日常 Chrome 打开原对话。";
                    await Task.Run(() => {
                        if (provider == "Gemini") _services.Coordination.OpenDailyBoundGemini(workId, bound.Target);
                        else _services.Coordination.OpenBoundConversation(workId, provider, expectedTarget: bound.Target);
                    });
                    status.Text = "已在日常 Chrome 显示 " + provider + " 原对话。";
                }
                catch (Exception error) { status.Text = error.Message; }
                finally
                {
                    open.IsEnabled = contact.Dedicated && !_services.UsesDemoData;
                    dailyOpen.IsEnabled = open.IsEnabled && contact.Target != null;
                    save.IsEnabled = true;
                    enableBrowserControls(true);
                    refresh();
                }
            };
            open.Click += async delegate {
                open.IsEnabled = false;
                if (dailyOpen != null) dailyOpen.IsEnabled = false;
                save.IsEnabled = false;
                enableBrowserControls(false);
                try
                {
                    var bound = read();
                    if (!bound.Dedicated || bound.Target == null)
                        throw new InvalidDataException("请先保存该工作的独立对话。");
                    if (input.Text.Trim() != bound.Target)
                        throw new InvalidDataException("请先保存链接，再打开对话。");
                    if (provider == "Gemini")
                    {
                        status.Text = "正在核对绑定原页数量，优先后台。";
                        var result = await Task.Run(() => _services.MaintainGeminiSingleton(workId, bound.Target));
                        status.Text = result.VerifiedUnique ? "已核实唯一的 Gemini 原页。工作台控制连接请看下方状态。"
                            : result.Detail ?? "未核实唯一原页，保留待核对状态。";
                    }
                    else if (provider == "DeepSeek")
                    {
                        status.Text = "正在后台核对绑定原页。";
                        var worker = new ConversationWorker(_services.WorkspaceStore);
                        string nonce = await Task.Run(() => worker.RequestDeepSeekTabAttach(workId, bound.Target));
                        string code = "extension-connecting";
                        var until = DateTime.UtcNow.AddSeconds(75);
                        while (code == "extension-connecting" && DateTime.UtcNow < until)
                        {
                            await Task.Delay(1250);
                            code = await Task.Run(() => worker.ReadDeepSeekTabAttachStatus(workId, bound.Target, nonce));
                        }
                        status.Text = code == "scope-connected" ? "已核实唯一绑定原页并建立后台连接。"
                            : ConversationWorker.DeepSeekWaitLabel(code);
                    }
                    else
                    {
                        await Task.Run(() => _services.Coordination.OpenBoundConversation(workId, provider, expectedTarget: bound.Target));
                        status.Text = "已打开对话。";
                    }
                }
                catch (Exception error) { status.Text = error.Message; }
                finally { open.IsEnabled = true; if (dailyOpen != null) dailyOpen.IsEnabled = contact.Dedicated && contact.Target != null && !_services.UsesDemoData; save.IsEnabled = true; enableBrowserControls(true); refresh(); }
            };
            return body;
        }

        private Action AddBoundWebMonitor(StackPanel page, string workId, string provider, Func<WorkContact> contact)
        {
            var body = new StackPanel();
            var title = new DockPanel();
            var refreshButton = MakeActionButton("刷新连接状态", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            DockPanel.SetDock(refreshButton, Dock.Right);
            title.Children.Add(refreshButton);
            var heading = FollowHeading("连接与投递");
            heading.VerticalAlignment = VerticalAlignment.Center;
            title.Children.Add(heading);
            body.Children.Add(title);
            var details = new StackPanel { Margin = new Thickness(0, 6, 0, 2) };
            AutomationProperties.SetName(details, provider + " 连接、归集与投递状态");
            AutomationProperties.SetLiveSetting(details, AutomationLiveSetting.Polite);
            body.Children.Add(details);
            IList<KeyValuePair<string, string>> shown = null;
            Action<IList<KeyValuePair<string, string>>> renderStatus = values => {
                if (shown != null && shown.SequenceEqual(values)) return;
                shown = values;
                details.Children.Clear();
                foreach (var entry in values)
                {
                    var line = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
                    line.ColumnDefinitions.Add(new ColumnDefinition());
                    var label = FollowCompact(entry.Key, 12, "#475569");
                    label.FontWeight = FontWeights.SemiBold;
                    line.Children.Add(label);
                    var value = FollowText(entry.Value, "#334155");
                    Grid.SetColumn(value, 1);
                    line.Children.Add(value);
                    details.Children.Add(line);
                }
            };
            renderStatus(new[] { GeminiStatusEntry("原页连接", "等待读取工作台连接状态") });
            var panel = FollowPanel(body);
            panel.Visibility = Visibility.Collapsed;
            page.Children.Add(panel);

            bool reading = false;
            Action refresh = async delegate {
                if (!page.IsLoaded || !page.IsVisible) return;
                var binding = contact();
                bool available = binding.Dedicated && binding.Target != null;
                panel.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
                if (!available || reading) return;
                if (_services.UsesDemoData)
                {
                    renderStatus(new[] {
                        GeminiStatusEntry("原页连接", "演示模式"),
                        GeminiStatusEntry("归集状态", "暂无演示归集记录"),
                        GeminiStatusEntry("投递", "演示模式不向原对话发送")
                    });
                    refreshButton.IsEnabled = false;
                    return;
                }
                string target = binding.Target;
                bool daily = binding.GeminiDaily;
                reading = true;
                refreshButton.IsEnabled = false;
                string key = target + "|" + daily;
                if (!Equals(details.Tag, key))
                {
                    renderStatus(new[] { GeminiStatusEntry("原页连接", "等待读取工作台连接状态") });
                    details.Tag = key;
                }
                Func<bool> displayCurrent = () => page.IsLoaded && page.IsVisible &&
                    contact().Target == target && contact().GeminiDaily == daily;
                try
                {
                    var status = await Task.Run(() => ReadBoundWebMonitor(workId, provider, target, daily));
                    if (displayCurrent()) renderStatus(status);
                }
                catch (Exception error)
                {
                    if (displayCurrent()) renderStatus(new[] { GeminiStatusEntry("读取失败", error.Message) });
                }
                finally
                {
                    reading = false;
                    refreshButton.IsEnabled = true;
                }
            };
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4) };
            timer.Tick += delegate { refresh(); };
            Action updateVisibility = () => {
                if (page.IsLoaded && page.IsVisible)
                {
                    refresh();
                    timer.Start();
                }
                else timer.Stop();
            };
            refreshButton.Click += delegate { refresh(); };
            page.Loaded += delegate { updateVisibility(); };
            page.IsVisibleChanged += delegate { updateVisibility(); };
            page.Unloaded += delegate { timer.Stop(); };
            return refresh;
        }

        private static KeyValuePair<string, string> GeminiStatusEntry(string label, string value)
        {
            return new KeyValuePair<string, string>(label, value);
        }

        private IList<KeyValuePair<string, string>> ReadBoundWebMonitor(string workId, string provider, string target, bool daily)
        {
            if (provider == "Gemini") return ReadGeminiBindingMonitor(workId, target, daily);
            if (_services.Coordination.WebUrlFor(workId, provider) != target)
                return new[] { GeminiStatusEntry("绑定更新", "重新打开此页查看") };
            var report = ConversationWorker.ReadDeepSeekHistoryStatus(_services.WorkspaceStore, workId, target);
            var recent = _services.Dispatch.Read().Where(row => row.WorkId == workId && row.Target == target &&
                row.Destination == provider).OrderByDescending(row => row.UpdatedAt ?? row.CreatedAt, StringComparer.Ordinal).FirstOrDefault();
            return new[] {
                GeminiStatusEntry("原页连接", report == null ? "等待后台核对原页" : report.Connection),
                GeminiStatusEntry("标签操作权", report == null ? "未核实" : report.Control),
                GeminiStatusEntry("归集状态", report == null ? "等待工作台检查原对话" :
                    report.Collection + " · " + FormatConversationClock(report.CheckedAt, false)),
                GeminiStatusEntry("最近同步", report == null || report.SyncedAt == null ? "暂无本版同步记录" :
                    FormatConversationClock(report.SyncedAt, false)),
                GeminiStatusEntry("投递", recent == null ? "当前无投递记录" : recent.State),
                GeminiStatusEntry("发送步骤", recent == null || String.IsNullOrWhiteSpace(recent.Receipt) ?
                    "暂无投递回执" : ConversationWorker.DeepSeekDeliveryStatus(recent))
            };
        }

        private IList<KeyValuePair<string, string>> ReadGeminiBindingMonitor(string workId, string target, bool daily)
        {
            var conversation = _services.Conversation;
            var queue = _services.Gemini.ReadGeminiQueue(workId);
            if (_services.Coordination.WebUrlFor(workId, "Gemini") != target ||
                conversation.PrefersDailyGemini(workId, target) != daily)
                return new[] { GeminiStatusEntry("绑定更新", "重新打开此页查看") };
            var source = conversation.Source(workId, "Gemini");
            var sidecar = conversation.GeminiFirstState(workId);
            bool sameSidecar = sidecar.Enabled && sidecar.GeminiUrl == target;
            bool currentSource = source != null && source.Thread == target && (!daily || source.DailyBackup);
            string collected = currentSource ? source.State : null;
            var health = daily && currentSource ? source.DailyTabHealth : null;
            string connection = health != null && health.Target == target
                ? (health.State == "ready" ? "已接管独立组内唯一原页" : health.State) +
                    " · " + FormatConversationClock(health.CheckedAt, false)
                : sameSidecar ? sidecar.ReadStatus : null;
            var lines = new List<KeyValuePair<string, string>> {
                GeminiStatusEntry("原页连接", connection ?? collected ?? "等待工作台检查原对话"),
                GeminiStatusEntry("标签操作权", _services.GeminiTabOperation(target, daily)),
                GeminiStatusEntry("归集状态", (collected ?? "当前连接暂无归集记录") +
                    (currentSource && source.ObservedAt != null ? " · " + FormatConversationClock(source.ObservedAt, false) : ""))
            };

            var pending = queue.Messages.Where(row => row.Target == target && row.ReceiptId == null &&
                (row.State == "待投递" || row.State == "正在准备发送" || row.State == "待核对原页" ||
                 row.State == "等待核对补发" || row.State == "受阻" || row.State == "待转交" ||
                 row.State == "处理中" || row.State == "已过期，仅核对" || row.State == "已过期"))
                .OrderByDescending(row => row.State == "正在准备发送")
                .ThenByDescending(row => row.InStack)
                .ThenByDescending(row => row.EnqueuedAt ?? row.ClaimAt, StringComparer.Ordinal).FirstOrDefault();
            if (pending == null)
            {
                lines.Add(GeminiStatusEntry("投递", "当前无待发送或待核对消息"));
                if (sameSidecar && sidecar.CommandRequestId == null && !String.IsNullOrWhiteSpace(sidecar.CommandStatus) &&
                    sidecar.CommandStatus != connection && sidecar.CommandStatus != collected)
                    lines.Add(GeminiStatusEntry("命令状态", sidecar.CommandStatus));
                return lines;
            }
            string delivery = (pending.Origin == "用户" ? "用户消息" : pending.Origin) + " · " + pending.State;
            string check = pending.LatestCheck != null ? pending.LatestCheck.Detail :
                sameSidecar && sidecar.CommandRequestId == pending.Id ? sidecar.CommandStatus : null;
            if (check == connection || check == collected) check = null;
            lines.Add(GeminiStatusEntry(pending.InStack ? "投递" : "最近投递", delivery +
                (pending.Reason == null || pending.Reason == check ? "" : " · " + pending.Reason)));
            if (!String.IsNullOrWhiteSpace(check)) lines.Add(GeminiStatusEntry("命令状态", check));
            if (pending.Progress != null)
            {
                var progress = pending.Progress;
                string step = progress.Attachments <= 0 ? "" :
                    progress.Attachment <= 0 ? progress.Attachments + " 份附件 · " :
                    "附件 " + progress.Attachment + "/" + progress.Attachments + " · ";
                lines.Add(GeminiStatusEntry(progress.Attachments <= 0 ? "发送步骤" : "上传", step + progress.Step +
                    (String.IsNullOrWhiteSpace(progress.Outcome) || progress.Outcome == check ? "" : " · " + progress.Outcome) +
                    (progress.At == null ? "" : " · " + FormatConversationClock(progress.At, false))));
            }
            return lines;
        }

        private void OpenCoordinationDialog(WorkEvent origin, IList<WorkEvent> work)
        {
            CoordinationRoute route;
            try { route = _services.Coordination.Route(); }
            catch (Exception error) { ShowBanner(error.Message, true); return; }
            if (route == null) { ShowBanner("本机尚未绑定目标 Codex 对话。", true); return; }

            var dialog = new Window { Owner = this, Title = "跨任务协作", Width = 680, Height = 590,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = FontFamily, FontSize = 14,
                Background = CreateBrush("#F8FAFC") };
            var form = new StackPanel { Margin = new Thickness(18) };
            var headingText = FollowHeading("本地 Codex · " + route.ThreadTitle);
            headingText.ToolTip = route.ThreadId;
            form.Children.Add(headingText);
            form.Children.Add(FollowText("来源工作  " + origin.Title));
            form.Children.Add(FollowText("执行侧工作"));
            var target = new ComboBox { ItemsSource = work.Where(item => item.WorkId != origin.WorkId).ToList(), DisplayMemberPath = "Title",
                SelectedIndex = work.Count == 2 ? 0 : -1, Padding = new Thickness(5) };
            Action syncTargetThread = () => {
                var selected = target.SelectedItem as WorkEvent;
                try
                {
                    var destination = selected == null ? null : _services.Coordination.CodexRouteFor(selected.WorkId);
                    headingText.Text = destination == null ? "选择执行侧工作" : "本地 Codex · " + destination.ThreadTitle;
                    headingText.ToolTip = destination == null ? null : destination.ThreadId;
                }
                catch (Exception error)
                {
                    headingText.Text = "Codex 绑定暂不可用";
                    headingText.ToolTip = error.Message;
                }
            };
            target.SelectionChanged += delegate { syncTargetThread(); };
            syncTargetThread();
            AutomationProperties.SetName(target, "执行侧工作");
            form.Children.Add(target);
            form.Children.Add(FollowText("关联事项"));
            var title = new TextBox { MaxLength = 160, Padding = new Thickness(5) };
            AutomationProperties.SetName(title, "关联事项");
            form.Children.Add(title);
            form.Children.Add(FollowText("要求与本轮允许转交的范围"));
            var body = new TextBox { Height = 88, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(5), MaxLength = 4000 };
            AutomationProperties.SetName(body, "要求与本轮允许转交的范围");
            form.Children.Add(body);

            var files = new List<RequestFileDraft>();
            var errorText = FollowText("", "#9F1239");
            Action<string> notice = message => errorText.Text = message ?? "";
            var chips = new WrapPanel { Margin = new Thickness(0, 5, 0, 6) };
            var picker = MakeActionButton("＋ 上传文件 / 图片", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            picker.HorizontalAlignment = HorizontalAlignment.Left;
            picker.Margin = new Thickness(0, 7, 0, 0);
            Action showFiles = null;
            showFiles = delegate {
                chips.Children.Clear();
                foreach (var file in files.ToArray())
                {
                    var remove = MakeActionButton(file.Name + "  ×", "#FFFFFF", "#334155", "#CBD5E1");
                    remove.ToolTip = "移除此附件";
                    remove.Margin = new Thickness(0, 0, 5, 4);
                    remove.Click += delegate { files.Remove(file); showFiles(); };
                    chips.Children.Add(remove);
                }
            };
            Func<IDataObject, int> attachDrop = data => {
                int count = AddAttachmentDrop(files, data, notice);
                showFiles();
                return count;
            };
            EnableAttachmentDrop(title, () => title.IsEnabled && !title.IsReadOnly, attachDrop);
            EnableAttachmentDrop(body, () => body.IsEnabled && !body.IsReadOnly, attachDrop);
            picker.Click += delegate {
                var paths = ChooseLocalFiles(dialog);
                if (paths.Length == 0) return;
                AddLocalAttachments(files, paths.Select(path => new RequestFileDraft { SourcePath = path }), notice);
                showFiles();
            };
            form.Children.Add(picker);
            form.Children.Add(chips);
            form.Children.Add(FollowText("附件保存在本机。交接给其他服务时，按本轮授权处理。", "#64748B"));
            form.Children.Add(errorText);
            var submit = MakeActionButton("交给本地 Codex", "#2563EB", "#FFFFFF", "#1D4ED8");
            submit.HorizontalAlignment = HorizontalAlignment.Right;
            form.Children.Add(submit);
            submit.Click += async delegate {
                var owner = target.SelectedItem as WorkEvent;
                if (owner == null || String.IsNullOrWhiteSpace(title.Text) || String.IsNullOrWhiteSpace(body.Text))
                { errorText.Text = "请选择执行侧工作，填写事项与要求。"; return; }
                CoordinationTicket ticket;
                try { ticket = _services.Coordination.Register(origin.WorkId, owner.WorkId, title.Text, body.Text, files); }
                catch (Exception error) { errorText.Text = error.Message; return; }
                dialog.Close();
                RefreshView();
                try
                {
                    var sent = await Task.Run(() => _services.Coordination.Notify(ticket.Id));
                    ShowBanner(sent.Latest.Status + " · " + sent.ThreadTitle, sent.Latest.Status != Coordination.Queued);
                }
                catch (Exception error) { ShowBanner(error.Message, true); }
            };
            dialog.Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            dialog.ShowDialog();
        }

    }
}
