using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private const string InheritedGptModel = "沿用工作台默认模型";

        private UIElement BuildGptKeyProfiles(ApiKeys keys)
        {
            var body = new StackPanel();
            body.Children.Add(FollowHeading("GPT 密钥"));
            var status = FollowCompact("", 11, "#475569");
            status.Margin = new Thickness(0, 4, 0, 8);
            body.Children.Add(status);

            var listRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var add = MakeActionButton("新增密钥", "#FFFFFF", "#1D4ED8", "#CBD5E1");
            add.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(add, Dock.Right);
            listRow.Children.Add(add);
            var list = new ComboBox { MinHeight = 30, VerticalContentAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(list, "GPT 密钥列表");
            listRow.Children.Add(list);
            body.Children.Add(listRow);
            var balance = new GptBalancePanel(this);
            body.Children.Add(balance.Root);
            body.Children.Add(BuildApiModelChoice(ApiProvider.Gpt, "GPT 默认 API 模型"));

            var editor = new StackPanel { Margin = new Thickness(5, 5, 5, 0) };
            var editProfile = new Expander { Header = "管理所选密钥", Content = editor, Margin = new Thickness(0, 7, 0, 0) };
            body.Children.Add(editProfile);
            Action<FrameworkElement, string> addField = (field, name) => {
                var label = FollowCompact(name, 11, "#475569");
                label.Margin = new Thickness(0, 1, 0, 3);
                editor.Children.Add(label);
                field.Margin = new Thickness(0, 0, 0, 7);
                field.MinHeight = 28;
                AutomationProperties.SetName(field, name);
                editor.Children.Add(field);
            };
            var alias = new TextBox { MaxLength = 40, Padding = new Thickness(6, 3, 6, 3) };
            addField(alias, "密钥代号");
            var model = new ComboBox { ItemsSource = new[] { InheritedGptModel }.Concat(ModelSettings.GptChoices) };
            addField(model, "此密钥的 GPT 模型");
            var expiry = new TextBox { MaxLength = 16, Padding = new Thickness(6, 3, 6, 3) };
            addField(expiry, "到期时间（北京时间 yyyy-MM-dd HH:mm，留空长期有效）");
            var secret = new PasswordBox { MaxLength = 256, Padding = new Thickness(6, 3, 6, 3) };
            addField(secret, "GPT API Key（留空保留现有密钥）");

            var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
            editor.Children.Add(actions);
            Func<string, Button> addAction = label => {
                var button = MakeActionButton(label, "#FFFFFF", "#1D4ED8", "#CBD5E1");
                button.Margin = new Thickness(0, 0, 6, 4);
                actions.Children.Add(button);
                return button;
            };
            var save = addAction("保存 GPT 密钥");
            var prefer = addAction("设为优先");
            var reset = addAction("恢复已补充额度");
            var copy = addAction("复制密钥");
            var view = addAction("查看密钥");
            var shown = FollowText("");
            shown.Visibility = Visibility.Collapsed;
            editor.Children.Add(shown);
            var note = FollowCompact("", 11, "#475569");
            editor.Children.Add(note);

            string editingId = null;
            bool refreshing = false;
            Action hide = () => { shown.Text = ""; shown.Visibility = Visibility.Collapsed; view.Content = "查看密钥"; };
            editProfile.Collapsed += delegate { hide(); };
            Action<ApiKeys.GptProfileInfo> fill = item => {
                hide();
                editingId = item == null ? null : item.Id;
                balance.Select(item);
                alias.Text = item == null ? "" : item.Alias;
                model.SelectedItem = item == null ? InheritedGptModel : item.Model ?? InheritedGptModel;
                expiry.Text = item == null ? "" : item.ExpiresBeijing ?? "";
                secret.Clear();
                prefer.IsEnabled = item != null && !item.Preferred;
                reset.IsEnabled = item != null && item.QuotaExhausted;
                copy.IsEnabled = view.IsEnabled = item != null && item.HasKey;
            };
            Func<ApiKeys.GptProfileInfo, string> display = item =>
                item.Alias + " · " + (item.Preferred ? "优先 · " : "") + item.Status;
            Action<ApiKeys.GptProfileInfo> activeStatus = active => {
                status.Text = active == null ? "当前没有可用密钥" :
                    "当前使用 " + active.Alias + " · " + (active.Model ?? ModelSettings.Read(_services.DataDirectory).Gpt);
            };
            Action<string> refresh = id => {
                var profiles = keys.GptProfiles(DateTimeOffset.UtcNow);
                refreshing = true;
                try
                {
                    list.Items.Clear();
                    foreach (var profile in profiles)
                    {
                        list.Items.Add(new ComboBoxItem { Content = display(profile), Tag = profile });
                    }
                    var active = profiles.FirstOrDefault(x => x.Active);
                    list.SelectedItem = list.Items.Cast<ComboBoxItem>().FirstOrDefault(
                        x => ((ApiKeys.GptProfileInfo)x.Tag).Id == (id ?? (active ?? profiles[0]).Id));
                    activeStatus(active);
                    fill(list.SelectedItem == null ? null : (ApiKeys.GptProfileInfo)((ComboBoxItem)list.SelectedItem).Tag);
                    editor.IsEnabled = add.IsEnabled = true;
                }
                finally { refreshing = false; }
            };
            Action<Action> perform = operation => {
                try { operation(); }
                catch (InvalidDataException e) { note.Text = e.Message; }
                catch (Exception e)
                {
                    if (!IsApiKeyStorageError(e) && !(e is ArgumentException)) throw;
                    note.Text = "无法读取或保存 GPT 密钥设置。";
                }
            };
            list.SelectionChanged += delegate {
                if (!refreshing && list.SelectedItem != null)
                {
                    fill((ApiKeys.GptProfileInfo)((ComboBoxItem)list.SelectedItem).Tag);
                    note.Text = "";
                }
            };
            add.Click += delegate {
                list.SelectedIndex = -1;
                fill(null);
                note.Text = "";
                editProfile.IsExpanded = true;
                alias.Focus();
            };
            save.Click += delegate { perform(() => {
                var value = (string)model.SelectedItem;
                var id = keys.SaveGptProfile(editingId, alias.Text, value == InheritedGptModel ? null : value,
                    expiry.Text, secret.Password);
                _services.GroupUsage.Invalidate(UsageProvider.Gpt);
                secret.Clear();
                refresh(id);
                note.Text = "已加密保存设置。";
            }); };
            prefer.Click += delegate { perform(() => {
                keys.PreferGptProfile(editingId);
                _services.GroupUsage.Invalidate(UsageProvider.Gpt);
                refresh(editingId);
                note.Text = "已更新优先顺序。";
            }); };
            reset.Click += delegate { perform(() => {
                keys.ResetGptQuota(editingId);
                _services.GroupUsage.Invalidate(UsageProvider.Gpt);
                refresh(editingId);
                note.Text = "额度状态已重置。";
            }); };
            copy.Click += delegate { perform(() => {
                var key = keys.ReadGptProfileKey(editingId);
                if (key != null)
                {
                    try { CopySettingsSecret(key); note.Text = "已复制到剪贴板。"; }
                    catch (ExternalException) { note.Text = "剪贴板忙，请重试。"; }
                }
            }); };
            view.Click += delegate { perform(() => {
                if (shown.Visibility == Visibility.Visible) { hide(); return; }
                var key = keys.ReadGptProfileKey(editingId);
                if (key != null) { shown.Text = key; shown.Visibility = Visibility.Visible; view.Content = "隐藏密钥"; }
            }); };
            var currentStatusTimer = new DispatcherTimer { Interval = GroupUsagePolicy.KeyStatusInterval };
            currentStatusTimer.Tick += delegate { perform(() => {
                var profiles = keys.GptProfiles(DateTimeOffset.UtcNow);
                activeStatus(profiles.FirstOrDefault(x => x.Active));
                foreach (ComboBoxItem item in list.Items)
                {
                    var current = profiles.FirstOrDefault(x => x.Id == ((ApiKeys.GptProfileInfo)item.Tag).Id);
                    if (current == null) continue;
                    item.Tag = current;
                    item.Content = display(current);
                    if (current.Id == editingId)
                    {
                        reset.IsEnabled = current.QuotaExhausted;
                        balance.Select(current);
                    }
                }
            }); };
            body.IsVisibleChanged += delegate {
                if (body.IsVisible) currentStatusTimer.Start();
                else { currentStatusTimer.Stop(); hide(); secret.Clear(); }
            };
            body.Unloaded += delegate { currentStatusTimer.Stop(); };
            editor.IsEnabled = add.IsEnabled = false;
            perform(() => refresh(null));
            return FollowPanel(body);
        }
    }
}
