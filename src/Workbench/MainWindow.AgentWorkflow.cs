using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private UIElement BuildAgentWorkflowSettings()
        {
            var section = new StackPanel { Margin = new Thickness(12) };
            var fields = new StackPanel();
            var destination = new StackPanel();
            section.Children.Add(FollowPanel(fields));
            section.Children.Add(FollowPanel(destination));
            fields.Children.Add(FollowHeading("通用协作模板"));
            fields.Children.Add(FollowText("触发 → 智能体执行 → 独立验收 → 通过后接下一项，未通过返工。", "#475569"));

            var executors = WorkGroupLedger.Members.ToArray();
            var roles = NewModelGrid();
            fields.Children.Add(roles);
            var implementer = ModelChoice(roles, "执行智能体", executors, "Dot");
            var reviewer = ModelChoice(roles, "验收智能体", executors, "WorkBuddy");

            var timing = NewModelGrid();
            fields.Children.Add(timing);
            var trigger = ModelChoice(timing, "推进方式", new[] { "定时检查", "仅手动推进" }, "定时检查");
            var interval = NewAgentWorkflowField("检查间隔（分钟）");
            var retries = NewAgentWorkflowField("每项返工上限");
            AddAgentWorkflowField(fields, "检查间隔（分钟）", interval);
            AddAgentWorkflowField(fields, "每项返工上限", retries);

            var tasks = NewAgentWorkflowField("任务顺序（每行一项）", 62);
            var execute = NewAgentWorkflowField("执行任务模板", 75);
            var review = NewAgentWorkflowField("验收任务模板", 75);
            AddAgentWorkflowField(fields, "任务顺序（每行一项）", tasks);
            AddAgentWorkflowField(fields, "执行任务模板", execute);
            AddAgentWorkflowField(fields, "验收任务模板", review);
            fields.Children.Add(FollowCompact("可用变量 " + String.Join("  ", UiReviewLoop.TemplateVariables), 11, "#475569"));

            var save = AgentWorkflowButton(fields, "保存全局模板", true);
            var status = FollowText("", "#475569");
            fields.Children.Add(status);
            Action<AgentWorkflowTemplate> display = preset => {
                implementer.SelectedItem = preset.Implementer;
                reviewer.SelectedItem = preset.Reviewer;
                trigger.SelectedIndex = preset.ManualOnly ? 1 : 0;
                interval.Text = preset.IntervalMinutes.ToString(CultureInfo.InvariantCulture);
                retries.Text = preset.MaxRevisions.ToString(CultureInfo.InvariantCulture);
                tasks.Text = String.Join(Environment.NewLine, preset.Tasks);
                execute.Text = preset.ImplementationInstructions;
                review.Text = preset.ReviewInstructions;
            };
            try { display(AgentWorkflowTemplate.Read(_services.DataDirectory)); }
            catch (Exception error)
            {
                if (!IsUiReviewLoopError(error)) throw;
                status.Text = "无法读取已保存模板。重新保存前，请核对填写内容。";
            }

            Func<AgentWorkflowTemplate> readDraft = () => {
                int minutes;
                int limit;
                if (!Int32.TryParse(interval.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out minutes) ||
                    !Int32.TryParse(retries.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out limit))
                    throw new InvalidDataException("请填写有效的检查间隔和返工次数。");
                var preset = new AgentWorkflowTemplate {
                    Implementer = implementer.SelectedItem as string, Reviewer = reviewer.SelectedItem as string,
                    IntervalMinutes = minutes, MaxRevisions = limit, ManualOnly = trigger.SelectedIndex == 1,
                    Tasks = tasks.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(task => task.Trim()).Where(task => task.Length != 0).ToArray(),
                    ImplementationInstructions = execute.Text.Trim(), ReviewInstructions = review.Text.Trim()
                };
                UiReviewLoop.ValidateTaskDefinition(preset.DraftFor(null));
                return preset;
            };
            save.Click += delegate {
                try
                {
                    readDraft().Save(_services.DataDirectory);
                    status.Text = "已保存全局模板。";
                }
                catch (Exception error)
                {
                    if (!IsUiReviewLoopError(error)) throw;
                    status.Text = error is InvalidDataException ? error.Message : "保存失败，请重试。";
                }
            };

            destination.Children.Add(FollowHeading("用于现有工作"));
            var works = new ComboBox { MinHeight = 30 };
            AutomationProperties.SetName(works, "协作流程工作");
            works.DisplayMemberPath = "Title";
            AddAgentWorkflowField(destination, "选择工作", works);
            var actions = new WrapPanel();
            destination.Children.Add(actions);
            var apply = AgentWorkflowButton(actions, "套用到工作", true);
            var open = AgentWorkflowButton(actions, "打开当前流程", false);
            var targetStatus = FollowText("在编排界面选定群聊原帖后，可保存草稿或授权启用。", "#475569");
            destination.Children.Add(targetStatus);

            Action refreshWorks = () => {
                try
                {
                    var previous = works.SelectedItem as WorkEvent;
                    var choices = _services.WorkspaceStore.Read(WorkStore.Now.Date).Work;
                    works.ItemsSource = choices;
                    works.SelectedItem = previous == null ? null : choices.FirstOrDefault(work => work.WorkId == previous.WorkId);
                }
                catch (Exception error)
                {
                    if (!IsUiReviewLoopError(error)) throw;
                    targetStatus.Text = "无法读取工作列表，请重新打开下拉列表。";
                }
            };
            works.DropDownOpened += delegate { refreshWorks(); };
            section.Loaded += delegate { refreshWorks(); };
            Action<AgentWorkflowTemplate> openEditor = preset => {
                var chosen = works.SelectedItem as WorkEvent;
                if (chosen == null) { targetStatus.Text = "请先选择工作。"; return; }
                var workId = chosen.WorkId;
                if (preset != null)
                {
                    try
                    {
                        var current = new UiReviewLoop(_services.WorkspaceStore).ReadStatus(workId);
                        if (current.RootPostId != null && current.State != "完成")
                        {
                            targetStatus.Text = "该工作已有流程（" + current.State +
                                "）。请用「打开当前流程」查看或继续。完成后可为新原帖套用模板。";
                            return;
                        }
                    }
                    catch (Exception error)
                    {
                        if (!IsUiReviewLoopError(error)) throw;
                        targetStatus.Text = UiReviewLoopErrorMessage(error);
                        return;
                    }
                }
                var owner = Window.GetWindow(section);
                if (owner == null) return;
                owner.Close();
                Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => {
                    _groupInitialWorkId = workId;
                    SwitchView(TaskGroupView);
                    if (_openTaskGroupWorkflow != null) _openTaskGroupWorkflow(workId, preset);
                }));
            };
            apply.Click += delegate {
                try { openEditor(readDraft()); }
                catch (InvalidDataException error) { targetStatus.Text = error.Message; }
            };
            open.Click += delegate { openEditor(null); };
            return section;
        }

        private static TextBox NewAgentWorkflowField(string name, double height = 30)
        {
            var field = new TextBox {
                MinHeight = height, Padding = new Thickness(6), AcceptsReturn = height > 30,
                TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            if (height > 30) field.MaxHeight = 120;
            AutomationProperties.SetName(field, name);
            return field;
        }

        private void AddAgentWorkflowField(Panel section, string label, Control field)
        {
            var heading = FollowCompact(label, 12, "#334155");
            heading.Margin = new Thickness(0, 5, 0, 4);
            section.Children.Add(heading);
            field.Margin = new Thickness(0, 0, 0, 5);
            section.Children.Add(field);
        }

        private Button AgentWorkflowButton(Panel section, string name, bool primary)
        {
            var button = MakeActionButton(name, primary ? "#EFF6FF" : "#FFFFFF",
                primary ? "#1D4ED8" : "#334155", "#BFDBFE");
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.Margin = new Thickness(0, 8, 7, 4);
            section.Children.Add(button);
            return button;
        }
    }
}
