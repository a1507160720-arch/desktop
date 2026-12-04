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

        private void OpenWorkbenchSettings()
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
            content.Children.Add(BuildModelSettingsPages());
            dialog.ShowDialog();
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
            AddModelSave(modelCard, "保存网页模型", current => {
                current.Gemini = (string)gemini.SelectedItem;
                current.GeminiThinking = (string)thinking.SelectedItem;
            }, true);
            coding.Children.Add(FollowPanel(modelCard));
            coding.Children.Add(FollowPanel(BuildGeminiReconnectSetting(settings.AutoReconnectGemini)));
            coding.Children.Add(FollowPanel(BuildGeminiProcessLockSetting(settings.AutoReclaimGeminiProcessLock)));
            var tabs = SettingsNavigation();
            AddSettingsPage(tabs, "API Key", api);
            AddSettingsPage(tabs, "Coding Plan", coding);
            var autoDl = AutoDlSettings.ForStore(_services.DataDirectory, _services.UsesDemoData);
            AddSettingsPage(tabs, "AutoDL", BuildAutoDlSettingsPage(autoDl));
            AddSettingsPage(tabs, "Gemini 工作规程", BuildGeminiWorkflowEditor(true));
            tabs.SelectedIndex = 0;
            return tabs;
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
            var identity = FollowText("", "#475569");
            identity.Margin = new Thickness(0, 0, 0, 5);
            AutomationProperties.SetName(identity, "AutoDL SSH 身份文件");
            body.Children.Add(identity);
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
                SetApiKeyIcon(copyPassword, CopyIcon);
            };
            Action<Button> showCopied = button => {
                resetCopy();
                SetApiKeyIcon(button, CopiedIcon);
                copyFeedback.Start();
            };
            copyFeedback.Tick += delegate { resetCopy(); };

            string current = null, editingInstance = null;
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
                    if (editingInstance != null || editingCommand)
                    {
                        stopEdit();
                        closeCommandEditor();
                        note.Text = "实例已切换，请按当前实例重新编辑。";
                    }
                    current = next;
                }
                status.Text = "SSH 登录指令 · " + (current == null ? "未配置" : source);
                if (!editingCommand) command.Text = current ?? "未设置 SSH 指令";
                copyCommand.IsEnabled = edit.IsEnabled = current != null;
                string key = _services.UsesDemoData ? null : settings.IdentityFileFor(current);
                identity.Text = key == null ? "SSH 身份文件 · 未配置可用的 AutoDL 专用文件"
                    : "SSH 身份文件 · 优先使用 " + key;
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

        private UIElement BuildGeminiReconnectSetting(bool enabled)
        {
            string details = "专用 Chrome 退出后自动恢复绑定原对话。卡住 " + ModelSettings.GeminiReconnectIntervalMinutes +
                " 分钟或原页明确报错时重连。未送达的消息连续重连 " + ModelSettings.GeminiDailyBackupRetries +
                " 次仍未成功时改用已连接的日常 Chrome，沿用同一原对话。已送达的回复最多重连 " +
                ModelSettings.GeminiReconnectLimit + " 次。";
            return BuildModelSwitch("Gemini 自动重连", details, enabled, (settings, value) => settings.GeminiAutoReconnect = value);
        }

        private Panel BuildModelSwitch(string name, string details, bool enabled, Action<ModelSettings, bool> change)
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
                    var current = ModelSettings.Read(_services.DataDirectory);
                    change(current, toggle.IsChecked == true);
                    current.Save(_services.DataDirectory);
                    enabled = toggle.IsChecked == true;
                    updateDisplay();
                    status.Visibility = Visibility.Collapsed;
                }
                catch (Exception error)
                {
                    if (!(error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
                        error is InvalidOperationException || error is ArgumentException)) throw;
                    toggle.IsChecked = enabled;
                    status.Text = "未能保存设置。";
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

        private void AddModelSave(Panel page, string label, Action<ModelSettings> update, bool applyGemini = false)
        {
            var status = FollowCompact("", 11, "#475569");
            status.VerticalAlignment = VerticalAlignment.Center;
            var actions = new DockPanel { Margin = new Thickness(0, 9, 0, 0) };
            var save = MakeActionButton(label, "#2563EB", "#FFFFFF", "#2563EB");
            DockPanel.SetDock(save, Dock.Right);
            actions.Children.Add(save);
            actions.Children.Add(status);
            page.Children.Add(actions);
            save.Click += async delegate {
                try
                {
                    var settings = ModelSettings.Read(_services.DataDirectory);
                    update(settings);
                    settings.Save(_services.DataDirectory);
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
                    var current = ModelSettings.Read(_services.DataDirectory);
                    if (isGpt) current.Gpt = selected;
                    else current.DeepSeek = selected;
                    current.Save(_services.DataDirectory);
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
