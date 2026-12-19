using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private Window _taskCollaborationWindow;

        internal sealed class CollaborationRow
        {
            internal GroupPost Post;
            internal GroupDelivery Route;
            internal RequestItem Ticket;
            internal ConversationMessage Reply;
            internal GroupPost SourcePost;
            internal ConversationMessage SourceReply;
            internal GroupDelivery SourceRoute;
            internal GroupPost LoopRoot;
            internal string Status;
            internal bool Silent, ReviewVerified;
            internal bool Cancelled { get { return Ticket!=null && Ticket.State=="已取消"; } }
            internal bool ClosedWithoutReply { get { return Cancelled || WorkBuddyQueuePolicy.Failed(Ticket); } }
        }

        internal static List<CollaborationRow> ProjectCollaboration(string work, IEnumerable<GroupPost> posts,
            IEnumerable<RequestItem> tickets, IEnumerable<ConversationMessage> replies)
        {
            var records = tickets.Where(t => t != null && t.WorkId == work).ToLookup(t => t.Id, StringComparer.Ordinal);
            var turns = replies.Where(r => r != null).ToLookup(r => r.QuestionId, StringComparer.Ordinal);
            var result = new List<CollaborationRow>();
            var local = posts.Where(p => p != null && p.WorkId == work && p.Deliveries != null).ToList();
            var sources = local.ToLookup(p=>p.Id, StringComparer.Ordinal);
            foreach (var post in local.AsEnumerable().Reverse())
            {
                bool loopStep = !String.IsNullOrEmpty(post.LoopRootPostId);
                var loopRoot = loopStep ? sources[post.LoopRootPostId].FirstOrDefault(p => String.IsNullOrEmpty(p.LoopRootPostId)) : null;
                if (loopStep && loopRoot == null) continue;
                bool handoff = !String.IsNullOrEmpty(post.SourcePostId) && !String.IsNullOrEmpty(post.SourceReplyId);
                var origin = handoff ? sources[post.SourcePostId].FirstOrDefault() : null;
                if (handoff && (origin == null ||
                    (loopStep && origin.Id != loopRoot.Id && origin.LoopRootPostId != loopRoot.Id))) continue;
                bool parallel = TaskGroupAudience.IsParallel(post);
                GroupDelivery sourceRoute = null;
                ConversationMessage sourceReply = null;
                bool reviewVerified = false;
                if (origin!=null && post.IsReview)
                {
                    var checks=post.ReviewSources;
                    reviewVerified=checks.All(s=>s!=null && !String.IsNullOrEmpty(s.Ticket) && !String.IsNullOrEmpty(s.ReplyId)) &&
                        checks[0].Ticket==post.SourceTicket && checks[0].ReplyId==post.SourceReplyId &&
                        checks.Select(s=>s.Ticket).Distinct().Count()==checks.Length &&
                        checks.Select(s=>s.ReplyId).Distinct().Count()==checks.Length &&
                        checks.All(s=>{
                            var routes=origin.Deliveries.Where(d=>d!=null && d.Ticket==s.Ticket && d.Member!=TaskGroupAudience.Admin).Take(2).ToArray();
                            var ticketsForSource=records[s.Ticket].Take(2).ToArray();
                            return routes.Length==1 && ticketsForSource.Length==1 &&
                                turns[s.Ticket+":request"].Count(r=>r.Id==s.ReplyId &&
                                    GroupReplyExchange.CanQuote(origin,routes[0],ticketsForSource[0],r))==1;
                        });
                }
                if (origin != null && !post.IsReview)
                {
                    var pairs = (from d in origin.Deliveries
                                 where d != null && !String.IsNullOrEmpty(d.Ticket) &&
                                    (post.SourceTicket == null || post.SourceTicket == d.Ticket) &&
                                    (!loopStep || GroupFlowParticipants.ValidKey(d.Key))
                                 let receipts = records[d.Ticket].Take(2).ToArray()
                                 where receipts.Length == 1
                                 from r in turns[d.Ticket + ":request"]
                                 where r.Id == post.SourceReplyId && (loopStep
                                    ? WorkGroupLedger.MayDisplayReply(origin,d,receipts[0],r)
                                    : GroupReplyExchange.CanQuote(origin,d,receipts[0],r))
                                 select new { Route=d, Reply=r }).Take(2).ToArray();
                    if (pairs.Length == 1) { sourceRoute = pairs[0].Route; sourceReply = pairs[0].Reply; }
                }
                foreach (var route in post.Deliveries.Where(r => r != null &&
                    (loopStep ? GroupFlowParticipants.ValidKey(r.Key) : handoff || r.Member == "WorkBuddy" || (parallel && r.Member != TaskGroupAudience.Admin))))
                {
                    if (String.IsNullOrEmpty(route.Ticket)) continue;
                    var matches = records[route.Ticket].Take(2).ToArray();
                    if (matches.Length != 1 || !WorkGroupLedger.MatchesTicket(post, route, matches[0])) continue;
                    if (route.Member == "Dot" && !String.Equals(route.Target, "task-dot:" + work, StringComparison.Ordinal)) continue;
                    var ticket = matches[0];
                    var reply = turns[route.Ticket + ":request"].LastOrDefault(r => WorkGroupLedger.MayDisplayReply(post, route, ticket, r));
                    result.Add(new CollaborationRow { Post = post, Route = route, Ticket = ticket,
                        Reply = reply, SourcePost=origin, SourceReply=sourceReply, SourceRoute=sourceRoute, LoopRoot = loopRoot,
                        ReviewVerified=reviewVerified, Silent = reply == null && DispatchQueue.IsSilentGroupReceipt(ticket),
                        Status = WorkGroupLedger.DeliveryState(post, route, ticket) });
                }
            }
            return result;
        }

        private static string CollaborationTitle(string value)
        {
            var line = (value ?? "").Split(new[] {'\r','\n'}).FirstOrDefault(s => !String.IsNullOrWhiteSpace(s)) ?? "无标题交办";
            return line.Length > 38 ? line.Substring(0, 38) + "…" : line;
        }

        private UIElement BuildCollaborationCanvas(CollaborationRow entry, IEnumerable<CollaborationRow> records = null)
        {
            // Only depict transitions supported by this verified handoff.
            var dots = new DrawingBrush { TileMode=TileMode.Tile, ViewportUnits=BrushMappingMode.Absolute,
                Viewport=new Rect(0,0,17,17), ViewboxUnits=BrushMappingMode.Absolute, Viewbox=new Rect(0,0,17,17) };
            var pattern = new DrawingGroup();
            pattern.Children.Add(new GeometryDrawing(CreateBrush("#121B2B"), null, new RectangleGeometry(new Rect(0,0,17,17))));
            pattern.Children.Add(new GeometryDrawing(CreateBrush("#34425A"), null, new EllipseGeometry(new Point(8,8), .85,.85)));
            dots.Drawing=pattern; dots.Freeze();
            var canvas = new StackPanel { Margin = new Thickness(13) };
            var caption = FollowCompact("本次交办的可视化流程", 15, "#E0EAFB");
            caption.FontWeight = FontWeights.Bold;
            canvas.Children.Add(caption);
            if (entry != null)
            {
                var peers = records.Where(r => r.Post.Id==entry.Post.Id && r.Post.WorkId==entry.Post.WorkId).ToArray();
                if (peers.Length>1) {
                    var lanes = new WrapPanel { Margin=new Thickness(0,7,0,10) };
                    foreach (var peer in peers) {
                        var status = peer.Silent ? "管理员已阅" : peer.Status;
                        lanes.Children.Add(CollaborationNode(peer.Route.DisplayName,status,
                            peer == entry ? "#78D9FF" : "#BCC6E3"));
                    }
                    canvas.Children.Add(FollowCompact("同帖成员进度",12,"#AAB6C8"));
                    canvas.Children.Add(lanes);
                }
                var chain=new WrapPanel();
                var steps = entry.LoopRoot != null ? new[] {
                    CollaborationNode("循环原帖", "已关联原帖", "#73AAFA"),
                    CollaborationNode(entry.Route.Member, entry.Status, "#F4A467"),
                    CollaborationNode("回执", entry.Reply == null ? "等待回执" : "已关联循环", entry.Reply == null ? "#FEC778" : "#77D7A5")
                } : new[] {
                    CollaborationNode("群聊发起", "已登记交办", "#73AAFA"),
                    CollaborationNode(entry.Post.IsReview ? "互评 · "+entry.Post.ReviewSources.Length+" 份" :
                        entry.SourceRoute == null ? "来源" : entry.SourceRoute.DisplayName,
                        entry.SourcePost == null ? "用户原帖" : entry.SourceReply == null && !entry.ReviewVerified ? "来源待核对" : "已关联引用", "#F4A467"),
                    CollaborationNode(entry.Route.DisplayName, entry.Status, entry.Ticket.Delivered ? "#77D7A5" : "#FEC778"),
                    CollaborationNode("回执确认", entry.ClosedWithoutReply ? entry.Status : entry.Silent ? "管理员已阅" : entry.Reply == null ? "等待回执" : "已关联原帖", entry.Reply==null && !entry.Silent?"#FEC778":"#77D7A5"),
                    CollaborationNode("下一步", "仅按明确选择发送", "#9DAABD")
                };
                for (int i=0;i<steps.Length;i++)
                {
                    if (i>0) {
                        var arrow=FollowCompact("→",17,"#64748B");
                        arrow.VerticalAlignment=VerticalAlignment.Center;
                        arrow.Margin=new Thickness(1,0,5,7);
                        chain.Children.Add(arrow);
                    }
                    chain.Children.Add(steps[i]);
                }
                canvas.Children.Add(chain);
            }
            else canvas.Children.Add(FollowText("目前没有经核对的交办；不生成演示记录。", "#AAB6C8"));
            return new Border { Child=canvas, Background=dots, BorderBrush=CreateBrush("#35455E"),
                BorderThickness=new Thickness(1), CornerRadius=new CornerRadius(9), Margin=new Thickness(0,7,0,12) };
        }

        private UIElement CollaborationNode(string label, string state, string accent)
        {
            var node = new StackPanel();
            node.Children.Add(FollowCompact(label, 13, accent));
            var text=FollowText(state, "#D6E3F6"); text.Margin=new Thickness(0,5,0,0);
            node.Children.Add(text);
            return new Border { Child=node, Background=CreateBrush("#182235"), BorderBrush=CreateBrush(accent),
                BorderThickness=new Thickness(1), CornerRadius=new CornerRadius(6), MinWidth=97,
                Padding=new Thickness(9,7,9,7), Margin=new Thickness(0,0,5,7) };
        }

        private void OpenTaskCollaboration(string work, string taskName, WorkGroupLedger ledger, Func<string, bool> locate,
            Func<string, string, bool, bool> stage = null, bool maximize = false, AgentWorkflowTemplate preset = null, bool generalWorkflow = false)
        {
            OpenUiReviewLoop(this, work, taskName, ledger, null, locate,
                () => OpenTaskCollaborationHistory(work, taskName, ledger, locate, stage, maximize), maximize, preset, generalWorkflow);
        }

        private void OpenTaskCollaborationHistory(string work, string taskName, WorkGroupLedger ledger, Func<string, bool> locate, Func<string,string,bool,bool> stage = null, bool maximize = false)
        {
            if (_taskCollaborationWindow != null) _taskCollaborationWindow.Close();
            var view = new Window { Owner = this, Title = "T3code · 协作工作流", Width = Math.Min(1050, Math.Max(580, ActualWidth - 35)),
                Height = Math.Min(705, Math.Max(460, ActualHeight - 35)), MinWidth = 500, MinHeight = 410,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = CreateBrush("#10141D") };
            if (maximize) view.WindowState = WindowState.Maximized;
            _taskCollaborationWindow = view;
            view.Closed += delegate { if (_taskCollaborationWindow == view) _taskCollaborationWindow = null; };
            var shell = new DockPanel { Margin = new Thickness(22, 18, 22, 18), LastChildFill = true };
            var top = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            var toolbar = new DockPanel();
            var back = TaskGroupButton("返回任务群聊", "#222E45", "#415975", "#DBE8F8");
            back.Click += delegate { view.Close(); };
            DockPanel.SetDock(back, Dock.Right);
            toolbar.Children.Add(back);
            var fullscreen=TaskGroupButton("全屏展开", "#222E45", "#415975", "#DBE8F8");
            fullscreen.Click += delegate {
                view.WindowState = view.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                fullscreen.Content = view.WindowState == WindowState.Maximized ? "还原窗口" : "全屏展开";
            };
            DockPanel.SetDock(fullscreen, Dock.Right); toolbar.Children.Add(fullscreen);
            var editLoop = TaskGroupButton("编辑循环", "#264681", "#5C86C2", "#EDF4FF");
            editLoop.Margin = new Thickness(0, 0, 6, 0);
            DockPanel.SetDock(editLoop, Dock.Right);
            toolbar.Children.Add(editLoop);
            var breadcrumb = FollowCompact("T3code  /  " + taskName, 14, "#C5D2EB");
            breadcrumb.TextTrimming = TextTrimming.CharacterEllipsis;
            toolbar.Children.Add(breadcrumb);
            top.Children.Add(toolbar);
            var title = FollowCompact("智能体协作", 24, "#ECF2FC"); title.FontWeight = FontWeights.Bold;
            title.Margin = new Thickness(0, 8, 0, 4); top.Children.Add(title);
            top.Children.Add(FollowText(stage==null ? "当前任务的交办与回执" :
                "当前任务的交办与回执 · 手动交办需明确确认", "#A9B7CE"));
            DockPanel.SetDock(top, Dock.Top); shell.Children.Add(top);
            var columns = new Grid();
            var left = new ColumnDefinition { Width = new GridLength(235) };
            columns.ColumnDefinitions.Add(left);
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var nav = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(280) });
            var flow = new StackPanel();
            var detail = new StackPanel { Margin = new Thickness(12,0,0,0) };
            var navScroll = new ScrollViewer { Content = nav, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var detailScroll = new ScrollViewer { Content = detail, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var flowScroll=new ScrollViewer { Content=flow, VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility=ScrollBarVisibility.Auto };
            Grid.SetColumn(flowScroll,1); Grid.SetColumn(detailScroll, 2);
            columns.Children.Add(navScroll); columns.Children.Add(flowScroll); columns.Children.Add(detailScroll);
            shell.Children.Add(columns); view.Content = shell;
            view.SizeChanged += delegate {
                bool compact = view.ActualWidth < 760;
                left.Width = new GridLength(compact ? 156 : 235);
                nav.Margin = new Thickness(0, 0, compact ? 8 : 14, 0);
                columns.ColumnDefinitions[2].Width = new GridLength(compact?195:300);
            };
            Action<StackPanel, string, string, string, string> addCard = (panel, label, body, bg, fg) => {
                var content = new StackPanel();
                var cap = FollowCompact(label, 13, fg); cap.FontWeight = FontWeights.SemiBold;
                content.Children.Add(cap);
                var copy = FollowText(body, fg); copy.Margin = new Thickness(0, 6, 0, 0); content.Children.Add(copy);
                panel.Children.Add(new Border { Child = content, Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 10),
                    Background = CreateBrush(bg), BorderBrush = CreateBrush("#334156"), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8) });
            };
            List<CollaborationRow> entries;
            try {
                var posts = ledger.Read(work, null);
                var ids = posts.SelectMany(p => p.Deliveries).Select(d => d.Ticket);
                entries = ProjectCollaboration(work, posts, WorkGroupLedger.ReadScopedTickets(work,ids,_dispatch,_services.Coordination),
                    _services.Conversation.Timeline(work, saveReplyFiles: false));
            } catch (IOException) {
                entries = null;
            } catch (UnauthorizedAccessException) {
                entries = null;
            } catch (InvalidOperationException) {
                entries = null;
            }
            nav.Children.Add(FollowCompact("交办与协作", 16, "#ECF2FC"));
            var list = new ListBox { Background = CreateBrush("#151D2A"), BorderBrush = CreateBrush("#27354A"),
                Foreground = CreateBrush("#ECF2FC"), MaxHeight = 310, Margin = new Thickness(0, 9, 0, 14) };
            AutomationProperties.SetName(list, "本任务协作记录");
            editLoop.Click += delegate {
                var item = list.SelectedItem as ListBoxItem;
                var row = item == null ? null : item.Tag as CollaborationRow;
                var root = row == null ? null : (row.LoopRoot ?? row.SourcePost ?? row.Post).Id;
                OpenUiReviewLoop(view, work, taskName, ledger, root, locate);
            };
            nav.Children.Add(list);
            addCard(nav, "成员协作", "在群聊选择多位成员分别处理。要接续分析，请在回复下点击「请成员分析」，确认收件人后发送。", "#192338", "#B6C8E8");
            if (entries == null || entries.Count == 0) {
                flow.Children.Add(BuildCollaborationCanvas(null));
                addCard(detail, entries == null ? "暂时无法读取" : "暂无经核对的协作记录",
                    entries == null ? "本次读取失败，请返回群聊后重开。" : "同一原帖交给多位成员或引用回复发起的交办会在这里显示。",
                    "#202A3D", "#C8D7ED");
            } else {
                foreach (var row in entries) {
                    var label = FollowText(CollaborationTitle(row.Post.Body) + "\n接手方  " + row.Route.DisplayName + "\n" + row.Status, "#E4EBF9");
                    label.Margin = new Thickness(4);
                    list.Items.Add(new ListBoxItem { Content = label, Tag = row });
                }
                list.SelectionChanged += delegate {
                    detail.Children.Clear();
                    flow.Children.Clear();
                    var item = list.SelectedItem as ListBoxItem;
                    if (item == null) return;
                    var row = (CollaborationRow)item.Tag;
                    flow.Children.Add(BuildCollaborationCanvas(row,entries));
                    flow.Children.Add(FollowCompact("按各自回执显示进度，点左侧记录查看详情",12,"#A9B7CE"));
                    detail.Children.Add(FollowCompact("节点详情 · 回执确认", 17, "#E8EDF8"));
                    var headline = FollowCompact(CollaborationTitle(row.Post.Body), 20, "#F1F4FC");
                    headline.FontWeight = FontWeights.SemiBold; detail.Children.Add(headline);
                    var roles = FollowText("发起方式 · " + (row.LoopRoot != null ? "验收循环" : row.Post.IsReview ? "成员互评" : row.SourcePost != null ? "引用分析" : TaskGroupAudience.IsParallel(row.Post) ? "多人交办" : "单独交办") + "   ·   接手 " + row.Route.DisplayName, "#AFC0D9");
                    roles.Margin = new Thickness(0, 6, 0, 12); detail.Children.Add(roles);
                    var steps = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
                    var stepTexts = new[] { "① 已登记", "② " + (row.Ticket.Delivered ? "已送达" : row.Status),
                        "③ " + (row.ClosedWithoutReply ? row.Status : row.Silent ? "管理员已阅" : row.Reply == null ? "待回执" : "已关联回执"),
                        row.LoopRoot == null ? "④ 未启用自动推进" : "④ 按循环验收结果处理" };
                    foreach (var step in stepTexts) {
                        var chip = FollowCompact(step, 12, step.StartsWith("③ 已") ? "#77D7A5" : "#D3DEEF");
                        steps.Children.Add(new Border { Child = chip, Padding = new Thickness(8, 5, 8, 5),
                            Background = CreateBrush("#222D42"), CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 0, 5, 5) });
                    }
                    detail.Children.Add(steps);
                    addCard(detail, "交办要求", row.Post.Body, "#161F2E", "#E5EDF9");
                    if (row.Post.IsReview)
                        addCard(detail,"互评来源 · "+row.Post.ReviewSources.Length+" 份",
                            row.ReviewVerified ? "已关联同一原帖。实际共享的内容见上方交办要求。" : "部分来源尚未核实，请回到原帖核对。",
                            "#31241D","#F3C093");
                    if (row.SourceReply!=null)
                        addCard(detail, row.SourceRoute.DisplayName + " · 上游回复", ConversationDisplay.ReplyBodyForDisplay(row.SourceReply), "#31241D", "#F3C093");
                    var reply = row.Reply;
                    addCard(detail, row.ClosedWithoutReply ? row.Status : row.Silent ? "Dot 已阅" : reply == null ? "尚无对应回执" : row.Route.DisplayName + " 回执 · 已关联原帖",
                        row.ClosedWithoutReply ? "已经结束，不等待该成员回复。" : row.Silent ? "已静默完成，无需回复。" : reply == null ? "仅显示与本条投递明确对应的回复。" : ConversationDisplay.ReplyBodyForDisplay(reply),
                        reply == null ? "#172131" : "#152823", reply == null ? "#A9B7CE" : "#9EDDBB");
                    if (!row.Silent && !row.ClosedWithoutReply && row.LoopRoot == null)
                        addCard(detail, "下一步未自动派发", reply==null ? "当前投递没有已核实的回复。" :
                            "只会在群聊中明确选择接手成员并发送后继续。", "#35291B", "#FFC980");
                    else if (row.LoopRoot != null)
                        addCard(detail, "循环原帖", CollaborationTitle(row.LoopRoot.Body), "#192338", "#B6C8E8");
                    var source = GroupReplyExchange.CanQuote(row.Post,row.Route,row.Ticket,row.Reply) ? row.Post : row.SourcePost;
                    var sourceResult = source==row.Post ? row.Reply : row.SourceReply;
                    if (row.LoopRoot == null && stage!=null && source!=null && sourceResult!=null) {
                        foreach(bool revise in sourceResult.Author == TaskGroupAudience.Admin ? new[] {false} : new[] {false,true}) {
                            var action=TaskGroupButton(revise ? "打回给 Dot（草稿）" : "确认并准备下一步", revise?"#222E45":"#245BA0", "#5276A3", "#EFF6FF");
                            action.Margin = new Thickness(0,0,0,7);
                            action.Click += delegate {
                                if (stage(source.Id,sourceResult.Id,revise)) view.Close();
                                else action.Content="引用验证失败，请回原帖核对";
                            };
                            detail.Children.Add(action);
                        }
                    }
                    var jump = TaskGroupButton("查看原帖", "#262E57", "#4C5A84", "#DBE8F8");
                    jump.HorizontalAlignment = HorizontalAlignment.Left;
                    jump.Click += delegate {
                        if (locate(row.Post.Id)) view.Close();
                        else jump.ToolTip = "该原帖不在当前群聊已载入范围";
                    };
                    detail.Children.Add(jump);
                    if (row.LoopRoot != null)
                    {
                        var jumpRoot = TaskGroupButton("查看循环原帖", "#262E57", "#4C5A84", "#DBE8F8");
                        jumpRoot.Margin = new Thickness(0, 7, 0, 0);
                        jumpRoot.HorizontalAlignment = HorizontalAlignment.Left;
                        jumpRoot.Click += delegate {
                            if (locate(row.LoopRoot.Id)) view.Close();
                            else jumpRoot.ToolTip = "循环原帖不在当前群聊已载入范围";
                        };
                        detail.Children.Add(jumpRoot);
                    }
                };
                list.SelectedIndex = 0;
            }
            view.Show();
        }
    }
}
