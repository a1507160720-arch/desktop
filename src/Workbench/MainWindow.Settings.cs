using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Data;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private Button BuildSettingsButton()
        {
            var face = new StackPanel { Orientation = Orientation.Horizontal };
            face.Children.Add(new TextBlock { Text = "\uE713", FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 15, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) });
            face.Children.Add(new TextBlock { Text = "设置", VerticalAlignment = VerticalAlignment.Center });
            var button = MakeActionButton("", "#FFFFFF", "#27374D", "#CBD5E1");
            button.Content = face;
            button.Padding = new Thickness(12, 0, 12, 0);
            button.VerticalAlignment = VerticalAlignment.Top;
            AutomationProperties.SetName(button, "设置");
            button.Click += delegate { OpenWorkbenchSettings(); };
            return button;
        }

        private void OpenWorkbenchSettings(string initialPage = null)
        {
            var content = new DockPanel { Margin = new Thickness(22, 18, 22, 18) };
            var dialog = new Window { Owner = this, Title = "工作台设置", Width = 760, Height = 590, MinWidth = 520,
                MaxHeight = SystemParameters.WorkArea.Height - 24, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = CreateBrush("#F5F7FA"), ResizeMode = ResizeMode.CanResize, Content = content };
            var close = MakeActionButton("关闭", "#FFFFFF", "#334155", "#CBD5E1");
            close.IsCancel = true;
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.Margin = new Thickness(0, 8, 0, 0);
            close.Click += delegate { dialog.Close(); };
            DockPanel.SetDock(close, Dock.Bottom);
            content.Children.Add(close);
            var heading = FollowHeading("工作台设置");
            heading.Margin = new Thickness(0, 0, 0, 12);
            DockPanel.SetDock(heading, Dock.Top);
            content.Children.Add(heading);
            var pages = BuildModelSettingsPages();
            if (initialPage != null)
                pages.SelectedItem = pages.Items.OfType<TabItem>().FirstOrDefault(item => Equals(item.Header, initialPage)) ?? pages.SelectedItem;
            content.Children.Add(pages);
            dialog.ShowDialog();
            _services.GroupUsage.ReloadSettings();
        }

        private TabControl BuildModelSettingsPages()
        {
            var settings = ModelSettings.Read(_services.DataDirectory);
            var keys = _services.UsesDemoData ? new ApiKeys(Path.Combine(_services.DataDirectory, "api-keys"), false) : ApiKeys.Current;
            var api = new StackPanel { Margin = new Thickness(12) };
            var description = FollowText("GPT 优先使用所选密钥；到期或服务确认额度用尽后使用可用备用。原有密钥仍可从环境变量读取。");
            description.Margin = new Thickness(0, 0, 0, 9);
            api.Children.Add(description);
            api.Children.Add(BuildGptKeyProfiles(keys));
            api.Children.Add(BuildApiKeySetting(keys, ApiProvider.DeepSeek, "DeepSeek", "DEEPSEEK_API_KEY"));

            var coding = new StackPanel { Margin = new Thickness(12) };
            var modelCard = new StackPanel();
            modelCard.Children.Add(FollowHeading("Gemini 网页设置"));
            var webModels = NewModelGrid();
            modelCard.Children.Add(webModels);
            var gemini = ModelChoice(webModels, "Gemini 网页模型", ModelSettings.GeminiChoices,
                settings.Gemini ?? ModelSettings.GeminiChoices[0]);
            var thinking = ModelChoice(webModels, "Neon 思考强度", ModelSettings.ThinkingChoices, settings.GeminiThinking);
            thinking.IsEnabled = Equals(gemini.SelectedItem, "4 Neon");
            gemini.SelectionChanged += delegate { thinking.IsEnabled = Equals(gemini.SelectedItem, "4 Neon"); };
            var waitGrid = NewModelGrid();
            modelCard.Children.Add(waitGrid);
            var uploadDelay = ModelChoice(waitGrid, "附件就绪后发送延迟（秒）",
                Enumerable.Range(0, ModelSettings.GeminiMaxAttachmentSettleSeconds + 1).Select(value => value.ToString()).ToArray(),
                settings.AttachmentSettleSeconds.ToString());
            modelCard.Children.Add(FollowCompact("默认 5 秒，仅适用于带附件的消息。上传中或上传失败不会发送；文本消息不额外等待。", 11, "#475569"));
            AddModelSave(modelCard, "保存网页模型", current => {
                current.Gemini = (string)gemini.SelectedItem;
                current.GeminiThinking = (string)thinking.SelectedItem;
                current.GeminiAttachmentSettleSeconds = uploadDelay.SelectedIndex;
            }, true);
            var browser = BuildModelSwitch("默认使用日常 Chrome",
                "工作未指定浏览器时使用日常 Chrome。关闭后，未指定浏览器的工作使用专用 Chrome。可在各工作的归集设置中指定浏览器。",
                settings.DefaultDailyGemini, (current, value) => current.GeminiDefaultDailyChrome = value,
                "已保存，下次调用生效。");
            browser.Margin = new Thickness(0, 12, 0, 0);
            modelCard.Children.Add(browser);
            var currentOnly = BuildModelSwitch("只发送本轮内容",
                "新消息优先于旧回执。发送前清空当前绑定对话输入框中的旧文字和旧附件，保留聊天记录。已开始上传的消息会先发完。",
                settings.SendCurrentOnly, (current, value) => current.GeminiSendCurrentOnly = value,
                "已保存，下次投递生效。");
            currentOnly.Margin = new Thickness(0, 12, 0, 0);
            modelCard.Children.Add(currentOnly);
            var repairTab = BuildModelSwitch("自动重建失去连接的 Gemini 标签",
                "启用自动重连后，仅处理本群当前 Bot 绑定的日常 Chrome 原页。先关闭已失去控制的空闲标签，再打开同一链接。正在生成、上传或核对本轮送达时保留原页。",
                settings.GeminiReplaceDetachedTab != false, (current, value) => current.GeminiReplaceDetachedTab = value,
                "已保存，下次连接生效。");
            repairTab.Margin = new Thickness(0, 12, 0, 0);
            modelCard.Children.Add(repairTab);
            coding.Children.Add(FollowPanel(modelCard));
            coding.Children.Add(BuildGroupUsageSettings(settings));
            coding.Children.Add(BuildWorkBuddySettings(settings));
            coding.Children.Add(FollowPanel(BuildModelSwitch("自动引导",
                "开启时，已绑定的 Codex 忙时接收当前回合引导，空闲时启动新回合。关闭后按原对话队列发送。",
                settings.AutoSteerCodex, (current, value) => current.CodexAutoSteer = value, "已保存，下次投递生效。")));
            coding.Children.Add(FollowPanel(BuildDefaultListeningSettings(settings)));
            coding.Children.Add(FollowPanel(BuildWebReconnectSetting(settings)));
            coding.Children.Add(FollowPanel(BuildWebReconnectSetting(settings, true)));
            coding.Children.Add(FollowPanel(BuildGeminiProcessLockSetting(settings.AutoReclaimGeminiProcessLock)));
            var tabs = SettingsNavigation();
            AddSettingsPage(tabs, "API Key", api);
            AddSettingsPage(tabs, "Coding Plan", coding);
            AddSettingsPage(tabs, "回复提醒", BuildGroupReplyAlertSettings(settings));
            var autoDl = AutoDlSettings.ForStore(_services.DataDirectory, _services.UsesDemoData);
            AddSettingsPage(tabs, "AutoDL", BuildAutoDlSettingsPage(autoDl));
            AddSettingsPage(tabs, "Gemini 工作规程", BuildGeminiWorkflowEditor(true));
            AddSettingsPage(tabs, "Gemini 后台控制", BuildGeminiDiagnosticsSetting());
            AddSettingsPage(tabs, "Playwright Extension", BuildPlaywrightExtensionSettings());
            AddSettingsPage(tabs, "WorkBuddy 工作流程", BuildWorkBuddyWorkflowEditor());
            AddSettingsPage(tabs, "WorkBuddy 接口", BuildWorkBuddyInterfaceSettings());
            AddSettingsPage(tabs, "Dot 唤醒", BuildDotSlackWakeSettings());
            AddSettingsPage(tabs, "智能体协作流程", BuildAgentWorkflowSettings());
            AddSettingsPage(tabs, "待处理事项", BuildPendingInboxSettings());
            tabs.SelectedIndex = 0;
            return tabs;
        }

        private UIElement BuildPlaywrightExtensionSettings()
        {
            var panel = new StackPanel();
            panel.Children.Add(FollowHeading("Playwright Extension"));
            panel.Children.Add(FollowText("日常 Chrome 的全局连接令牌。使用 Playwright 扩展的 Gemini、DeepSeek 对话共用这项设置，无需逐个任务更换。", "#475569"));
            panel.Children.Add(FollowText("在 Chrome 的 Playwright Extension → Manage clients 复制新令牌并粘贴到这里。令牌由 Windows 加密保存在本机，不显示已保存的明文。", "#475569"));
            var state = FollowText("", "#475569");
            panel.Children.Add(state);
            var credential = new PasswordBox { MaxLength = 320, Padding = new Thickness(6),
                Margin = new Thickness(0, 6, 0, 6) };
            AutomationProperties.SetName(credential, "Playwright 连接令牌");
            panel.Children.Add(credential);
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            var save = MakeActionButton("保存令牌", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            var clear = MakeActionButton("清除令牌", "#FFFFFF", "#334155", "#CBD5E1");
            clear.Margin = new Thickness(6, 0, 0, 0);
            actions.Children.Add(save);
            actions.Children.Add(clear);
            panel.Children.Add(actions);
            var status = FollowText("", "#475569");
            panel.Children.Add(status);
            Action refresh = () => {
                bool configured = !_services.UsesDemoData && GeminiDailyChromeCredential.IsConfigured;
                state.Text = _services.UsesDemoData ? "演示模式不读写正式令牌。" :
                    (configured ? "已保存令牌 · 尚不代表扩展已连接" : "未配置令牌");
                save.IsEnabled = !_services.UsesDemoData;
                clear.IsEnabled = configured;
            };
            refresh();
            save.Click += delegate {
                if (_services.UsesDemoData) return;
                try {
                    GeminiDailyChromeCredential.Save(credential.Password);
                    _services.GroupUsage.Invalidate(UsageProvider.Gemini);
                    _services.GroupUsage.Invalidate(UsageProvider.Gpt);
                    credential.Clear();
                    refresh();
                    status.Text = "已保存全局令牌。下次连接时生效。";
                }
                catch (InvalidDataException error) { status.Text = error.Message; }
                catch (Exception error) {
                    if (!(error is IOException || error is UnauthorizedAccessException || error is CryptographicException)) throw;
                    status.Text = "无法保存令牌，请检查 Windows 账户权限后重试。";
                }
            };
            clear.Click += delegate {
                if (_services.UsesDemoData || !GeminiDailyChromeCredential.IsConfigured) return;
                if (MessageBox.Show(Window.GetWindow(clear), "清除后，所有使用此令牌的对话都将需要重新授权。",
                    "清除全局令牌", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
                try {
                    GeminiDailyChromeCredential.Remove();
                    _services.GroupUsage.Invalidate(UsageProvider.Gemini);
                    _services.GroupUsage.Invalidate(UsageProvider.Gpt);
                    credential.Clear();
                    refresh();
                    status.Text = "已清除全局令牌。";
                }
                catch (Exception error) {
                    if (!(error is IOException || error is UnauthorizedAccessException)) throw;
                    status.Text = "无法清除令牌，请检查 Windows 账户权限后重试。";
                }
            };
            return FollowPanel(panel);
        }
        private UIElement BuildPendingInboxSettings()
        {
            var panel = new StackPanel();
            panel.Children.Add(FollowHeading("待办保留时间"));
            panel.Children.Add(FollowText("设定从事项创建算起的待办显示时间。默认 15 分钟；到期或手动移出不会删除历史、中止投递或标记送达。", "#475569"));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var value = new TextBox { Width = 92, Height = 28, Text = PendingInbox.ExpiryMinutes(_services.DataDirectory).ToString(System.Globalization.CultureInfo.InvariantCulture) };
            System.Windows.Automation.AutomationProperties.SetName(value, "待办保留分钟数");
            row.Children.Add(value);
            var save = MakeActionButton("保存分钟数", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            save.Margin = new Thickness(8, 0, 0, 0);
            row.Children.Add(save);
            panel.Children.Add(row);
            var status = FollowText("", "#475569");
            panel.Children.Add(status);
            save.Click += delegate {
                int minutes;
                if (!Int32.TryParse(value.Text.Trim(), out minutes) || minutes < 1 || minutes > 1440) {
                    status.Text = "请输入 1–1440 的分钟整数。"; return;
                }
                try {
                    PendingInbox.SetExpiryMinutes(_services.DataDirectory, minutes);
                    status.Text = "已保存。";
                    RefreshView();
                }
                catch (IOException error) { status.Text = error.Message; }
                catch (UnauthorizedAccessException error) { status.Text = error.Message; }
            };
            return FollowPanel(panel);
        }

        private Panel BuildDefaultListeningSettings(ModelSettings settings)
        {
            var panel = new StackPanel();
            panel.Children.Add(FollowHeading("全局监听默认值"));
            var codex = BuildModelSwitch("Codex 委托监听",
                "在绑定的 Gemini 原对话识别用户明确交给 Codex 的任务。",
                settings.DefaultCodexDelegationListening, (current, value) => current.CodexDelegationListening = value,
                "已保存。跟随全局的工作将采用新设置。");
            var research = BuildModelSwitch("允许 Gemini 研究委托",
                "在 Codex 委托监听已开启的工作中识别绑定 Gemini 提出的研究委托。每条委托仍需核对来源和授权。",
                settings.DefaultGeminiResearchDelegation, (current, value) => current.GeminiResearchDelegation = value,
                "已保存。跟随全局的工作将采用新设置。");
            var workBuddy = BuildModelSwitch("WorkBuddy 原对话监听",
                "归集绑定原对话的消息，并审核其他绑定对话中交给 WorkBuddy 的任务。关闭时保留历史，暂停新的自动审核与投递。手动发送仍会核对送达。",
                settings.DefaultWorkBuddyListening, (current, value) => current.WorkBuddyListening = value,
                "已保存。跟随全局的工作将采用新设置。");
            foreach (var entry in new[] { codex, research, workBuddy })
            {
                entry.Margin = new Thickness(0, 6, 0, 6);
                panel.Children.Add(entry);
            }
            panel.Children.Add(FollowText("「归集设置」中的单独选择优先于全局默认值。", "#475569"));
            var apply = MakeActionButton("让已有工作跟随全局", "#FFFFFF", "#1D4ED8", "#CBD5E1");
            apply.HorizontalAlignment = HorizontalAlignment.Left;
            apply.Margin = new Thickness(0, 6, 0, 0);
            var status = FollowCompact("", 11, "#475569");
            panel.Children.Add(apply);
            panel.Children.Add(status);
            apply.Click += async delegate {
                if (MessageBox.Show(Window.GetWindow(apply), "将把已有工作的三项监听选择恢复为跟随全局默认。原有对话和已归集消息会保留。",
                    "应用全局监听设置", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
                apply.IsEnabled = false;
                try
                {
                    var results = await Task.Run(() => {
                        int applied = 0, failed = 0;
                        foreach (var work in _services.Read(_services.Today).Work)
                        {
                            try
                            {
                                var chat = _services.Conversation;
                                var state = chat.GeminiFirstState(work.WorkId);
                                if (state.CodexDelegationListeningOverride.HasValue) chat.ConfigureGeminiSidecar(work.WorkId, null);
                                if (state.GeminiResearchDelegationOverride.HasValue) chat.ConfigureGeminiDelegation(work.WorkId, null);
                                if (chat.WorkBuddyListeningOverride(work.WorkId).HasValue) chat.SetWorkBuddyListening(work.WorkId, null);
                                applied++;
                            }
                            catch (Exception error)
                            {
                                if (!(error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
                                    error is InvalidOperationException || error is ArgumentException)) throw;
                                failed++;
                            }
                        }
                        return new { Applied = applied, Failed = failed };
                    });
                    status.Text = results.Applied + " 项工作跟随全局默认" +
                        (results.Failed == 0 ? "。" : "，" + results.Failed + " 项未能全部应用，请重试。");
                    status.Foreground = results.Failed == 0 ? Brushes.SeaGreen : Brushes.Firebrick;
                }
                catch (Exception error)
                {
                    if (!(error is IOException || error is InvalidDataException || error is UnauthorizedAccessException)) throw;
                    status.Text = "暂时无法读取工作记录，请重试。";
                    status.Foreground = Brushes.Firebrick;
                }
                finally { apply.IsEnabled = true; }
            };
            return panel;
        }

        private UIElement BuildWorkListeningSettings(string id)
        {
            var panel = new StackPanel();
            panel.Children.Add(FollowHeading("本工作监听"));
            var grid = NewModelGrid();
            panel.Children.Add(grid);
            var chat = _services.Conversation;
            var gemini = chat.GeminiFirstState(id);
            bool legacy = !gemini.Sidecar && !String.IsNullOrEmpty(gemini.MonitorThread);
            var codex = AddWorkListeningChoice(grid, "Codex 委托监听", gemini.CodexDelegationListeningOverride,
                value => chat.ConfigureGeminiSidecar(id, value));
            var research = AddWorkListeningChoice(grid, "允许 Gemini 研究委托", gemini.GeminiResearchDelegationOverride,
                value => chat.ConfigureGeminiDelegation(id, value));
            AddWorkListeningChoice(grid, "WorkBuddy 原对话监听", chat.WorkBuddyListeningOverride(id),
                value => chat.SetWorkBuddyListening(id, value));
            codex.IsEnabled = research.IsEnabled = !legacy;
            panel.Children.Add(FollowCompact(legacy ? "此工作使用独立 Gemini 监听。请在「Gemini 讨论监听」中管理。" :
                "跟随全局的工作使用「设置 → Coding Plan」中的默认值。Gemini 研究委托还需要开启 Codex 委托监听和两个专属对话绑定。", 11, "#475569"));
            var reviews = MakeActionButton("查看 WorkBuddy 委派审核", "#FFFFFF", "#1D4ED8", "#CBD5E1");
            reviews.HorizontalAlignment = HorizontalAlignment.Left;
            reviews.Margin = new Thickness(0, 5, 0, 4);
            reviews.Click += delegate { ShowWorkBuddyDispatch(id); };
            panel.Children.Add(reviews);
            return panel;
        }

        private void ShowWorkBuddyDispatch(string id)
        {
            var panel = new StackPanel();
            var refresh = MakeActionButton("刷新审核状态", "#FFFFFF", "#1D4ED8", "#CBD5E1");
            refresh.HorizontalAlignment = HorizontalAlignment.Left;
            var overview = FollowCompact("正在读取本工作记录…", 12, "#475569");
            var results = new StackPanel();
            panel.Children.Add(refresh);
            panel.Children.Add(overview);
            panel.Children.Add(results);
            Action reload = null;
            reload = async delegate {
                if (!refresh.IsEnabled) return;
                refresh.IsEnabled = false;
                try
                {
                    var state = await Task.Run(() => _services.Conversation.ReadWorkBuddyDispatchStatus(id));
                    overview.Text = (!state.Enabled ? "监听已暂停" : state.Bound ? "监听已开启" : "等待绑定 WorkBuddy") +
                        "  ·  待审核 " + state.PendingReview + "  ·  待原生送达 " + state.PendingDelivery + "  ·  需核对 " + state.RequiresReview;
                    results.Children.Clear();
                    foreach (var row in state.Reviews)
                        results.Children.Add(BuildWorkBuddyDispatchCard(row, delegate {
                            try { _services.Conversation.RetryWorkBuddyDispatch(id, row.SourceId); reload(); }
                            catch (Exception error) { overview.Text = error.Message; }
                        }));
                    if (state.Reviews.Length == 0) results.Children.Add(MakeEmptyTip("该工作暂无新的 WorkBuddy 委派审核。"));
                }
                catch (Exception error) { overview.Text = "暂时无法读取委派审核。"; Program.LogRuntimeFailure(error); }
                finally { refresh.IsEnabled = true; }
            };
            refresh.Click += delegate { reload(); };
            reload();
            ShowFollowDetail("WorkBuddy 委派审核", panel);
        }

        internal static Border BuildWorkBuddyDispatchCard(WorkBuddyDispatchRowStatus row, Action retryReview)
        {
            var card = new StackPanel();
            bool checkDelivery = row.SendEvidence != null && row.DisplayStage == "需要核对";
            var stage = row.HasNativeQuestionId ? row.DisplayStage + " · " + row.DeliveryState : row.DisplayStage;
            card.Children.Add(FollowSubheading(row.SourceAuthor + " · " + stage));
            if (row.SendEvidence != null)
            {
                var evidence = FollowText(row.SendEvidence, checkDelivery ? "#92400E" : "#475569");
                evidence.FontSize = 12;
                card.Children.Add(evidence);
            }
            if (checkDelivery) card.Children.Add(FollowText("先核对 WorkBuddy 原对话的接收记录。", "#92400E"));
            if (row.FastPath) card.Children.Add(FollowCompact("明确前缀直接登记", 11, "#475569"));
            else if (row.Flag == true) card.Children.Add(FollowCompact("审核通过", 11, "#475569"));
            if (!String.IsNullOrWhiteSpace(row.Task)) card.Children.Add(FollowText(row.Task));
            if (!String.IsNullOrWhiteSpace(row.Reason ?? row.DeliveryReceipt))
                card.Children.Add(FollowText(row.Reason ?? row.DeliveryReceipt, "#475569"));
            if (row.RetryAt != null)
                card.Children.Add(FollowCompact("下次核对 " + FormatConversationClock(row.RetryAt, false), 11, "#475569"));
            if (row.CanRetryReview)
            {
                var retry = MakeActionButton("重试这条审核", "#FFFFFF", "#1D4ED8", "#CBD5E1");
                retry.HorizontalAlignment = HorizontalAlignment.Left;
                retry.Click += delegate { retryReview(); };
                card.Children.Add(retry);
            }
            return FollowPanel(card);
        }

        private ComboBox AddWorkListeningChoice(Grid grid, string label, bool? value, Action<bool?> save)
        {
            string[] choices = { "跟随全局默认", "开启", "关闭" };
            int saved = value == true ? 1 : value == false ? 2 : 0;
            var picker = ModelChoice(grid, label, choices, choices[saved]);
            picker.SelectionChanged += delegate {
                int selected = picker.SelectedIndex;
                if (selected < 0 || selected == saved) return;
                try
                {
                    save(selected == 0 ? (bool?)null : selected == 1);
                    saved = selected;
                    ShowBanner(label + "已保存。", false);
                }
                catch (Exception error)
                {
                    if (!(error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
                        error is InvalidOperationException || error is ArgumentException)) throw;
                    picker.SelectedIndex = saved;
                    ShowBanner(error.Message, true);
                }
            };
            return picker;
        }

        private UIElement BuildWorkBuddySettings(ModelSettings settings)
        {
            var body = new StackPanel();
            body.Children.Add(FollowHeading("WorkBuddy 投递"));
            var grid = NewModelGrid();
            body.Children.Add(grid);
            var models = new[] { "Hy4 Flash", "Hy4", "Hy4 Flash 免费版" };
            var permissions = new[] { "允许完全访问", "默认权限" };
            var model = ModelChoice(grid, "WorkBuddy 模型", models, models[Array.IndexOf(ModelSettings.WorkBuddyModels, settings.WorkBuddyModel)]);
            var permission = ModelChoice(grid, "WorkBuddy 权限", permissions,
                permissions[Array.IndexOf(ModelSettings.WorkBuddyPermissions, settings.WorkBuddyPermission)]);
            var status = FollowCompact("", 11, "#475569");
            body.Children.Add(status);
            bool restoring = false;
            SelectionChangedEventHandler save = delegate {
                if (restoring || model.SelectedIndex < 0 || permission.SelectedIndex < 0) return;
                try
                {
                    settings = ModelSettings.Update(_services.DataDirectory, current => {
                        current.WorkBuddyModel = ModelSettings.WorkBuddyModels[model.SelectedIndex];
                        current.WorkBuddyPermission = ModelSettings.WorkBuddyPermissions[permission.SelectedIndex];
                    });
                    status.Text = "已保存，下次投递生效。";
                }
                catch (Exception error)
                {
                    if (!(error is IOException || error is UnauthorizedAccessException || error is ArgumentException ||
                        error is InvalidOperationException)) throw;
                    restoring = true;
                    model.SelectedIndex = Array.IndexOf(ModelSettings.WorkBuddyModels, settings.WorkBuddyModel);
                    permission.SelectedIndex = Array.IndexOf(ModelSettings.WorkBuddyPermissions, settings.WorkBuddyPermission);
                    restoring = false;
                    status.Text = "设置未保存，请重试。";
                }
            };
            model.SelectionChanged += save;
            permission.SelectionChanged += save;
            return FollowPanel(body);
        }

        private UIElement BuildWorkBuddyInterfaceSettings()
        {
            var body = new StackPanel();
            body.Children.Add(FollowHeading("WorkBuddy 运行时接口"));
            body.Children.Add(FollowText("截图交接接口：定时调用显式提供本轮去重键与 Gemini 发送说明时，WorkBuddy 只确认收到，工作台负责登记上传。未提供时不改原投递方式。"));
            body.Children.Add(FollowText("核验使用原请求编号与 Gemini 批次号。上传已登记、原对话收到截图、Gemini 回复已回显是不同状态。"));
            body.Children.Add(FollowText("接口实现、凭据来源、兜底策略与最近一次预检均在此白盒展示。令牌值永不显示，只显示脱敏指纹。"));
            var grid = NewModelGrid();
            body.Children.Add(grid);
            var source = ModelChoice(grid, "凭据接口", WorkBuddyRuntimeSettings.AuthSources, WorkBuddyRuntimeSettings.AuthSources[0]);
            var transport = ModelChoice(grid, "传输接口", WorkBuddyRuntimeSettings.TransportModes, WorkBuddyRuntimeSettings.TransportModes[0]);
            var fallback = ModelChoice(grid, "兜底接口", WorkBuddyRuntimeSettings.FallbackModes, WorkBuddyRuntimeSettings.FallbackModes[0]);
            string defaultProfile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".workbuddy");
            var authFile = SettingText(grid, "本机登录态文件", WorkBuddyRuntimeSettings.DefaultAuthFile);
            var tokenVar = SettingText(grid, "令牌环境变量", "CODEBUDDY_AUTH_TOKEN");
            var profile = SettingText(grid, "CLI 配置目录", defaultProfile);
            var valid = SettingText(grid, "预检有效分钟", "15");
            var retry = SettingText(grid, "预检重试分钟", "2");
            var queueWindow = SettingText(grid, "未发过期分钟", "");
            var quotaReview = SettingText(grid, "额度复查分钟", "");
            var fallbackWait = SettingText(grid, "切换无进展秒数", "");
            var paidFlash = new CheckBox { Content = "Hy4 Flash 免费额度不足或过载时，自动切换至 Hy4 Flash 积分版",
                Margin = new Thickness(0,10,0,6) };
            body.Children.Add(paidFlash);
            body.Children.Add(FollowText("自动切换会消耗积分。免费额度恢复后优先使用免费版。未发消息从登记起最多排队 15 分钟，过期后保留原帖。未给出重置时间时，按复查间隔核对。", "#475569"));

            var current = WorkBuddyRuntimeSettings.Read(_services.DataDirectory);
            source.SelectedItem = current.AuthSource ?? WorkBuddyRuntimeSettings.AuthLocalFile;
            transport.SelectedItem = current.EffectiveTransport;
            fallback.SelectedItem = current.EffectiveFallback;
            authFile.Text = current.EffectiveAuthFile;
            tokenVar.Text = current.EffectiveTokenVariable;
            profile.Text = current.EffectiveProfile;
            valid.Text = current.ValidMinutes.ToString();
            retry.Text = current.RetryMinutes.ToString();
            queueWindow.Text = current.QueueMinutes.ToString();
            quotaReview.Text = current.QuotaMinutes.ToString();
            fallbackWait.Text = current.FallbackSeconds.ToString();
            paidFlash.IsChecked = current.AllowPaidFlashFallback;

            var status = FollowCompact("", 11, "#475569");
            var details = new StackPanel();
            body.Children.Add(details);
            body.Children.Add(status);
            var refresh = MakeActionButton("刷新接口状态", "#FFFFFF", "#1D4ED8", "#CBD5E1");
            refresh.HorizontalAlignment = HorizontalAlignment.Left;
            refresh.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(refresh);
            var save = MakeActionButton("保存接口设置", "#FFFFFF", "#334155", "#CBD5E1");
            save.HorizontalAlignment = HorizontalAlignment.Left;
            save.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(save);

            Action render = () => {
                details.Children.Clear();
                var snapshot = WorkBuddyRuntime.Describe(_services.DataDirectory);
                details.Children.Add(FollowCompact(JsonCompact(snapshot), 11, "#475569"));
                status.Text = "接口状态已刷新，令牌仅以指纹显示。";
            };
            refresh.Click += delegate { render(); };
            save.Click += delegate {
                int validMinutes, retryMinutes, expiryMinutes, quotaMinutes, idleSeconds;
                if (!Int32.TryParse(valid.Text, out validMinutes) || !Int32.TryParse(retry.Text, out retryMinutes) ||
                    !Int32.TryParse(queueWindow.Text, out expiryMinutes) || !Int32.TryParse(quotaReview.Text, out quotaMinutes) ||
                    !Int32.TryParse(fallbackWait.Text, out idleSeconds))
                {
                    status.Text = "时间参数必须是整数，设置未保存。";
                    status.Foreground = Brushes.Firebrick;
                    return;
                }
                string variable = tokenVar.Text.Trim();
                if (!WorkBuddyRuntime.IsValidTokenVariable(variable))
                {
                    status.Text = "令牌变量名无效或占用系统保留变量，设置未保存。";
                    status.Foreground = Brushes.Firebrick;
                    return;
                }
                if (String.IsNullOrWhiteSpace(authFile.Text) || String.IsNullOrWhiteSpace(profile.Text))
                {
                    status.Text = "登录态文件与 CLI 配置目录不能为空，设置未保存。";
                    status.Foreground = Brushes.Firebrick;
                    return;
                }
                try
                {
                    WorkBuddyRuntimeSettings.Update(_services.DataDirectory, currentSettings => {
                        currentSettings.AuthSource = (string)source.SelectedItem;
                        currentSettings.TransportMode = (string)transport.SelectedItem;
                        currentSettings.FallbackMode = (string)fallback.SelectedItem;
                        currentSettings.AuthFilePath = authFile.Text.Trim();
                        currentSettings.AuthTokenVariable = variable;
                        currentSettings.CliProfile = profile.Text.Trim();
                        currentSettings.ProbeValidMinutes = validMinutes;
                        currentSettings.ProbeRetryMinutes = retryMinutes;
                        currentSettings.QueueExpiryMinutes = expiryMinutes;
                        currentSettings.QuotaReviewMinutes = quotaMinutes;
                        currentSettings.FallbackIdleSeconds = idleSeconds;
                        currentSettings.AllowPaidFlashFallback = paidFlash.IsChecked == true;
                    });
                    WorkBuddyRuntime.Record(_services.DataDirectory, "interfaces_ui_set", "WorkBuddy 接口设置已保存");
                    status.Text = "已保存，下一次投递生效。";
                    status.Foreground = Brushes.SeaGreen;
                    render();
                }
                catch (Exception error)
                {
                    if (!(error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
                        error is ArgumentException || error is InvalidOperationException)) throw;
                    status.Text = "设置未保存：" + error.Message;
                    status.Foreground = Brushes.Firebrick;
                }
            };
            render();
            return FollowPanel(body);
        }

        private static TextBox SettingText(Grid grid, string label, string value)
        {
            int row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var caption = FollowText(label);
            caption.VerticalAlignment = VerticalAlignment.Center;
            var input = new TextBox { Text = value, Height = 29, Margin = new Thickness(0, 3, 0, 3) };
            AutomationProperties.SetName(input, label);
            Grid.SetRow(caption, row);
            Grid.SetRow(input, row);
            Grid.SetColumn(input, 1);
            grid.Children.Add(caption);
            grid.Children.Add(input);
            return input;
        }

        private static string JsonCompact(object value)
        {
            if (value == null) return "";
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
            return serializer.Serialize(value);
        }

        private static TabControl SettingsNavigation()
        {
            var tabs = new TabControl { TabStripPlacement = Dock.Left, Background = Brushes.White,
                BorderBrush = CreateBrush("#D9E3F0"), BorderThickness = new Thickness(1), Padding = new Thickness(7) };
            var style = new Style(typeof(TabItem));
            var frame = new FrameworkElementFactory(typeof(Border), "Frame");
            frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            frame.SetValue(Border.PaddingProperty, new Thickness(11, 7, 10, 7));
            frame.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            frame.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
            frame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            var title = new FrameworkElementFactory(typeof(ContentPresenter));
            title.SetValue(ContentPresenter.ContentSourceProperty, "Header");
            frame.AppendChild(title);
            var template = new ControlTemplate(typeof(TabItem)) { VisualTree = frame };
            var active = new Trigger { Property = TabItem.IsSelectedProperty, Value = true };
            active.Setters.Add(new Setter(Border.BackgroundProperty, CreateBrush("#DBEAFE"), "Frame"));
            active.Setters.Add(new Setter(Border.BorderBrushProperty, CreateBrush("#93C5FD"), "Frame"));
            template.Triggers.Add(active);
            var focused = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
            focused.Setters.Add(new Setter(Border.BorderBrushProperty, CreateBrush("#2563EB"), "Frame"));
            template.Triggers.Add(focused);
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            style.Setters.Add(new Setter(FrameworkElement.WidthProperty, 137.0));
            style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 9, 5)));
            tabs.ItemContainerStyle = style;
            return tabs;
        }

        private static TabItem AddSettingsPage(TabControl tabs, string title, UIElement content, string provider = null)
        {
            var page = new TabItem { Header = provider == null ? (object)title : ProviderLabel(provider, title),
                Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
            AutomationProperties.SetName(page, title);
            tabs.Items.Add(page);
            return page;
        }

        private UIElement BuildAutoDlSettingsPage(AutoDlSettings settings)
        {
            var section = new StackPanel { Margin = new Thickness(12) };
            var description = FollowText("各工作绑定的 Codex 共用。每次连接读取当前指令、身份文件和密码。", "#475569");
            description.Margin = new Thickness(0, 0, 0, 9);
            section.Children.Add(description);
            var body = new StackPanel();
            section.Children.Add(FollowPanel(body));
            body.Children.Add(FollowHeading("AutoDL"));
            var status = FollowCompact("", 11, "#475569");
            status.Margin = new Thickness(0, 4, 0, 8);
            body.Children.Add(status);
            Func<StackPanel, WrapPanel> addRow = value => {
                var row = new DockPanel { Margin = new Thickness(0, 1, 0, 8) };
                var rowActions = new WrapPanel { VerticalAlignment = VerticalAlignment.Top };
                DockPanel.SetDock(rowActions, Dock.Right);
                row.Children.Add(rowActions);
                row.Children.Add(value);
                body.Children.Add(row);
                return rowActions;
            };
            var command = new TextBox { IsReadOnly = true, FontFamily = new FontFamily("Consolas"),
                TextWrapping = TextWrapping.Wrap, Padding = new Thickness(6), MaxLength = 340 };
            AutomationProperties.SetName(command, "AutoDL SSH 登录指令");
            var commandBody = new StackPanel();
            commandBody.Children.Add(command);
            var commandActions = addRow(commandBody);
            var copyCommand = AddSettingsIcon(commandActions, "复制 SSH 指令", CopyIcon);
            var editCommand = AddSettingsIcon(commandActions, "修改 SSH 指令", PencilIcon);
            var commandEditor = new WrapPanel { Margin = new Thickness(0, 5, 0, 0), Visibility = Visibility.Collapsed };
            commandBody.Children.Add(commandEditor);
            var saveCommand = MakeActionButton("保存 SSH 指令", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            saveCommand.Margin = new Thickness(0, 0, 6, 0);
            commandEditor.Children.Add(saveCommand);
            var cancelCommand = MakeActionButton("取消", "#FFFFFF", "#475569", "#CBD5E1");
            commandEditor.Children.Add(cancelCommand);
            var identityHeading = FollowCompact("SSH 身份文件（私钥路径）", 11, "#475569");
            body.Children.Add(identityHeading);
            var identity = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(6) };
            AutomationProperties.SetName(identity, "AutoDL SSH 私钥路径");
            var identityBody = new StackPanel();
            identityBody.Children.Add(identity);
            var identityActions = addRow(identityBody);
            var copyIdentity = AddSettingsIcon(identityActions, "复制 SSH 私钥路径", CopyIcon);
            var editIdentity = AddSettingsIcon(identityActions, "编辑 SSH 私钥路径", PencilIcon);
            var identityEditor = new WrapPanel { Margin = new Thickness(0, 5, 0, 0), Visibility = Visibility.Collapsed };
            identityBody.Children.Add(identityEditor);
            var browseIdentity = MakeActionButton("选择私钥文件", "#FFFFFF", "#475569", "#CBD5E1");
            var saveIdentity = MakeActionButton("保存私钥路径", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            var cancelIdentity = MakeActionButton("取消", "#FFFFFF", "#475569", "#CBD5E1");
            foreach (var button in new[] { browseIdentity, saveIdentity, cancelIdentity })
            {
                button.Margin = new Thickness(0, 0, 6, 0);
                identityEditor.Children.Add(button);
            }
            var trust = FollowText("主机身份 · 严格校验 OpenSSH 信任记录，AutoDL 换实例时可复用已核验的主机指纹。", "#475569");
            trust.Margin = new Thickness(0, 0, 0, 6);
            body.Children.Add(trust);
            var passwordHeading = FollowCompact("SSH 密码（回退）", 11, "#475569");
            passwordHeading.Margin = new Thickness(0, 5, 0, 8);
            body.Children.Add(passwordHeading);
            var password = FollowText("");
            password.FontFamily = new FontFamily("Consolas");
            AutomationProperties.SetName(password, "AutoDL SSH 密码状态");
            var passwordValue = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            passwordValue.Children.Add(password);
            var actions = addRow(passwordValue);
            var show = AddSettingsIcon(actions, "查看密码", HiddenEyeIcon);
            var copyPassword = AddSettingsIcon(actions, "复制密码", CopyIcon);
            var edit = AddSettingsIcon(actions, "修改密码", PencilIcon);
            var input = new PasswordBox { Visibility = Visibility.Collapsed, MaxLength = 256,
                Padding = new Thickness(7), Margin = new Thickness(0, 6, 0, 5) };
            AutomationProperties.SetName(input, "AutoDL 新密码");
            body.Children.Add(input);
            var editor = new WrapPanel { Visibility = Visibility.Collapsed };
            body.Children.Add(editor);
            var save = MakeActionButton("保存密码", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            save.Margin = new Thickness(0, 0, 6, 0);
            editor.Children.Add(save);
            var cancel = MakeActionButton("取消", "#FFFFFF", "#475569", "#CBD5E1");
            editor.Children.Add(cancel);
            var note = FollowText("", "#475569");
            note.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(note);
            var copyFeedback = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            Action resetCopy = delegate {
                copyFeedback.Stop();
                SetApiKeyIcon(copyCommand, CopyIcon);
                SetApiKeyIcon(copyIdentity, CopyIcon);
                SetApiKeyIcon(copyPassword, CopyIcon);
            };
            Action<Button> showCopied = button => {
                resetCopy();
                SetApiKeyIcon(button, CopiedIcon);
                copyFeedback.Start();
            };
            copyFeedback.Tick += delegate { resetCopy(); };

            string current = null, editingInstance = null;
            string identityPath = null, editingIdentityFor = null;
            DateTime identityVersion = DateTime.MinValue;
            Action closeIdentityEditor = delegate {
                editingIdentityFor = null;
                identity.IsReadOnly = true;
                identityEditor.Visibility = Visibility.Collapsed;
                identityActions.Visibility = Visibility.Visible;
            };
            bool editingCommand = false;
            bool revealed = false;
            Action closeCommandEditor = delegate {
                editingCommand = false;
                command.IsReadOnly = true;
                commandEditor.Visibility = Visibility.Collapsed;
                commandActions.Visibility = Visibility.Visible;
            };
            Action stopEdit = delegate {
                input.Password = "";
                input.Visibility = editor.Visibility = Visibility.Collapsed;
                actions.Visibility = Visibility.Visible;
                editingInstance = null;
            };
            Action<string> refresh = message => {
                note.Text = message ?? "";
                string next = null;
                string source = "未配置";
                try { next = settings.ReadCommand(out source); }
                catch (Exception error)
                {
                    if (!IsApiKeyStorageError(error)) throw;
                    note.Text = "无法读取本机 AutoDL 实例配置。";
                }
                if (next != current)
                {
                    revealed = false;
                    if (editingInstance != null || editingCommand || editingIdentityFor != null)
                    {
                        stopEdit();
                        closeCommandEditor();
                        closeIdentityEditor();
                        note.Text = "实例已切换，请按当前实例重新编辑。";
                    }
                    current = next;
                }
                status.Text = "SSH 登录指令 · " + (current == null ? "未配置" : source);
                if (!editingCommand) command.Text = current ?? "未设置 SSH 指令";
                copyCommand.IsEnabled = edit.IsEnabled = current != null;
                identityPath = null;
                try { if (!_services.UsesDemoData) identityPath = settings.IdentityFileFor(current); }
                catch (Exception error) { if (!IsApiKeyStorageError(error)) throw; }
                copyIdentity.IsEnabled = identityPath != null;
                editIdentity.IsEnabled = !_services.UsesDemoData && current != null;
                if (editingIdentityFor == null) identity.Text = identityPath ?? "未配置可用的私钥文件";
                string stored = null;
                try { stored = settings.ReadPassword(current); }
                catch (Exception error)
                {
                    if (!IsApiKeyStorageError(error)) throw;
                    note.Text = "已保存的密码无法读取，可重新设置。";
                }
                show.IsEnabled = copyPassword.IsEnabled = stored != null;
                bool showing = revealed && stored != null;
                SetApiKeyIcon(show, showing ? EyeIcon : HiddenEyeIcon);
                SetSettingsActionName(show, showing ? "隐藏密码" : "查看密码");
                password.Text = stored == null ? "当前实例未保存密码" : revealed ? stored : "••••••••";
            };
            copyIdentity.Click += async delegate {
                refresh(null);
                if (identityPath == null) return;
                if (await QueueConversationClipboardWrite(identityPath))
                {
                    if (section.IsVisible) showCopied(copyIdentity);
                    note.Text = "已复制私钥文件路径。";
                }
                else note.Text = "剪贴板正在使用，请稍后重试。";
            };
            editIdentity.Click += delegate {
                closeCommandEditor();
                stopEdit();
                revealed = false;
                refresh(null);
                if (!editIdentity.IsEnabled) return;
                identityVersion = settings.InstanceUpdatedAt;
                editingIdentityFor = current;
                identity.Text = identityPath ?? "";
                identity.IsReadOnly = false;
                identityEditor.Visibility = Visibility.Visible;
                identityActions.Visibility = Visibility.Collapsed;
                identity.Focus();
                identity.SelectAll();
            };
            browseIdentity.Click += delegate {
                var picker = new Microsoft.Win32.OpenFileDialog { Title = "选择本机 SSH 私钥文件",
                    Filter = "所有文件|*.*", CheckFileExists = true, Multiselect = false };
                if (picker.ShowDialog() == true && editingIdentityFor != null) identity.Text = picker.FileName;
            };
            cancelIdentity.Click += delegate { closeIdentityEditor(); refresh(null); };
            saveIdentity.Click += delegate {
                if (editingIdentityFor == null) return;
                try
                {
                    settings.SaveIdentityFile(editingIdentityFor, identityVersion, identity.Text);
                    closeIdentityEditor();
                    refresh("SSH 私钥路径已保存，下次连接生效。");
                }
                catch (InvalidDataException error) { note.Text = error.Message; }
                catch (Exception error) { if (!IsApiKeyStorageError(error)) throw; note.Text = "无法保存 SSH 私钥路径，请重试。"; }
            };
            copyCommand.Click += async delegate {
                refresh(null);
                if (current == null) return;
                if (await QueueConversationClipboardWrite(current))
                {
                    if (section.IsVisible) showCopied(copyCommand);
                    note.Text = "已复制 SSH 指令。";
                }
                else note.Text = "剪贴板正在使用，请稍后重试。";
            };
            editCommand.Click += delegate {
                closeIdentityEditor();
                stopEdit();
                revealed = false;
                refresh(null);
                editingCommand = true;
                command.Text = current ?? "";
                command.IsReadOnly = false;
                commandEditor.Visibility = Visibility.Visible;
                commandActions.Visibility = Visibility.Collapsed;
                command.Focus();
                command.SelectAll();
            };
            cancelCommand.Click += delegate { closeCommandEditor(); refresh(null); };
            saveCommand.Click += delegate {
                try
                {
                    settings.SaveCommand(current, command.Text);
                    closeCommandEditor();
                    refresh("SSH 指令已保存。");
                }
                catch (InvalidDataException error) { refresh(error.Message); }
                catch (Exception error) { if (!IsApiKeyStorageError(error)) throw; refresh("无法保存 SSH 指令，请重试。"); }
            };
            show.Click += delegate { refresh(null); revealed = show.IsEnabled && !revealed; refresh(null); };
            copyPassword.Click += delegate {
                revealed = false;
                refresh(null);
                if (!copyPassword.IsEnabled) return;
                try
                {
                    string stored = settings.ReadPassword(current);
                    if (stored != null)
                    {
                        CopySettingsSecret(stored);
                        showCopied(copyPassword);
                        note.Text = "已复制密码。";
                    }
                }
                catch (ExternalException) { note.Text = "剪贴板暂不可用，请重试。"; }
                catch (Exception error) { if (!IsApiKeyStorageError(error)) throw; refresh(null); }
            };
            edit.Click += delegate {
                closeIdentityEditor();
                closeCommandEditor();
                revealed = false;
                refresh(null);
                if (current == null) return;
                editingInstance = current;
                input.Visibility = editor.Visibility = Visibility.Visible;
                actions.Visibility = Visibility.Collapsed;
                input.Focus();
            };
            cancel.Click += delegate { stopEdit(); };
            save.Click += delegate {
                if (editingInstance == null) return;
                try
                {
                    settings.SavePassword(editingInstance, input.Password);
                    stopEdit();
                    refresh("密码已保存。");
                }
                catch (InvalidDataException error) { refresh(error.Message); }
                catch (Exception error) { if (!IsApiKeyStorageError(error)) throw; refresh("无法保存密码，请重试。"); }
            };
            var updated = DateTime.MinValue;
            Func<DateTime> readTimestamp = delegate {
                try { return settings.InstanceUpdatedAt; }
                catch (Exception error)
                {
                    if (!IsApiKeyStorageError(error)) throw;
                    return DateTime.MinValue;
                }
            };
            var watch = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
            watch.Tick += delegate {
                var timestamp = readTimestamp();
                if (timestamp == updated) return;
                updated = timestamp;
                refresh(null);
            };
            Action stopWatching = delegate {
                watch.Stop();
                resetCopy();
                revealed = false;
                closeCommandEditor();
                closeIdentityEditor();
                stopEdit();
                password.Text = "";
            };
            section.IsVisibleChanged += delegate {
                if (!section.IsVisible) { stopWatching(); return; }
                updated = readTimestamp();
                refresh(null);
                watch.Start();
            };
            section.Unloaded += delegate { stopWatching(); };
            refresh(null);
            return section;
        }

        private UIElement BuildWebReconnectSetting(ModelSettings settings, bool deepSeek = false)
        {
            string details = deepSeek
                ? "确认未点击时，等待日常 Chrome 恢复后按上限重试。可能已点击时只核对绑定原页和附件回执，不重发；页面草稿有变更时不会覆盖。"
                : "持续无进展或原页明确报错时核对绑定原对话。恢复前检查原生回执、草稿和生成状态。保留已点击待核对的消息。";
            var panel = BuildModelSwitch(deepSeek ? "DeepSeek 自动重连与重试" : "Gemini 自动重连", details, deepSeek ? settings.AutoReconnectDeepSeek : settings.AutoReconnectGemini,
                (current, value) => { if (deepSeek) current.DeepSeekAutoReconnect = value; else current.GeminiAutoReconnect = value; });
            var grid = NewModelGrid();
            grid.Margin = new Thickness(0, 6, 0, 0);
            var limits = Enumerable.Range(1, 8).Select(value => value.ToString()).ToArray();
            var intervals = Enumerable.Range(ModelSettings.GeminiMinReconnectIntervalMinutes, 11 - ModelSettings.GeminiMinReconnectIntervalMinutes).Select(value => value.ToString()).ToArray();
            var limit = ModelChoice(grid, "每轮自动重连上限（次）", limits, (deepSeek ? settings.DeepSeekRecoveryLimit : settings.GeminiRecoveryLimit).ToString());
            var interval = ModelChoice(grid, "无进展检查与重连间隔（分钟）", intervals, (deepSeek ? settings.DeepSeekRecoveryInterval : settings.GeminiRecoveryInterval).ToString());
            panel.Children.Add(grid);
            var status = FollowCompact("", 11, "#475569");
            panel.Children.Add(status);
            bool restoring = false;
            SelectionChangedEventHandler save = (sender, args) => {
                if (restoring || limit.SelectedItem == null || interval.SelectedItem == null) return;
                try
                {
                    settings = ModelSettings.Update(_services.DataDirectory, current => {
                        if (deepSeek)
                        {
                            if (ReferenceEquals(sender, limit)) current.DeepSeekRecoveryAttempts = limit.SelectedIndex + 1;
                            else current.DeepSeekRecoveryDelayMinutes = interval.SelectedIndex + ModelSettings.GeminiMinReconnectIntervalMinutes;
                        }
                        else if (ReferenceEquals(sender, limit)) current.GeminiRecoveryAttempts = limit.SelectedIndex + 1;
                        else current.GeminiRecoveryDelayMinutes = interval.SelectedIndex + ModelSettings.GeminiMinReconnectIntervalMinutes;
                    });
                    status.Foreground = Brushes.SeaGreen;
                    status.Text = "已保存，下次核对生效。";
                }
                catch (Exception error)
                {
                    if (!(error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
                        error is ArgumentException || error is InvalidOperationException)) throw;
                    status.Foreground = Brushes.Firebrick;
                    status.Text = "未能保存重连设置。";
                }
                restoring = true;
                limit.SelectedIndex = (deepSeek ? settings.DeepSeekRecoveryLimit : settings.GeminiRecoveryLimit) - 1;
                interval.SelectedIndex = (deepSeek ? settings.DeepSeekRecoveryInterval : settings.GeminiRecoveryInterval) - ModelSettings.GeminiMinReconnectIntervalMinutes;
                restoring = false;
            };
            limit.SelectionChanged += save;
            interval.SelectionChanged += save;
            return panel;
        }

        private Panel BuildModelSwitch(string name, string details, bool enabled, Action<ModelSettings, bool> change,
            string savedMessage = null)
        {
            var section = new StackPanel();
            var row = new DockPanel();
            var toggle = new ToggleButton { IsChecked = enabled, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0), ToolTip = details };
            var style = TryFindResource("WorkbenchSwitch") as Style;
            if (style != null) toggle.Style = style;
            AutomationProperties.SetName(toggle, name);
            AutomationProperties.SetHelpText(toggle, details);
            DockPanel.SetDock(toggle, Dock.Right);
            row.Children.Add(toggle);
            var label = FollowText(name);
            label.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(label);
            section.Children.Add(row);
            var detailsText = FollowText(details, "#475569");
            var help = new Expander { Header = "查看规则", Content = detailsText,
                Margin = new Thickness(0, 4, 0, 0) };
            section.Children.Add(help);
            var status = FollowCompact("", 11, "#B91C1C");
            status.Visibility = Visibility.Collapsed;
            section.Children.Add(status);
            Action updateDisplay = delegate {
                if (style == null) toggle.Content = enabled ? "开启" : "关闭";
            };
            updateDisplay();
            toggle.Click += delegate {
                try
                {
                    bool value = toggle.IsChecked == true;
                    ModelSettings.Update(_services.DataDirectory, current => change(current, value));
                    enabled = value;
                    updateDisplay();
                    status.Text = savedMessage ?? "";
                    status.Foreground = Brushes.SeaGreen;
                    status.Visibility = savedMessage == null ? Visibility.Collapsed : Visibility.Visible;
                }
                catch (Exception error)
                {
                    if (!(error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
                        error is InvalidOperationException || error is ArgumentException)) throw;
                    toggle.IsChecked = enabled;
                    status.Text = "未能保存设置。";
                    status.Foreground = Brushes.Firebrick;
                    status.Visibility = Visibility.Visible;
                }
            };
            return section;
        }

        private UIElement BuildGeminiProcessLockSetting(bool enabled)
        {
            var section = BuildModelSwitch("Gemini 进程锁自动回收",
                "确认持有进程退出后，等待 " + GeminiTabLease.ProcessReclaimDelaySeconds + " 秒再回收锁。", enabled,
                (settings, value) => settings.GeminiAutoReclaimProcessLock = value);
            var diagnostic = new StackPanel { Margin = new Thickness(7, 6, 7, 6) };
            diagnostic.Children.Add(FollowCompact("诊断目标工作", 12, "#334155"));
            var work = new ComboBox { Margin = new Thickness(0, 4, 0, 6), Height = 29, DisplayMemberPath = "Title" };
            AutomationProperties.SetName(work, "选择要查看进程锁的工作");
            var status = FollowText("", "#475569");
            AutomationProperties.SetName(status, "Gemini 进程锁状态");
            var refresh = MakeActionButton("刷新状态", "#FFFFFF", "#334155", "#CBD5E1");
            var reclaim = MakeActionButton("回收失效锁", "#FFFBEB", "#92400E", "#FDE68A");
            reclaim.Margin = new Thickness(6, 0, 0, 0);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 5, 0, 0) };
            buttons.Children.Add(refresh);
            buttons.Children.Add(reclaim);
            diagnostic.Children.Add(work);
            diagnostic.Children.Add(status);
            diagnostic.Children.Add(buttons);
            var inspect = new Expander { Header = "连接诊断", Content = diagnostic, Margin = new Thickness(0, 6, 0, 0) };
            section.Children.Add(inspect);

            bool updating = false;
            Func<bool, Task> update = async remove => {
                if (updating) return;
                updating = true;
                work.IsEnabled = refresh.IsEnabled = reclaim.IsEnabled = false;
                try
                {
                    if (work.ItemsSource == null)
                    {
                        var choices = await Task.Run(() => _services.Coordination.ReadWorkBindings().Where(item =>
                            item.Contacts.Any(contact => contact.Agent == "Gemini" && contact.Dedicated && contact.Target != null)).ToList());
                        work.ItemsSource = choices;
                        var composer = threadComposer.Frame != null && threadComposer.Frame.IsVisible ? threadComposer : primaryComposer;
                        var current = composer.Work == null ? null : composer.Work.WorkId;
                        work.SelectedItem = choices.FirstOrDefault(item => item.WorkId == current) ?? choices.FirstOrDefault();
                    }
                    var choice = work.SelectedItem as WorkContactReport;
                    if (choice == null)
                    {
                        status.Text = "暂无已绑定 Gemini 原对话的工作。";
                        return;
                    }
                    status.Text = await Task.Run(() => {
                        bool reclaimed = remove && _services.ReclaimGeminiProcessLock(choice.WorkId);
                        string observed = _services.InspectGeminiProcessLock(choice.WorkId);
                        return reclaimed ? "已回收失效锁。" + observed : observed;
                    });
                }
                catch (Exception error)
                {
                    if (!(error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is InvalidOperationException ||
                        error is ArgumentException)) throw;
                    status.Text = "无法核对进程锁。 " + error.Message;
                }
                finally
                {
                    updating = false;
                    work.IsEnabled = refresh.IsEnabled = true;
                    reclaim.IsEnabled = work.SelectedItem != null;
                }
            };
            inspect.Expanded += async delegate { await update(false); };
            work.SelectionChanged += async delegate { await update(false); };
            refresh.Click += async delegate { await update(false); };
            reclaim.Click += async delegate { await update(true); };
            return section;
        }

        private static Grid NewModelGrid()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(149) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            return grid;
        }

        private void AddModelSave(Panel page, string label, Action<ModelSettings> update, bool applyGemini = false,
            Button secondaryAction = null)
        {
            var status = FollowCompact("", 11, "#475569");
            status.VerticalAlignment = VerticalAlignment.Center;
            var actions = new DockPanel { Margin = new Thickness(0, 9, 0, 0) };
            var save = MakeActionButton(label, "#2563EB", "#FFFFFF", "#2563EB");
            DockPanel.SetDock(save, Dock.Right);
            actions.Children.Add(save);
            if (secondaryAction != null)
            {
                DockPanel.SetDock(secondaryAction, Dock.Right);
                actions.Children.Add(secondaryAction);
            }
            actions.Children.Add(status);
            page.Children.Add(actions);
            save.Click += async delegate {
                try
                {
                    var settings = ModelSettings.Update(_services.DataDirectory, update);
                    status.Text = "已保存。";
                    if (!applyGemini || _services.UsesDemoData || settings.GeminiSelection() == null) return;
                    var composer = threadComposer.Frame != null && threadComposer.Frame.IsVisible
                        ? threadComposer : primaryComposer;
                    var workId = composer.Work == null ? null : composer.Work.WorkId;
                    if (workId == null || _services.Coordination.WebUrlFor(workId, "Gemini") == null ||
                        _services.UsesMemberChrome)
                    {
                        status.Text = "已保存。发往绑定原对话时自动应用。";
                        return;
                    }
                    save.IsEnabled = false;
                    status.Text = "已保存。正在应用到 Gemini 原对话。";
                    await Task.Run(() => _services.ApplyGeminiBrowserSettings(workId));
                    status.Text = "已应用到 Gemini 原对话。";
                }
                catch (InvalidDataException error) { status.Text = save.IsEnabled ? error.Message : "已保存。 " + error.Message; }
                catch (IOException error) { status.Text = save.IsEnabled ? error.Message : "已保存。 " + error.Message; }
                catch (UnauthorizedAccessException error) { status.Text = error.Message; }
                catch (System.ComponentModel.Win32Exception error) { status.Text = "已保存。 Gemini 浏览器连接无法启动。 " + error.Message; }
                catch (ArgumentException) { status.Text = "工作台模型设置无法读取。"; }
                finally { save.IsEnabled = true; }
            };
        }

        private ComboBox ModelChoice(Grid grid, string label, string[] values, string selected)
        {
            int row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var caption = FollowText(label);
            caption.VerticalAlignment = VerticalAlignment.Center;
            var choice = new ComboBox { ItemsSource = values, SelectedItem = selected,
                Height = 29, Margin = new Thickness(0, 3, 0, 3) };
            AutomationProperties.SetName(choice, label);
            Grid.SetRow(caption, row);
            Grid.SetRow(choice, row);
            Grid.SetColumn(choice, 1);
            grid.Children.Add(caption);
            grid.Children.Add(choice);
            return choice;
        }

        private UIElement BuildApiModelChoice(ApiProvider provider, string label)
        {
            bool isGpt = provider == ApiProvider.Gpt;
            var settings = ModelSettings.Read(_services.DataDirectory);
            string saved = isGpt ? settings.Gpt : settings.DeepSeek;
            var body = new StackPanel { Margin = new Thickness(0, 9, 0, 0) };
            var grid = NewModelGrid();
            body.Children.Add(grid);
            var model = ModelChoice(grid, label, isGpt ? ModelSettings.GptChoices : ModelSettings.DeepSeekChoices, saved);
            var error = FollowCompact("", 11, "#B91C1C");
            error.Visibility = Visibility.Collapsed;
            body.Children.Add(error);
            bool restoring = false;
            model.SelectionChanged += delegate {
                var selected = model.SelectedItem as string;
                if (restoring || selected == null || selected == saved) return;
                try
                {
                    ModelSettings.Update(_services.DataDirectory, current => {
                        if (isGpt) current.Gpt = selected;
                        else current.DeepSeek = selected;
                    });
                    saved = selected;
                    error.Visibility = Visibility.Collapsed;
                }
                catch (Exception failure)
                {
                    if (!(failure is IOException || failure is UnauthorizedAccessException || failure is ArgumentException ||
                        failure is InvalidOperationException)) throw;
                    restoring = true;
                    model.SelectedItem = saved;
                    restoring = false;
                    error.Text = "未保存模型，请重试。";
                    error.Visibility = Visibility.Visible;
                }
            };
            return body;
        }

        private const string EyeIcon = "M 2,12 Q 12,1 22,12 Q 12,23 2,12 Z M 15,12 A 3,3 0 1 1 9,12 A 3,3 0 1 1 15,12";
        private const string HiddenEyeIcon = "M 2,12 Q 5,8 9,7 M 12,6 Q 17,6 22,12 Q 20,15 17,16 M 14,17 Q 7,19 2,12 M 4,4 L 20,20";
        private const string CopyIcon = "M 5,6 H 14 L 18,10 V 21 H 5 Z M 14,6 V 10 H 18 M 8,13 H 15 M 8,16 H 15 M 8,3 H 18 L 21,6 V 17";
        private const string CopiedIcon = "M 5,3 H 14 L 18,7 V 20 H 5 Z M 14,3 V 7 H 18 M 8,12 L 11,15 L 15,10";
        private const string PencilIcon = "M 4,16 L 16,4 Q 17,3 18,4 L 20,6 Q 21,7 20,8 L 8,20 L 3,21 Z M 14,6 L 18,10";

        private static void SetApiKeyIcon(Button button, string geometry)
        {
            var glyph = new System.Windows.Shapes.Path {
                Data = Geometry.Parse(geometry), Width = 17, Height = 17, Stretch = Stretch.Uniform,
                StrokeThickness = 1.5, StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
                IsHitTestVisible = false
            };
            glyph.SetBinding(System.Windows.Shapes.Path.StrokeProperty, new Binding("Foreground") { Source = button });
            button.Content = glyph;
        }

        private static void SetKeyActionName(Button button, string action, string provider)
        {
            SetSettingsActionName(button, action + " " + provider + " API Key");
        }

        private static void SetSettingsActionName(Button button, string label)
        {
            button.ToolTip = label;
            AutomationProperties.SetName(button, label);
        }

        private Button AddSettingsIcon(Panel actions, string label, string icon)
        {
            var button = MakeActionButton("", "#FFFFFF", "#1D4ED8", "#CBD5E1");
            button.Width = button.Height = 32;
            button.Padding = new Thickness(0);
            button.Margin = new Thickness(5, 0, 0, 0);
            SetSettingsActionName(button, label);
            SetApiKeyIcon(button, icon);
            actions.Children.Add(button);
            return button;
        }

        private static void CopySettingsSecret(string secret)
        {
            var data = new DataObject(DataFormats.UnicodeText, secret);
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new byte[] { 0 });
            Clipboard.SetDataObject(data, true);
        }

        private static string MaskApiKey(string key)
        {
            if (String.IsNullOrEmpty(key)) return "未配置";
            int edge = key.Length >= 16 ? 4 : key.Length >= 8 ? 2 : 0;
            return key.Substring(0, edge) + "********" + key.Substring(key.Length - edge);
        }

        private UIElement BuildApiKeySetting(ApiKeys keys, ApiProvider provider, string title, string variable)
        {
            var body = new StackPanel();
            body.Children.Add(FollowHeading(title));
            var status = FollowCompact(variable, 11, "#475569");
            status.Margin = new Thickness(0, 4, 0, 8);
            body.Children.Add(status);
            var masked = FollowCompact("", 13, "#17263D");
            masked.Margin = new Thickness(0, 0, 0, 6);
            masked.FontFamily = new FontFamily("Consolas");
            masked.VerticalAlignment = VerticalAlignment.Center;
            var keyRow = new DockPanel { Margin = new Thickness(0, 1, 0, 3) };
            var keyValue = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            keyValue.Children.Add(masked);
            var revealed = FollowText("");
            revealed.Visibility = Visibility.Collapsed;
            revealed.Margin = new Thickness(0, 0, 0, 6);
            AutomationProperties.SetName(revealed, title + " 当前 API Key");
            keyValue.Children.Add(revealed);
            var edit = new PasswordBox { Visibility = Visibility.Collapsed, MaxLength = 256, Padding = new Thickness(6),
                Margin = new Thickness(0, 0, 0, 6) };
            AutomationProperties.SetName(edit, title + " 新 API Key");
            var actions = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            DockPanel.SetDock(actions, Dock.Right);
            keyRow.Children.Add(actions);
            keyRow.Children.Add(keyValue);
            body.Children.Add(keyRow);
            body.Children.Add(edit);
            var editorActions = new WrapPanel();
            body.Children.Add(editorActions);
            Func<string, Button> addEditorAction = label => {
                var button = MakeActionButton(label, "#FFFFFF", "#1D4ED8", "#CBD5E1");
                SetKeyActionName(button, label, title);
                button.Margin = new Thickness(0, 0, 6, 0);
                editorActions.Children.Add(button);
                return button;
            };
            var view = AddSettingsIcon(actions, "查看 " + title + " API Key", HiddenEyeIcon);
            var copy = AddSettingsIcon(actions, "复制 " + title + " API Key", CopyIcon);
            var change = AddSettingsIcon(actions, "修改 " + title + " API Key", PencilIcon);
            var save = addEditorAction("保存");
            var cancel = addEditorAction("取消");
            var copyFeedback = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            Action resetCopy = delegate {
                copyFeedback.Stop();
                SetApiKeyIcon(copy, CopyIcon);
            };
            var note = FollowCompact("", 11, "#475569");
            note.Margin = new Thickness(0, 5, 0, 0);
            body.Children.Add(note);
            body.Children.Add(BuildApiModelChoice(provider, title + " API 模型"));
            copyFeedback.Tick += delegate {
                resetCopy();
                if (note.Text == "已复制到剪贴板。") note.Text = "";
            };

            Action<string> readStatus = message => {
                try
                {
                    string source;
                    string key = keys.Read(provider, out source);
                    status.Text = variable + " · " + source;
                    masked.Text = MaskApiKey(key);
                    view.IsEnabled = copy.IsEnabled = key != null;
                    note.Text = message ?? "";
                }
                catch (Exception error)
                { if (!IsApiKeyStorageError(error)) throw;
                    status.Text = variable + " · 密钥不可读";
                    masked.Text = "无法读取";
                    view.IsEnabled = copy.IsEnabled = false;
                    note.Text = "可用「修改」重新保存密钥。";
                }
            };
            Action hide = delegate {
                revealed.Text = "";
                revealed.Visibility = Visibility.Collapsed;
                masked.Visibility = Visibility.Visible;
                SetApiKeyIcon(view, HiddenEyeIcon);
                SetKeyActionName(view, "查看", title);
            };
            Action<bool> setEditing = active => {
                hide();
                resetCopy();
                edit.Clear();
                edit.Visibility = save.Visibility = cancel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                actions.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
                if (active) edit.Focus();
            };
            view.Click += delegate {
                if (revealed.Visibility == Visibility.Visible) { hide(); return; }
                try
                {
                    var key = keys.Read(provider);
                    if (key == null) { readStatus(null); return; }
                    revealed.Text = key;
                    revealed.Visibility = Visibility.Visible;
                    masked.Visibility = Visibility.Collapsed;
                    SetApiKeyIcon(view, EyeIcon);
                    SetKeyActionName(view, "隐藏", title);
                }
                catch (Exception error) { if (!IsApiKeyStorageError(error)) throw; readStatus(null); }
            };
            copy.Click += delegate {
                resetCopy();
                try
                {
                    var key = keys.Read(provider);
                    if (key == null) { readStatus(null); return; }
                    CopySettingsSecret(key);
                    note.Text = "已复制到剪贴板。";
                    SetApiKeyIcon(copy, CopiedIcon);
                    copyFeedback.Start();
                }
                catch (ExternalException) { note.Text = "剪贴板暂不可用，请重试。"; }
                catch (Exception error) { if (!IsApiKeyStorageError(error)) throw; readStatus(null); }
            };
            change.Click += delegate { note.Text = ""; setEditing(true); };
            cancel.Click += delegate { setEditing(false); readStatus(null); };
            save.Click += delegate {
                try
                {
                    keys.Save(provider, edit.Password);
                    if (provider == ApiProvider.DeepSeek) _services.GroupUsage.Invalidate(UsageProvider.DeepSeek);
                    setEditing(false);
                    readStatus("已保存。");
                }
                catch (InvalidDataException error) { note.Text = error.Message; }
                catch (Exception error) { if (!IsApiKeyStorageError(error)) throw; note.Text = "无法保存密钥，请重试。"; }
            };
            body.Unloaded += delegate { copyFeedback.Stop(); hide(); edit.Clear(); };
            setEditing(false);
            readStatus(null);
            var card = FollowPanel(body);
            card.Margin = new Thickness(0, 0, 0, 9);
            return card;
        }

        private static bool IsApiKeyStorageError(Exception error)
        {
            return error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is CryptographicException ||
                error is System.Security.SecurityException;
        }
    }
}
