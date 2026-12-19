using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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
        private void OpenUiReviewLoop(Window owner, string work, string taskName, WorkGroupLedger ledger,
            string selectedPostId, Func<string, bool> locate, Action openManual = null, bool maximize = false,
            AgentWorkflowTemplate preset = null, bool generalWorkflow = false)
        {
            var loop = new UiReviewLoop(_services.WorkspaceStore);
            bool applyingTemplate = preset != null;
            UiReviewLoopPlan plan;
            List<GroupPost> posts;
            Dictionary<string,string> agents;
            try
            {
                plan = applyingTemplate ? preset.DraftFor(work) : loop.ReadPlan(work);
                posts = ledger.Read(work, null).Where(post => String.IsNullOrEmpty(post.LoopRootPostId)).Reverse().ToList();
                agents = new GroupFlowParticipants(_services.WorkspaceStore, _services.Coordination,
                    _services.Conversation, _dispatch).Choices(work);
            }
            catch (Exception error)
            {
                if (!IsUiReviewLoopError(error)) throw;
                MessageBox.Show(owner, UiReviewLoopErrorMessage(error), "无法打开循环编辑", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var editor = new Window {
                Owner = owner, Title = "T3code · 协作工作流", Width = Math.Min(1380, SystemParameters.WorkArea.Width - 26),
                Height = Math.Min(780, SystemParameters.WorkArea.Height - 22), MinWidth = 870, MinHeight = 565,
                ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = CreateBrush("#10161F")
            };
            if (maximize) editor.WindowState = WindowState.Maximized;
            var shell = new DockPanel { Margin = new Thickness(12, 9, 12, 9), LastChildFill = true };
            editor.Content = shell;

            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            DockPanel.SetDock(header, Dock.Top);
            shell.Children.Add(header);
            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(actions, Dock.Right);
            header.Children.Add(actions);
            var save = FlowButton("保存流程", true);
            var mode = FlowButton("定时");
            AutomationProperties.SetAutomationId(mode, "UiReviewLoopScheduleMode");
            var enable = FlowButton("授权并启用循环");
            AutomationProperties.SetAutomationId(enable, "UiReviewLoopEnable");
            var pause = FlowButton("暂停循环");
            AutomationProperties.SetAutomationId(pause, "UiReviewLoopPause");
            var check = FlowButton("单步试跑");
            check.ToolTip = "按已保存且启用的流程检查。每次只推进一个状态，不重发在途工单。";
            var close = FlowButton("返回群聊");
            var schedule = FollowCompact("", 12, "#A0DBC2");
            schedule.VerticalAlignment = VerticalAlignment.Center;
            schedule.Margin = new Thickness(0, 0, 9, 3);
            actions.Children.Add(schedule);
            foreach (var button in new[] { mode, enable, pause, check, save, close }) actions.Children.Add(button);
            var navigation = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            DockPanel.SetDock(navigation, Dock.Right);
            var editTab = FlowButton("流程编排", true);
            var recordTab = FlowButton("运行记录");
            var libraryTab = FlowButton("组件库");
            navigation.Children.Add(editTab);
            navigation.Children.Add(recordTab);
            navigation.Children.Add(libraryTab);
            header.Children.Add(navigation);
            var heading = FollowCompact("T3code / " + taskName, 15, "#D5E3F3");
            heading.VerticalAlignment = VerticalAlignment.Center;
            heading.TextTrimming = TextTrimming.CharacterEllipsis;
            header.Children.Add(heading);

            var footer = new DockPanel { Margin = new Thickness(1, 7, 1, 0) };
            var state = FollowText("", "#9BDCB9");
            state.FontWeight = FontWeights.SemiBold;
            state.Margin = new Thickness(0, 0, 16, 0);
            AutomationProperties.SetName(state, "运行状态");
            DockPanel.SetDock(state, Dock.Left);
            footer.Children.Add(state);
            var detail = FollowText("", "#A2B6CE");
            DockPanel.SetDock(detail, Dock.Right);
            footer.Children.Add(detail);
            var authorization = FollowCompact("", 11, "#9BB2CE");
            AutomationProperties.SetAutomationId(authorization, "UiReviewLoopAuthorization");
            DockPanel.SetDock(footer, Dock.Bottom);
            shell.Children.Add(footer);
            var notice = FollowText("", "#F7C672");
            DockPanel.SetDock(notice, Dock.Bottom);
            shell.Children.Add(notice);

            var retry = FlowButton("重办当前步骤");
            retry.ToolTip = "保留原回执，重新办理这个已结束的步骤。";
            var open = FlowButton("查看原帖");
            var root = UiReviewLoopChoice("群聊原帖");
            foreach (var post in posts)
            {
                DateTimeOffset posted;
                var date = DateTimeOffset.TryParse(post.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out posted)
                    ? posted.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) + "  " : "";
                root.Items.Add(new ComboBoxItem { Content = date + CollaborationTitle(post.Body), Tag = post.Id });
            }
            var rootId = applyingTemplate ? null : String.IsNullOrWhiteSpace(plan.RootPostId) ? selectedPostId : plan.RootPostId;
            root.SelectedItem = root.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == rootId);
            string itemLabel = generalWorkflow ? "任务" : "页面";
            var pages = UiReviewLoopText(itemLabel + "顺序", String.Join(Environment.NewLine, plan.Pages ?? new string[0]));
            var interval = UiReviewLoopText("检查间隔（分钟）", plan.IntervalMinutes.ToString(CultureInfo.InvariantCulture));
            var revisions = UiReviewLoopText("每项最多返工次数", plan.MaxRevisions.ToString(CultureInfo.InvariantCulture));
            var reviewer = UiReviewLoopChoice("验收智能体");
            var implementer = UiReviewLoopChoice(generalWorkflow ? "执行智能体" : "修复智能体");
            foreach (var selector in new[]{reviewer,implementer})
            {
                selector.DisplayMemberPath = "Value";
                selector.SelectedValuePath = "Key";
                selector.ItemsSource = agents.ToArray();
            }
            Func<ComboBox,string> displayAgent = selector => selector.SelectedValue == null
                ? "选择智能体" : agents[(string)selector.SelectedValue];
            reviewer.SelectedValue = plan.Reviewer;
            implementer.SelectedValue = plan.Implementer;
            var review = UiReviewLoopText("验收任务模板", plan.ReviewInstructions, 103);
            var implementation = UiReviewLoopText(generalWorkflow ? "执行任务模板" : "修复任务模板", plan.ImplementationInstructions, 103);
            string[] nodeTitles = { "定时触发", generalWorkflow ? "独立验收" : "UI 验收巡检",
                generalWorkflow ? "执行任务" : "执行 UI 修复", "条件分支", "合并／中继" };
            var reviewTitle = UiReviewLoopText("验收任务标题", nodeTitles[1]);
            var executeTitle = UiReviewLoopText("执行任务标题", nodeTitles[2]);
            var reviewDescription = UiReviewLoopText("验收任务描述", "", 58);
            var executeDescription = UiReviewLoopText("执行任务描述", "", 58);
            reviewTitle.MaxLength = executeTitle.MaxLength = 80;
            reviewDescription.MaxLength = executeDescription.MaxLength = 500;
            ReadFlowTaskContent(plan.ReviewInstructions, nodeTitles[1], reviewTitle, reviewDescription, review);
            ReadFlowTaskContent(plan.ImplementationInstructions, nodeTitles[2], executeTitle, executeDescription, implementation);

            var board = new Grid();
            shell.Children.Add(board);
            var layout = new Grid();
            var columns = new[] { new ColumnDefinition { Width = new GridLength(178) }, new ColumnDefinition(),
                new ColumnDefinition { Width = new GridLength(172) }, new ColumnDefinition { Width = new GridLength(272) } };
            foreach (var column in columns) layout.ColumnDefinitions.Add(column);
            board.Children.Add(layout);
            var pageTitle = FollowCompact("", 14, "#F0F6FF");
            var queue = new ListBox { Background = Brushes.Transparent, Foreground = CreateBrush("#D5E4F7"),
                BorderThickness = new Thickness(0), MinHeight = 100, MaxHeight = 310 };
            AutomationProperties.SetName(queue, generalWorkflow ? "任务队列" : "待修页面队列");
            var queueBar = new StackPanel();
            queueBar.Children.Add(pageTitle);
            queueBar.Children.Add(queue);
            var pageName = UiReviewLoopText("新" + itemLabel + "名称", "");
            pageName.ToolTip = "输入" + itemLabel + "名称后按回车添加。";
            queueBar.Children.Add(pageName);
            var addPage = FlowButton("＋ 添加" + itemLabel);
            var up = FlowButton("上移");
            var down = FlowButton("下移");
            var remove = FlowButton("移除");
            var pageActions = new WrapPanel { Margin = new Thickness(0, 4, 0, 12) };
            foreach (var button in new[] { addPage, up, down, remove }) pageActions.Children.Add(button);
            queueBar.Children.Add(pageActions);
            var discussion = new StackPanel();
            discussion.Children.Add(FollowCompact("方案讨论 · 不派工", 13, "#D9E5F6"));
            discussion.Children.Add(FollowText("Gemini、DeepSeek", "#A8B6CA"));
            queueBar.Children.Add(FlowPanel(discussion));
            var left = FlowPanel(new ScrollViewer { Content = queueBar, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            layout.Children.Add(left);

            var inspector = new StackPanel();
            var configHeader = FollowCompact("", 15, "#EEF4FD");
            configHeader.FontWeight = FontWeights.SemiBold;
            configHeader.Margin = new Thickness(0, 0, 0, 11);
            inspector.Children.Add(configHeader);
            var panels = Enumerable.Range(0, nodeTitles.Length).Select(index => new StackPanel()).ToArray();
            foreach (var panel in panels) inspector.Children.Add(panel);
            AddUiReviewLoopField(panels[0], "群聊原帖", root);
            AddUiReviewLoopField(panels[0], "检查间隔（分钟）", interval);
            panels[0].Children.Add(FollowText("第一轮先由执行节点提交本页交付。到检查时间后，交付已回填才进入验收；在途工单沿用原编号。", "#A8B6CA"));
            AddUiReviewLoopField(panels[1], "验收智能体（可替换）", reviewer);
            AddUiReviewLoopField(panels[1], "任务标题", reviewTitle);
            AddUiReviewLoopField(panels[1], "任务描述", reviewDescription);
            AddUiReviewLoopField(panels[1], "任务内容模板", review);
            AddFlowVariables(panels[1], review);
            AddUiReviewLoopField(panels[2], "执行智能体（可替换）", implementer);
            AddUiReviewLoopField(panels[2], "任务标题", executeTitle);
            AddUiReviewLoopField(panels[2], "任务描述", executeDescription);
            AddUiReviewLoopField(panels[2], "每页最多返工次数", revisions);
            AddUiReviewLoopField(panels[2], "任务内容模板", implementation);
            AddFlowVariables(panels[2], implementation);
            panels[3].Children.Add(FollowText("PASS · 验收通过，进入下一页。\nREWORK · 返工当前页，沿用同一页面和上轮回执。\nWAIT · 缺证时暂停，补齐后重办验收。", "#CAD9EC"));
            panels[4].Children.Add(FollowText("同一原帖串联交付、验收与返工。下一步使用已核验的上轮回执。每个流程同时只保留一张在途工单。", "#CAD9EC"));
            inspector.Children.Add(authorization);
            var apply = FlowButton("应用修改", true);
            var reset = FlowButton("重置");
            var inspectorActions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            foreach (var button in new[] { apply, reset, open, retry }) inspectorActions.Children.Add(button);
            inspector.Children.Add(inspectorActions);
            var right = FlowPanel(new ScrollViewer { Content = inspector, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Grid.SetColumn(right, 3);
            layout.Children.Add(right);

            var nodeLabels = new TextBlock[3];
            var nodeHeadings = new TextBlock[3];
            var nodes = new Button[3];
            Action<int> selectNode = null;
            var canvas = BuildReviewFlowCanvas(nodes, nodeLabels, nodeHeadings, nodeTitles, index => selectNode(index));
            var middle = FlowPanel(canvas);
            middle.Margin = new Thickness(7, 0, 7, 0);
            middle.Padding = new Thickness(0);
            Grid.SetColumn(middle, 1);
            layout.Children.Add(middle);
            var libraryContents = new StackPanel();
            var libraryTitle = FollowCompact("组件库", 15, "#EEF4FD");
            libraryTitle.FontWeight = FontWeights.SemiBold;
            libraryContents.Children.Add(libraryTitle);
            var library = FlowPanel(new ScrollViewer { Content = libraryContents, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            library.Margin = new Thickness(0, 0, 7, 0);
            layout.Children.Add(library);
            bool showLibrary = false;
            Action fitLibrary = () => {
                bool wide = editor.ActualWidth >= 1150;
                columns[2].Width = new GridLength(wide ? 172 : 0);
                Grid.SetColumn(library, wide ? 2 : 3);
                library.Visibility = wide || showLibrary ? Visibility.Visible : Visibility.Collapsed;
                right.Visibility = wide || !showLibrary ? Visibility.Visible : Visibility.Collapsed;
                libraryTab.Visibility = wide || layout.Visibility != Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                libraryTab.Content = showLibrary ? "节点配置" : "组件库";
            };
            libraryTab.Click += delegate { showLibrary = !showLibrary; fitLibrary(); };
            editor.SizeChanged += delegate { fitLibrary(); };
            int selectedNode = 1;
            Func<int, string> titleForNode = index => index == 1 ? reviewTitle.Text :
                index == 2 ? executeTitle.Text : nodeTitles[index];
            selectNode = index => {
                selectedNode = index;
                showLibrary = false;
                fitLibrary();
                configHeader.Text = "节点配置 · " + titleForNode(index);
                for (int i = 0; i < panels.Length; i++)
                    panels[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
                for (int i = 0; i < nodes.Length; i++)
                {
                    nodes[i].BorderBrush = CreateBrush(i == index ? "#609AF3" : "#324B6B");
                    nodes[i].BorderThickness = new Thickness(i == index ? 2 : 1);
                }
            };
            for (int i = 0; i < nodes.Length; i++)
            {
                int next = i;
                nodes[i].Click += delegate { selectNode(next); };
            }
            var dragFormat = "DailyWorkDesk.UiReviewComponent." + Guid.NewGuid().ToString("N");
            Func<string, bool> canAssign = member => member != null && agents.ContainsKey(member);
            Action<int, string> assign = (index, member) => {
                if (!canAssign(member)) return;
                var target = index == 1 ? reviewer : implementer;
                var other = index == 1 ? implementer : reviewer;
                if (String.Equals(other.SelectedValue as string, member, StringComparison.Ordinal))
                {
                    var previous = target.SelectedValue as string;
                    other.SelectedValue = String.Equals(previous, member, StringComparison.Ordinal) ? null : previous;
                }
                target.SelectedValue = member;
                selectNode(index);
            };
            BindFlowPaletteDrop(nodes[1], dragFormat, canAssign, member => assign(1, member));
            BindFlowPaletteDrop(nodes[2], dragFormat, canAssign, member => assign(2, member));
            AddFlowLibraryLabel(libraryContents, "当前群聊成员");
            var codex = FlowLibraryButton(libraryContents, "打开手动交办",
                "打开本工作手动交办，保留现有流程设置。");
            codex.IsEnabled = openManual != null;
            codex.Click += delegate { editor.Close(); openManual(); };
            foreach (string member in agents.Keys)
            {
                string role = member;
                var action = FlowLibraryButton(libraryContents, agents[role],
                    canAssign(role) ? "拖到验收或执行节点。点击可应用到当前选中的任务节点。" : "请先绑定本工作的原对话。");
                action.IsEnabled = canAssign(role);
                BindFlowPaletteDrag(action, dragFormat, role);
                action.Click += delegate { assign(selectedNode == 2 ? 2 : 1, role); };
            }
            AddFlowLibraryLabel(libraryContents, "逻辑节点");
            for (int i = 0; i < nodeTitles.Length; i++)
            {
                if (i == 1 || i == 2) continue;
                int node = i;
                var logic = FlowLibraryButton(libraryContents, nodeTitles[i], "查看当前流程的节点和运行规则。");
                logic.Click += delegate { selectNode(node); };
            }
            selectNode(1);
            Action updateNodes = () => {
                nodeLabels[0].Text = "每 " + interval.Text.Trim() + " 分钟 · 跳过未完成轮次";
                nodeLabels[1].Text = displayAgent(reviewer) + " · 核对交付与证据";
                nodeLabels[2].Text = displayAgent(implementer) + " · 交付当前页";
                nodeHeadings[1].Text = titleForNode(1);
                nodeHeadings[2].Text = titleForNode(2);
                configHeader.Text = "节点配置 · " + titleForNode(selectedNode);
            };
            interval.TextChanged += delegate { updateNodes(); };
            reviewer.SelectionChanged += delegate { updateNodes(); };
            implementer.SelectionChanged += delegate { updateNodes(); };
            reviewTitle.TextChanged += delegate { updateNodes(); };
            executeTitle.TextChanged += delegate { updateNodes(); };
            updateNodes();

            var recordPanel = new StackPanel();
            var records = FlowPanel(new ScrollViewer { Content = recordPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            records.Visibility = Visibility.Collapsed;
            board.Children.Add(records);
            var manual = FlowButton("手动交办");
            if (openManual != null)
            {
                manual.Click += delegate { editor.Close(); openManual(); };
                navigation.Children.Add(manual);
            }

            Func<List<string>> pageValues = () => pages.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim()).Where(line => line.Length != 0).ToList();
            int completed = 0, currentIndex = -1;
            Action<int> refreshPages = selected => {
                var labels = pageValues();
                queue.Items.Clear();
                pageTitle.Text = (generalWorkflow ? "任务队列 " : "待修页面队列 ") + completed + " / " + labels.Count;
                for (int i = 0; i < labels.Count; i++)
                {
                    bool done = i < completed, now = i == currentIndex;
                    var item = new ListBoxItem { Content = (done ? "✓  " : now ? "●  " : "○  ") + labels[i] +
                        (now ? "   · 当前" : ""), Padding = new Thickness(8, 5, 7, 5),
                        Background = CreateBrush(done ? "#19392F" : now ? "#203D66" : "#1B2940"),
                        Foreground = CreateBrush(done ? "#A4E3C4" : "#E5F0FE"), Margin = new Thickness(0, 5, 0, 0) };
                    queue.Items.Add(item);
                }
                if (selected >= 0 && selected < queue.Items.Count) queue.SelectedIndex = selected;
            };
            Action<List<string>, int> setPages = (values, selection) => {
                pages.Text = String.Join(Environment.NewLine, values);
                refreshPages(selection);
            };
            Action appendPage = () => {
                string value = pageName.Text.Trim();
                var values = pageValues();
                if (value.Length == 0 || value.Length > 100 || values.Count >= 24 ||
                    values.Contains(value, StringComparer.OrdinalIgnoreCase))
                { notice.Text = "请输入一个不同的" + itemLabel + "名称，最多 24 项。"; return; }
                values.Add(value);
                setPages(values, values.Count - 1);
                pageName.Clear();
                notice.Text = "";
            };
            addPage.Click += delegate { appendPage(); };
            pageName.KeyDown += (sender, args) => {
                if (args.Key == System.Windows.Input.Key.Enter) { args.Handled = true; appendPage(); }
            };
            Action<int> move = direction => {
                int index = queue.SelectedIndex, next = index + direction;
                var values = pageValues();
                if (index < Math.Max(0, currentIndex) || next < Math.Max(0, currentIndex) ||
                    index < 0 || next < 0 || next >= values.Count) return;
                string page = values[index];
                values.RemoveAt(index);
                values.Insert(next, page);
                setPages(values, next);
            };
            up.Click += delegate { move(-1); };
            down.Click += delegate { move(1); };
            remove.Click += delegate {
                int index = queue.SelectedIndex;
                var values = pageValues();
                if (index < 0 || (currentIndex >= 0 && index <= currentIndex) || index < completed) return;
                values.RemoveAt(index);
                setPages(values, Math.Min(index, values.Count - 1));
            };
            refreshPages(-1);

            bool busy = false;
            bool polling = false;
            bool closed = false;
            int operationVersion = 0;
            UiReviewLoopStatus status = null;
            bool? pendingManualMode = applyingTemplate ? (bool?)preset.ManualOnly : null;
            Func<string> selectedRootId = () => {
                var picked = root.SelectedItem as ComboBoxItem;
                return picked == null ? (applyingTemplate || status == null ? null : status.RootPostId) : (string)picked.Tag;
            };
            Action updateButtons = () => {
                bool selectedRun = status != null && !applyingTemplate && selectedRootId() == status.RootPostId;
                bool enabled = selectedRun && status.Enabled;
                bool authorized = enabled && status.DotAuthorizationActive;
                bool manualMode = enabled ? status.ManualOnly : pendingManualMode ?? (selectedRun && status.ManualOnly);
                mode.Content = manualMode ? "手动运行" : "定时运行";
                mode.ToolTip = manualMode ? "切换为定时检查。当前只在单步试跑时推进。" : "切换为手动推进，保留原工单和授权。";
                mode.IsEnabled = !busy;
                enable.Content = enabled ? "授权当前循环" : "授权并启用循环";
                enable.Visibility = authorized ? Visibility.Collapsed : Visibility.Visible;
                enable.IsEnabled = !busy && status != null && (!applyingTemplate || root.SelectedItem != null) &&
                    (selectedRun || !status.HasStarted || status.State == "完成");
                pause.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
                pause.IsEnabled = !busy;
                check.IsEnabled = !busy && enabled;
                retry.Visibility = selectedRun && status.CanRetry ? Visibility.Visible : Visibility.Collapsed;
                retry.IsEnabled = !busy;
                save.IsEnabled = apply.IsEnabled = reset.IsEnabled = !busy;
            };
            Action<UiReviewLoopStatus> showStatus = value => {
                status = value;
                if (applyingTemplate)
                {
                    schedule.Text = "模板草稿";
                    completed = 0;
                    currentIndex = -1;
                    refreshPages(queue.SelectedIndex);
                    state.Text = "未授权";
                    detail.Text = "";
                    authorization.Text = "选择本工作的群聊原帖，再保存流程或授权启用。";
                    updateButtons();
                    return;
                }
                schedule.Text = value.Enabled ? (value.ManualOnly ? "仅单步推进" : "定时启用 · 每 " + value.IntervalMinutes + " 分") :
                    value.State == "完成" ? "已完成" : "定时未启用";

                bool currentRoot = !applyingTemplate && selectedRootId() == value.RootPostId;
                completed = currentRoot ? value.PassedPages : 0;
                currentIndex = currentRoot && value.HasStarted && value.State != "完成" ? completed : -1;
                refreshPages(queue.SelectedIndex);
                state.Text = value.State + (String.IsNullOrWhiteSpace(value.Page) ? "" : "  ·  " + value.Page);
                detail.Text = String.Join("  ·  ", new[] { value.Detail, value.Enabled && !value.ManualOnly ? FormatUiReviewLoopCheck(value.NextCheck) : "" }
                    .Where(text => !String.IsNullOrWhiteSpace(text)));
                authorization.Text = value.Enabled && value.DotAuthorizationActive
                    ? "已按所选成员及原对话授权。换绑、退群或授权范围变化时暂停。"
                    : "启用后，所选执行人与验收人按原帖交接。换绑后须重新确认。需逐轮确认时请选择仅单步推进。";
                updateButtons();
            };
            Func<UiReviewLoopPlan> readDraft = () => {
                var selected = root.SelectedItem as ComboBoxItem;
                if (selected == null) throw new InvalidDataException("请选择要关联的群聊原帖。");
                int minutes;
                int maxRevisions;
                if (!Int32.TryParse(interval.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out minutes) || minutes < 1)
                    throw new InvalidDataException("检查间隔须为正整数分钟。");
                if (!Int32.TryParse(revisions.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out maxRevisions) || maxRevisions < 0)
                    throw new InvalidDataException("返工次数须为大于或等于零的整数。");
                return new UiReviewLoopPlan {
                    WorkId = work, RootPostId = (string)selected.Tag, Reviewer = reviewer.SelectedValue as string,
                    Implementer = implementer.SelectedValue as string,
                    ReviewInstructions = FlowTaskContent(reviewTitle.Text, nodeTitles[1], reviewDescription.Text, review.Text),
                    ImplementationInstructions = FlowTaskContent(executeTitle.Text, nodeTitles[2], executeDescription.Text, implementation.Text),
                    IntervalMinutes = minutes, MaxRevisions = maxRevisions,
                    Pages = pages.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(line => line.Trim()).Where(line => line.Length != 0).ToArray()
                };
            };
            Func<Action, string, Task> perform = async (operation, success) => {
                busy = true;
                operationVersion++;
                updateButtons();
                notice.Text = "";
                try
                {
                    var updated = await Task.Run(() => { operation(); return loop.ReadStatus(work); });
                    if (closed) return;
                    showStatus(updated);
                    notice.Text = success;
                }
                catch (Exception error)
                {
                    if (!IsUiReviewLoopError(error)) throw;
                    if (!closed) notice.Text = UiReviewLoopErrorMessage(error);
                }
                finally
                {
                    busy = false;
                    if (!closed) updateButtons();
                }
            };
            RoutedEventHandler saveFlow = async delegate {
                try
                {
                    var draft = readDraft();
                    var modeToSave = pendingManualMode;
                    await perform(() => {
                        loop.Save(draft, modeToSave, applyingTemplate);
                        applyingTemplate = false;
                    }, "已保存");
                }
                catch (InvalidDataException error) { notice.Text = error.Message; }
            };
            save.Click += saveFlow;
            apply.Click += saveFlow;
            reset.Click += async delegate {
                try
                {
                    var saved = applyingTemplate ? preset.DraftFor(work) : await Task.Run(() => loop.ReadPlan(work));
                    var anchor = applyingTemplate ? null : String.IsNullOrWhiteSpace(saved.RootPostId) ? selectedPostId : saved.RootPostId;
                    root.SelectedItem = root.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == anchor);
                    reviewer.SelectedValue = saved.Reviewer;
                    implementer.SelectedValue = saved.Implementer;
                    ReadFlowTaskContent(saved.ReviewInstructions, nodeTitles[1], reviewTitle, reviewDescription, review);
                    ReadFlowTaskContent(saved.ImplementationInstructions, nodeTitles[2], executeTitle, executeDescription, implementation);
                    pendingManualMode = applyingTemplate ? (bool?)preset.ManualOnly : null;
                    updateButtons();
                    interval.Text = saved.IntervalMinutes.ToString(CultureInfo.InvariantCulture);
                    revisions.Text = saved.MaxRevisions.ToString(CultureInfo.InvariantCulture);
                    setPages((saved.Pages ?? new string[0]).ToList(), -1);
                    notice.Text = "已恢复上次保存的配置。";
                }
                catch (Exception error)
                {
                    if (!IsUiReviewLoopError(error)) throw;
                    notice.Text = UiReviewLoopErrorMessage(error);
                }
            };
            enable.Click += async delegate {
                try
                {
                    var draft = readDraft();
                    var modeToEnable = pendingManualMode;
                    await perform(() => {
                        loop.SaveAndEnableAuthorized(draft, new UiReviewLoopTransport(_services.WorkspaceStore), modeToEnable, applyingTemplate);
                        applyingTemplate = false;
                    }, "已授权并启用循环");
                    if (status != null && status.Enabled) pendingManualMode = null;
                }
                catch (InvalidDataException error) { notice.Text = error.Message; }
            };
            mode.Click += async delegate {
                string expected = selectedRootId();
                if (!applyingTemplate && status != null && status.Enabled && expected == status.RootPostId)
                {
                    bool manualOnly = !status.ManualOnly;
                    await perform(() => loop.SetManualOnly(work, manualOnly, expected),
                        manualOnly ? "已切换为手动推进" : "已恢复定时检查");
                }
                else
                {
                    pendingManualMode = !(pendingManualMode ?? (status != null && expected == status.RootPostId && status.ManualOnly));
                    updateButtons();
                }
            };
            pause.Click += async delegate {
                string expected = selectedRootId();
                await perform(() => loop.SetEnabled(work, false, expectedRoot: expected), "已暂停派发");
            };
            check.Click += async delegate {
                string expected = selectedRootId();
                await perform(() => loop.Tick(work, new UiReviewLoopTransport(_services.WorkspaceStore), true, expected), "检查已结束");
            };
            retry.Click += async delegate {
                string expected = selectedRootId();
                await perform(() => loop.RetryBlocked(work, new UiReviewLoopTransport(_services.WorkspaceStore), expected), "已提交重办");
            };
            open.Click += delegate {
                var item = root.SelectedItem as ComboBoxItem;
                var anchor = item == null ? (applyingTemplate || status == null ? null : status.RootPostId) : (string)item.Tag;
                if (!String.IsNullOrWhiteSpace(anchor) && locate(anchor)) editor.Close();
                else notice.Text = "原帖未在当前群聊载入，请先返回群聊。";
            };
            close.Click += delegate { editor.Close(); };
            updateButtons();
            var refreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4) };
            Func<Task> poll = async () => {
                if (busy || polling || closed) return;
                polling = true;
                int version = operationVersion;
                try
                {
                    var snapshot = await Task.Run(() => loop.ReadStatus(work));
                    if (!busy && !closed && operationVersion == version) showStatus(snapshot);
                }
                catch (Exception error)
                {
                    if (!IsUiReviewLoopError(error)) throw;
                    if (!busy && !closed && operationVersion == version) notice.Text = UiReviewLoopErrorMessage(error);
                }
                finally { polling = false; }
            };
            bool loadingRecords = false;
            Func<Task> loadRecords = async () => {
                if (loadingRecords || closed || records.Visibility != Visibility.Visible) return;
                loadingRecords = true;
                try
                {
                    var choice = root.SelectedItem as ComboBoxItem;
                    var key = choice != null ? (string)choice.Tag : applyingTemplate || status == null ? plan.RootPostId : status.RootPostId;
                    var rows = await Task.Run(() => ReadUiFlowRecords(work, ledger, key));
                    if (!closed && records.Visibility == Visibility.Visible)
                        RenderUiFlowRecords(recordPanel, rows, post => {
                            if (locate(post)) editor.Close();
                            else notice.Text = "此记录未在群聊中加载。";
                        });
                }
                catch (Exception error)
                {
                    if (!IsUiReviewLoopError(error)) throw;
                    notice.Text = UiReviewLoopErrorMessage(error);
                }
                finally { loadingRecords = false; }
            };
            root.SelectionChanged += async delegate {
                if (status != null) showStatus(status);
                await loadRecords();
            };
            editTab.Click += delegate {
                records.Visibility = Visibility.Collapsed;
                layout.Visibility = Visibility.Visible;
                fitLibrary();
            };
            recordTab.Click += async delegate {
                layout.Visibility = Visibility.Collapsed;
                records.Visibility = Visibility.Visible;
                fitLibrary();
                await loadRecords();
            };
            editor.Loaded += async delegate { await poll(); };
            refreshTimer.Tick += async delegate { await poll(); await loadRecords(); };
            editor.Closed += delegate { closed = true; refreshTimer.Stop(); };
            refreshTimer.Start();
            editor.ShowDialog();
        }

        private static bool IsUiReviewLoopError(Exception error)
        {
            return error is InvalidDataException || error is IOException || error is UnauthorizedAccessException || error is InvalidOperationException ||
                error is ArgumentException || error is FormatException || error is TimeoutException;
        }

        private static string UiReviewLoopErrorMessage(Exception error)
        {
            return error is InvalidDataException ? error.Message : "无法读取或更新循环，请稍后核对运行状态。";
        }

        private static string FormatUiReviewLoopCheck(string value)
        {
            DateTimeOffset checkpoint;
            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out checkpoint)
                ? "下次检查 " + checkpoint.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) + " 北京时间"
                : "";
        }

        private static ComboBox UiReviewLoopChoice(string name)
        {
            var combo = new ComboBox { Height = 29, VerticalContentAlignment = VerticalAlignment.Center,
                Foreground = CreateBrush("#17243A"), Background = CreateBrush("#E2EBF7"), BorderBrush = CreateBrush("#5C7393") };
            AutomationProperties.SetName(combo, name);
            return combo;
        }

        private static TextBox UiReviewLoopText(string name, string value, double minHeight = 30)
        {
            var field = new TextBox {
                Text = value ?? "", MinHeight = minHeight, AcceptsReturn = minHeight > 30,
                TextWrapping = TextWrapping.Wrap, Padding = new Thickness(7, 4, 7, 4),
                Foreground = CreateBrush("#E6EFFD"), Background = CreateBrush("#1B263A"), BorderBrush = CreateBrush("#425978"),
                CaretBrush = CreateBrush("#E6EFFD"), VerticalScrollBarVisibility = minHeight > 30
                    ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
            };
            if (minHeight > 30) field.MaxHeight = 180;
            AutomationProperties.SetName(field, name);
            return field;
        }

        private void AddUiReviewLoopField(Panel parent, string label, FrameworkElement input)
        {
            var heading = FollowCompact(label, 13, "#D6E3F6");
            heading.Margin = new Thickness(0, 0, 0, 4);
            parent.Children.Add(heading);
            input.Margin = new Thickness(0, 0, 0, 10);
            parent.Children.Add(input);
        }

        private static Tuple<StackPanel, StackPanel> UiReviewLoopPair(Panel parent)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var left = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            var right = new StackPanel();
            Grid.SetColumn(right, 1);
            grid.Children.Add(left);
            grid.Children.Add(right);
            parent.Children.Add(grid);
            return Tuple.Create(left, right);
        }
    }
}
