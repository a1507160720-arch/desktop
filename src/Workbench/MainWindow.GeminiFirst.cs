using System.Linq;
using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private void AddGeminiFirstAction(WrapPanel actions, WorkEvent work)
        {
            actions.Children.Add(GeminiFirstButton("Gemini 讨论监听", delegate { ShowGeminiFirst(work); }));
        }

        private static Button GeminiFirstButton(string label, Action action, bool primary = false)
        {
            var button = MakeActionButton(label, primary ? "#EFF6FF" : "#FFFFFF",
                primary ? "#1D4ED8" : "#334155", primary ? "#BFDBFE" : "#CBD5E1");
            button.Margin = new Thickness(0, 4, 7, 2);
            AutomationProperties.SetName(button, label);
            button.Click += delegate { action(); };
            return button;
        }

        private void ShowGeminiFirst(WorkEvent work)
        {
            var body = new StackPanel();
            var dialog = CreateFollowDetail("Gemini 讨论监听", body, null, null);
            dialog.Owner = this;
            dialog.Width = 740;
            dialog.Height = 640;
            dialog.MinWidth = 430;
            dialog.MinHeight = 360;
            Action refresh = null;
            refresh = delegate {
                body.Children.Clear();
                body.Children.Add(FollowHeading(work.Title));
                GeminiFirstState state;
                try
                {
                    state = _services.Conversation.GeminiFirstState(work.WorkId);
                    if (String.IsNullOrWhiteSpace(state.GeminiUrl))
                        state.GeminiUrl = _services.Conversation.GeminiFirstBoundUrlForSettings(work.WorkId);
                }
                catch (Exception ex)
                {
                    body.Children.Add(FollowText("无法读取讨论记录：" + ex.Message, "#991B1B"));
                    body.Children.Add(GeminiFirstButton("重新读取", refresh));
                    return;
                }
                bool legacy = !state.Sidecar && !String.IsNullOrWhiteSpace(state.MonitorThread);
                body.Children.Add(FollowText(legacy && state.Enabled
                    ? "本工作沿用独立 Codex 核查和方案审批。"
                    : "在绑定的 Gemini 原对话里可以请 Codex 回答问题、查找文件或上传指定文件。子智能体也会核查有证据的事实错误。"));
                var actions = new WrapPanel();
                if (!legacy || !state.Enabled)
                {
                    bool listening = state.Sidecar && state.Enabled;
                    actions.Children.Add(GeminiFirstButton(listening ? "暂停监听" : "开启监听", delegate {
                        GeminiFirstAction(dialog, delegate {
                            _services.Conversation.ConfigureGeminiSidecar(work.WorkId, !listening);
                        }, refresh);
                    }, !listening));
                }
                if (state.Enabled && state.Sidecar && !String.IsNullOrWhiteSpace(state.GeminiUrl))
                {
                    bool delegation = SharedConversation.GeminiDelegationEnabled(state);
                    actions.Children.Add(GeminiFirstButton(delegation ? "暂停 Gemini 研究委托" : "允许 Gemini 委托研究任务", delegate {
                        GeminiFirstAction(dialog, delegate {
                            _services.Conversation.ConfigureGeminiDelegation(work.WorkId, !delegation);
                        }, refresh);
                    }));
                    body.Children.Add(FollowText(delegation
                        ? "绑定 Gemini 可以直接请 Codex 核对资料和整理失效证据。"
                        : "开启研究委托后，绑定 Gemini 可以直接请 Codex 核对资料和整理失效证据。"));
                }
                if (!String.IsNullOrWhiteSpace(state.GeminiUrl))
                    actions.Children.Add(GeminiFirstButton("复制原 Gemini 对话链接", delegate {
                        GeminiFirstAction(dialog, delegate { Clipboard.SetText(state.GeminiUrl); }, null);
                    }));
                if (legacy) actions.Children.Add(GeminiFirstButton("原独立监听设置", delegate {
                    EditGeminiFirstSettings(dialog, work.WorkId, state, refresh);
                }));
                actions.Children.Add(GeminiFirstButton("刷新讨论记录", refresh));
                body.Children.Add(actions);
                body.Children.Add(FollowText("状态：" + (state.Enabled ? "已开启" : "未开启") +
                    (String.IsNullOrWhiteSpace(state.LastStatus) ? "" : " · " + state.LastStatus)));
                bool reviewHeld = state.BatchId != null && !String.IsNullOrWhiteSpace(state.ReviewHoldReason);
                if (reviewHeld) body.Children.Add(FollowText("回传审核待处理：" + state.ReviewHoldReason));
                if (state.Enabled && state.Sidecar && state.PendingSidecarSources.Count != 0)
                    body.Children.Add(FollowText("待 Codex 接手 " + state.PendingSidecarSources.Count + " 条"));
                if (state.Enabled && state.Sidecar)
                {
                    var pendingReviews = state.DispatchReviews.Where(entry => !entry.Flag.HasValue).ToList();
                    if (pendingReviews.Count != 0)
                        body.Children.Add(FollowText("待 GPT 审核 " + pendingReviews.Count + " 条" +
                            (pendingReviews[0].HoldReason == null ? "" : " · " + pendingReviews[0].HoldReason)));
                }
                if (state.Enabled && !String.IsNullOrWhiteSpace(state.ReadStatus)) body.Children.Add(FollowText("监听连接：" + state.ReadStatus));
                if (state.Enabled && state.Sidecar && state.CommandStatus != null) body.Children.Add(FollowText("命令行回传：" + state.CommandStatus));
                if (String.IsNullOrWhiteSpace(state.GeminiUrl))
                    body.Children.Add(FollowText("尚无可打开的 Gemini 原对话。先完成此工作的 Gemini 绑定。"));
                if (state.Enabled && legacy)
                    body.Children.Add(FollowText("监听 Codex：" + state.MonitorThread, "#475569"));
                DateTimeOffset started;
                bool retry = state.BatchId != null && (reviewHeld || (state.LastStatus ?? "").Contains("停自动重发") ||
                    (SharedConversation.TryBeijingTime(state.BatchStartedAt, out started) &&
                     (DateTimeOffset.UtcNow - started).TotalMinutes >= 3));
                if (retry) body.Children.Add(GeminiFirstButton(reviewHeld ? "重试暂缓批次" : "重新核查未处理消息", delegate {
                    if (!reviewHeld && MessageBox.Show(dialog, "请先确认原核查未继续处理。重试会使原批次的回报失效。", "重新核查",
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                    GeminiFirstAction(dialog, delegate {
                        _services.Conversation.RetryGeminiFirstMonitor(work.WorkId, state.BatchId);
                    }, refresh);
                }));
                if (legacy)
                {
                    AddGeminiFirstPlan(body, dialog, work.WorkId, state, refresh);
                    AddGeminiFirstQuestions(body, dialog, work.WorkId, state, refresh);
                }
                if (state.Sidecar)
                {
                    var results = GeminiFirstSection(body, "Codex 回报");
                    if (state.SidecarReplies.Count == 0)
                        results.Children.Add(FollowText("尚无回报。"));
                    for (int index = state.SidecarReplies.Count - 1; index >= 0; index--)
                    {
                        var reply = state.SidecarReplies[index];
                        string delivery = !String.IsNullOrWhiteSpace(reply.NativeId) ? "已在 Gemini 原对话核实送达" :
                            reply.Claimed ? "Gemini 送达待核对" : "等待回传 Gemini";
                        results.Children.Add(FollowSubheading(delivery));
                        results.Children.Add(FollowText(reply.Text));
                    }
                }
                if (legacy || state.Facts.Count > 0) AddGeminiFirstFacts(body, state);
                if (state.Facts.Count > state.ReadFactCount)
                    body.Children.Add(GeminiFirstButton("本轮事实核查已读", delegate {
                        GeminiFirstAction(dialog, delegate {
                            _services.Conversation.MarkGeminiFirstFactsSeen(work.WorkId, state.Facts.Count);
                        }, refresh);
                    }));
            };
            refresh();
            string observed = _services.Conversation.Revision();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            timer.Tick += delegate {
                if (!dialog.IsActive) return; // Do not disturb a nested approval, answer or settings draft.
                string current = _services.Conversation.Revision();
                if (current == observed) return;
                observed = current;
                refresh();
            };
            dialog.Closed += delegate { timer.Stop(); };
            timer.Start();
            dialog.ShowDialog();
        }

        private void AddGeminiFirstPlan(StackPanel body, Window dialog, string workId,
            GeminiFirstState state, Action refresh)
        {
            var section = GeminiFirstSection(body, "待执行方案");
            if (String.IsNullOrWhiteSpace(state.PlanId))
            {
                section.Children.Add(FollowText("尚未登记可确认的方案版本。"));
                return;
            }
            var version = new TextBox { Text = state.PlanId, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 0, 5) };
            AutomationProperties.SetName(version, "方案版本");
            section.Children.Add(FollowText("方案版本"));
            section.Children.Add(version);
            section.Children.Add(FollowText(state.PlanSummary ?? ""));
            if (state.PlanDecision == "approved")
                section.Children.Add(FollowText("已批准此版本。", "#166534"));
            else if (state.PlanDecision == "completed")
                section.Children.Add(FollowText("执行 Codex 已回传此版本的结果。", "#166534"));
            else if (state.PlanDecision == "returned")
                section.Children.Add(FollowText("此版本已退回讨论。需要重新登记并确认新版本。", "#92400E"));
            else if (state.Enabled)
            {
                var actions = new WrapPanel();
                var approve = GeminiFirstButton("批准此版本", delegate {
                    var result = MessageBox.Show(dialog, "批准后，Codex 可以执行下面这个版本。之后修改方案需要重新确认。\n\n版本：" +
                        state.PlanId, "确认批准此版本", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                    if (result == MessageBoxResult.Yes)
                        GeminiFirstAction(dialog, delegate {
                            _services.Conversation.DecideGeminiFirst(workId, state.PlanId, "approve");
                        }, refresh);
                }, true);
                approve.IsEnabled = state.CanApprove;
                if (!state.CanApprove)
                    section.Children.Add(FollowText("目前不能批准。请先处理下方等待你确认的问题，或刷新记录查看最新状态。"));
                actions.Children.Add(approve);
                actions.Children.Add(GeminiFirstButton("退回讨论", delegate {
                    GeminiFirstAction(dialog, delegate {
                        _services.Conversation.DecideGeminiFirst(workId, state.PlanId, "return");
                    }, refresh);
                }));
                section.Children.Add(actions);
            }
        }

        private void AddGeminiFirstQuestions(StackPanel body, Window dialog, string workId,
            GeminiFirstState state, Action refresh)
        {
            var section = GeminiFirstSection(body, "需要你最终回答的问题");
            if (state.Questions == null || state.Questions.Count == 0)
                section.Children.Add(FollowText("暂无。"));
            else foreach (var question in state.Questions)
            {
                section.Children.Add(FollowSubheading(question.Text));
                if (!String.IsNullOrWhiteSpace(question.GeminiAnswer))
                    section.Children.Add(FollowText("Gemini 的意见：" + question.GeminiAnswer));
                if (!String.IsNullOrWhiteSpace(question.UserAnswer))
                    section.Children.Add(FollowText("你的最终回答：" + question.UserAnswer, "#166534"));
                else if (state.Enabled)
                {
                    string questionId = question.Id;
                    string questionText = question.Text;
                    section.Children.Add(new Border { HorizontalAlignment = HorizontalAlignment.Left,
                        Child = GeminiFirstButton("提交最终回答", delegate {
                            EditGeminiFirstAnswer(dialog, workId, questionId, questionText, refresh);
                        }) });
                }
            }
        }

        private static void AddGeminiFirstFacts(StackPanel body, GeminiFirstState state)
        {
            var section = GeminiFirstSection(body, "事实核对记录");
            if (state.Facts == null || state.Facts.Count == 0)
                section.Children.Add(FollowText("暂无。"));
            else foreach (var fact in state.Facts)
            {
                section.Children.Add(FollowSubheading(fact.Claim));
                if (!String.IsNullOrWhiteSpace(fact.Evidence))
                    section.Children.Add(FollowText("证据：" + fact.Evidence));
                if (!String.IsNullOrWhiteSpace(fact.Correction))
                    section.Children.Add(FollowText("纠正：" + fact.Correction, "#92400E"));
                if (!String.IsNullOrWhiteSpace(fact.SourceId))
                    section.Children.Add(FollowText("来源：" + fact.SourceId, "#475569"));
            }
        }

        private void EditGeminiFirstSettings(Window owner, string workId, GeminiFirstState state, Action refresh)
        {
            var body = new StackPanel();
            var dialog = CreateFollowDetail("Gemini 监听设置", body, null, null);
            dialog.Owner = owner;
            dialog.Height = 365;
            var enabled = new CheckBox { Content = "允许读取原 Gemini 对话与核对事实", IsChecked = state.Enabled,
                Margin = new Thickness(0, 5, 0, 5), IsEnabled = state.Enabled || !String.IsNullOrWhiteSpace(state.GeminiUrl) };
            body.Children.Add(enabled);
            body.Children.Add(FollowText("启用后，指定的本机 Codex 对话可以读本工作绑定的 Gemini 原对话。它不会替你批准方案；讨论也无需在此重新发起。"));
            body.Children.Add(FollowText("选择独立的本机 Codex 监听对话。粘贴 codex://threads/… 链接。"));
            var input = new TextBox { Text = state.MonitorThread ?? "", Margin = new Thickness(0, 3, 0, 4),
                Padding = new Thickness(5), VerticalContentAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(input, "本机 Codex 监听对话链接");
            body.Children.Add(input);
            var save = GeminiFirstButton("保存监听设置", delegate {
                GeminiFirstAction(dialog, delegate {
                    _services.Conversation.ConfigureGeminiFirst(workId, enabled.IsChecked == true, input.Text.Trim());
                }, delegate { dialog.Close(); refresh(); });
            }, true);
            Action update = delegate {
                save.IsEnabled = enabled.IsChecked != true || (!String.IsNullOrWhiteSpace(state.GeminiUrl) &&
                    !String.IsNullOrWhiteSpace(input.Text));
            };
            enabled.Checked += delegate { update(); };
            enabled.Unchecked += delegate { update(); };
            input.TextChanged += delegate { update(); };
            update();
            save.HorizontalAlignment = HorizontalAlignment.Left;
            body.Children.Add(save);
            dialog.ShowDialog();
        }

        private void EditGeminiFirstAnswer(Window owner, string workId, string questionId, string question, Action refresh)
        {
            var body = new StackPanel();
            var dialog = CreateFollowDetail("提交最终回答", body, null, null);
            dialog.Owner = owner;
            dialog.Height = 390;
            body.Children.Add(FollowHeading(question));
            body.Children.Add(FollowText("这里记录你的最终回答，不代表批准任何方案。"));
            var input = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                MinHeight = 95, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(5) };
            AutomationProperties.SetName(input, "你的最终回答");
            body.Children.Add(input);
            var save = GeminiFirstButton("保存回答", delegate {
                GeminiFirstAction(dialog, delegate {
                    _services.Conversation.AnswerGeminiFirst(workId, questionId, input.Text.Trim());
                }, delegate { dialog.Close(); refresh(); });
            }, true);
            save.HorizontalAlignment = HorizontalAlignment.Left;
            save.IsEnabled = false;
            input.TextChanged += delegate { save.IsEnabled = !String.IsNullOrWhiteSpace(input.Text); };
            dialog.Loaded += delegate { input.Focus(); };
            body.Children.Add(save);
            dialog.ShowDialog();
        }

        private static StackPanel GeminiFirstSection(StackPanel body, string title)
        {
            var section = new StackPanel();
            section.Children.Add(FollowHeading(title));
            body.Children.Add(new Border { Background = CreateBrush("#FFFFFF"), BorderBrush = CreateBrush("#DCE2EC"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10),
                Margin = new Thickness(0, 8, 0, 0), Child = section });
            return section;
        }

        private static TextBlock FollowSubheading(string text)
        {
            var label = FollowText(text, "#0F172A");
            label.FontWeight = FontWeights.SemiBold;
            label.Margin = new Thickness(0, 8, 0, 3);
            return label;
        }

        private static void GeminiFirstAction(Window owner, Action action, Action after)
        {
            try { action(); }
            catch (Exception ex)
            {
                MessageBox.Show(owner, ex.Message, "操作未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (after != null) after();
        }
    }
}
