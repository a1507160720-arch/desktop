using System;
using System.Collections.Generic;
using System.Linq;
using System.Media;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private readonly List<Window> replyToasts = new List<Window>();
        private DispatcherTimer replyAlertTimer;
        private bool replyReading, replyAlertsClosed;

        // Called only by the official interactive host, never by preview, worker or CLI.
        internal void EnableGroupReplyAlerts()
        {
            var data = _services.DataDirectory;
            var gate = new GroupReplyAlertGate(data);
            IGroupReplyAlertSource source = new GroupReplyAlertSource(_services.WorkspaceStore, _services.Dispatch,
                _services.Coordination, _services.Conversation, WorkStore.Now, Program.LogRuntimeFailure);
            replyAlertTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = GroupReplyAlertPolicy.CheckInterval };
            replyAlertTimer.Tick += async delegate {
                if (replyReading || replyAlertsClosed) return;
                replyReading = true;
                try
                {
                    var alerts = await Task.Run(() => source.ReadChanges());
                    if (replyAlertsClosed || alerts.Count == 0) return;
                    var policy = ModelSettings.Read(data).ReplyAlerts;
                    foreach (var alert in alerts)
                    {
                        try
                        {
                            if (gate.Reserve(alert.WorkId, policy, WorkStore.Now))
                                PresentGroupReply(alert, policy.Popup, policy.Sound);
                        }
                        catch (Exception error) { Program.LogRuntimeFailure(error); }
                    }
                }
                catch (Exception error) { Program.LogRuntimeFailure(error); }
                finally { replyReading = false; }
            };
            Loaded += delegate { if (!replyAlertsClosed) replyAlertTimer.Start(); };
            Closed += delegate {
                replyAlertsClosed = true;
                replyAlertTimer.Stop();
                foreach (var toast in replyToasts.ToArray()) toast.Close();
            };
        }

        private UIElement BuildGroupReplyAlertSettings(ModelSettings settings)
        {
            var policy = settings.ReplyAlerts;
            var page = new StackPanel { Margin = new Thickness(12) };
            var options = new StackPanel();
            options.Children.Add(FollowHeading("任务群聊的新回复"));
            options.Children.Add(FollowText("工作台运行时，即使最小化也会提醒。弹窗只显示群聊、回复模型和队友名称，点击可回到对应群聊。", "#52617A"));
            var popup = new CheckBox { Content = "显示桌面弹窗", IsChecked = policy.Popup, Margin = new Thickness(0, 12, 0, 6) };
            var sound = new CheckBox { Content = "播放系统提示音", IsChecked = policy.Sound, Margin = new Thickness(0, 4, 0, 10) };
            options.Children.Add(popup);
            options.Children.Add(sound);
            var grid = NewModelGrid();
            var choices = GroupReplyAlertPolicy.Intervals.Select(n => n + " 分钟").ToArray();
            var picker = ModelChoice(grid, "同一群聊的提醒间隔", choices, policy.Minutes + " 分钟");
            options.Children.Add(grid);
            options.Children.Add(FollowText("同群多个模型共用一个间隔，其他群独立计时。间隔内的新回复保留在群聊中，不补弹、不补响。", "#52617A"));
            var preview = MakeActionButton("预览提醒", "#F5F4FF", "#4939B7", "#D8D4FA");
            preview.Margin = new Thickness(0, 0, 8, 0);
            preview.ToolTip = "按当前选择在本机预览，不发送消息，不占用群聊提醒次数";
            Action update = () => preview.IsEnabled = replyAlertTimer != null && (popup.IsChecked == true || sound.IsChecked == true);
            popup.Click += delegate { update(); };
            sound.Click += delegate { update(); };
            update();
            preview.Click += delegate {
                var sample = new GroupReplyAlert(null, "工作台体验群", "Codex", "Codex · 示例队友");
                try { PresentGroupReply(sample, popup.IsChecked == true, sound.IsChecked == true); }
                catch (Exception error) { Program.LogRuntimeFailure(error); preview.Content = "预览失败，请重试"; }
            };
            options.Children.Add(FollowCompact("预览仅在本机演示，不会发送群聊消息。", 12, "#667085"));
            AddModelSave(options, "保存提醒设置", current => {
                current.GroupReplyPopup = popup.IsChecked == true;
                current.GroupReplySound = sound.IsChecked == true;
                current.GroupReplyIntervalMinutes = GroupReplyAlertPolicy.Intervals[picker.SelectedIndex];
            }, secondaryAction: preview);
            page.Children.Add(FollowPanel(options));
            return page;
        }

        private static Border ReplyAlertCard(GroupReplyAlert alert, Action open, Action dismiss)
        {
            var card = new Border { Background = Brushes.White, BorderBrush = CreateBrush("#DADFEA"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Margin = new Thickness(9),
                Padding = new Thickness(16, 10, 12, 15), SnapsToDevicePixels = true,
                Effect = new DropShadowEffect { Color = Color.FromRgb(25, 31, 60), ShadowDepth = 2, BlurRadius = 13, Opacity = .17 } };
            var panel = new StackPanel();
            card.Child = panel;
            var header = new DockPanel();
            var close = MakeActionButton("×", "#FFFFFF", "#57657B", "#FFFFFF");
            close.Padding = new Thickness(0);
            close.Width = close.Height = 26;
            close.FontSize = 17;
            close.Focusable = false;
            AutomationProperties.SetName(close, "关闭回复提醒");
            close.Click += delegate { dismiss(); };
            DockPanel.SetDock(close, Dock.Right);
            header.Children.Add(close);
            var bell = FollowCompact("\uE7F4", 14, "#5B45CC");
            bell.FontFamily = new FontFamily("Segoe MDL2 Assets");
            bell.VerticalAlignment = VerticalAlignment.Center;
            bell.Margin = new Thickness(0, 0, 7, 0);
            header.Children.Add(bell);
            var app = FollowCompact(alert.WorkId == null ? "每日工作台  ·  提醒预览" : "每日工作台  ·  群聊新回复", 12, "#667085");
            app.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(app);
            panel.Children.Add(header);
            var body = new StackPanel { Background = Brushes.Transparent, Cursor = open == null ? Cursors.Arrow : Cursors.Hand };
            var title = FollowHeading(alert.Title);
            title.FontSize = 16;
            title.MaxHeight = 48;
            title.LineHeight = 23;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.ToolTip = alert.Title;
            body.Children.Add(title);
            var byline = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
            var icon = TaskGroupAvatar(alert.Provider, 24);
            icon.Margin = new Thickness(0, 0, 7, 0);
            byline.Children.Add(icon);
            var member = FollowText(alert.Members + " 已回复", "#40349E");
            member.FontSize = 13.5;
            member.LineHeight = 20;
            member.MaxHeight = 40;
            member.TextTrimming = TextTrimming.CharacterEllipsis;
            member.ToolTip = alert.Members;
            member.VerticalAlignment = VerticalAlignment.Center;
            byline.Children.Add(member);
            body.Children.Add(byline);
            if (open != null)
            {
                card.Cursor = Cursors.Hand;
                card.MouseLeftButtonUp += delegate { open(); };
                AutomationProperties.SetHelpText(card, "点击打开对应任务群聊");
            }
            panel.Children.Add(body);
            AutomationProperties.SetName(card, app.Text + " " + alert.Title + " " + member.Text);
            return card;
        }

        private void PresentGroupReply(GroupReplyAlert alert, bool popup, bool sound)
        {
            if (replyAlertsClosed) return;
            if (popup) ShowReplyToast(alert);
            if (sound) SystemSounds.Asterisk.Play();
        }

        private void ShowReplyToast(GroupReplyAlert alert)
        {
            Rect screen = SystemParameters.WorkArea;
            var toast = new Window {
                Title = "每日工作台 · 回复提醒", ShowInTaskbar = false, ShowActivated = false,
                Topmost = true, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                Background = Brushes.Transparent, AllowsTransparency = true, WindowStartupLocation = WindowStartupLocation.Manual,
                Width = Math.Min(386, screen.Width - 12), SizeToContent = SizeToContent.Height,
                FontFamily = FontFamily, UseLayoutRounding = true
            };
            Action open = null;
            if (alert.WorkId != null) open = () => {
                if (!IsEnabled || replyAlertsClosed) return;
                toast.Close();
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
                _groupInitialWorkId = alert.WorkId;
                SwitchView(TaskGroupView);
            };
            var card = ReplyAlertCard(alert, open, toast.Close);
            toast.Content = card;
            card.Measure(new Size(toast.Width, Double.PositiveInfinity));
            toast.Left = screen.Right - toast.Width - 6;
            toast.Top = screen.Bottom - card.DesiredSize.Height - 6;
            var hide = new DispatcherTimer { Interval = GroupReplyAlertPolicy.DisplayTime };
            hide.Tick += delegate { hide.Stop(); toast.Close(); };
            toast.MouseEnter += delegate { hide.Stop(); };
            toast.MouseLeave += delegate { if (toast.IsVisible) hide.Start(); };
            toast.Closed += delegate {
                hide.Stop();
                replyToasts.Remove(toast);
                if (!replyAlertsClosed) ArrangeReplyToasts();
            };
            toast.Show();
            replyToasts.Insert(0, toast);
            ArrangeReplyToasts();
            hide.Start();
        }

        private void ArrangeReplyToasts()
        {
            Rect screen = SystemParameters.WorkArea;
            double bottom = screen.Bottom - 6;
            int visible = 0;
            foreach (var toast in replyToasts.ToArray())
            {
                bottom -= toast.ActualHeight;
                if (bottom < screen.Top || ++visible > GroupReplyAlertPolicy.StackLimit)
                {
                    toast.Close();
                    return;
                }
                toast.Top = bottom;
            }
        }
    }
}
