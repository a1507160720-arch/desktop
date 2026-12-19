using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private UIElement BuildGroupUsageSettings(ModelSettings settings)
        {
            var panel = new StackPanel();
            panel.Children.Add(FollowHeading("群聊额度栏"));
            var grid = NewModelGrid();
            panel.Children.Add(grid);
            var choices = GroupUsagePolicy.Intervals.Select(n=>n==0 ? "仅手动刷新" : "每 " + n + " 分钟").ToArray();
            var picker = ModelChoice(grid,"自动刷新",choices,choices[Array.IndexOf(GroupUsagePolicy.Intervals,settings.UsageMinutes)]);
            panel.Children.Add(FollowText("群聊打开时自动查询。Codex 使用本机账户，GPT API 使用当前密钥所属组织在日常 Chrome 中的官方账单，Gemini 使用当前工作的浏览器，DeepSeek 使用工作台的 API 密钥。GPT 密钥设置页沿用此刷新频率。"));
            AddModelSave(panel,"保存额度设置",current => {
                current.GroupUsageRefreshMinutes = GroupUsagePolicy.Intervals[picker.SelectedIndex];
            });
            return FollowPanel(panel);
        }

        private sealed class GroupUsageStrip
        {
            internal readonly StackPanel Root = new StackPanel();
            internal readonly TextBlock Notice = FollowText("","#535D6D");
            internal readonly Button Refresh;
            private readonly Dictionary<UsageProvider,TextBlock> values = new Dictionary<UsageProvider,TextBlock>();
            private readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Background);
            private readonly DispatcherTimer profileTimer = new DispatcherTimer(DispatcherPriority.Background)
                { Interval = GroupUsagePolicy.KeyStatusInterval };
            private bool checkingProfile;
            private string observedProfile;
            private readonly GroupUsageService service;
            private readonly MainWindow owner;
            private readonly Func<string> selected;
            private int generation;
            private bool attached;

            internal string Text
            {
                set {
                    Notice.Text = value ?? "";
                    Notice.Visibility = String.IsNullOrWhiteSpace(value) ? Visibility.Collapsed : Visibility.Visible;
                }
            }

            internal GroupUsageStrip(MainWindow parent, Func<string> work)
            {
                owner = parent; selected = work; service = parent._services.GroupUsage;
                var row = new WrapPanel { Margin = new Thickness(2,3,0,0), UseLayoutRounding=true };
                AutomationProperties.SetAutomationId(row,"group-usage-strip");
                Text = "";
                Root.Children.Add(Notice);
                Root.Children.Add(row);
                Add(row, UsageProvider.Codex, "Codex", "剩余");
                Add(row, UsageProvider.Gpt, "GPT API", null);
                Add(row, UsageProvider.Gemini, "Gemini 5 小时", null);
                var last = Add(row, UsageProvider.DeepSeek, "DeepSeek", null);
                Refresh = parent.TaskGroupButton("", "#FFFFFF", "#FFFFFF", "#536176");
                Refresh.ToolTip = "刷新额度和余额";
                AutomationProperties.SetName(Refresh,"刷新额度和余额");
                AutomationProperties.SetAutomationId(Refresh,"group-usage-refresh");
                Refresh.MinHeight=24; Refresh.Width=26; Refresh.Padding=new Thickness(0); Refresh.Cursor=Cursors.Hand;
                Refresh.Margin=new Thickness(5,0,0,0);
                Refresh.Content=new System.Windows.Shapes.Path {
                    Data=Geometry.Parse("M13.7 6.3 A5.9 5.9 0 1 0 13.5 10 M13.7 2.5 V6.3 H9.9"),
                    Width=16,Height=16,Stroke=CreateBrush("#52617A"),StrokeThickness=1.5,
                    StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round,StrokeLineJoin=PenLineJoin.Round
                };
                last.Children.Add(Refresh);
                Refresh.Click += delegate { Update(true); };
                timer.Tick += delegate { Update(false); };
                profileTimer.Tick += CheckCurrentProfile;
                Root.Loaded += delegate {
                    if (attached) return;
                    attached = true;
                    owner.StateChanged += OnState;
                    service.SettingsChanged += WorkChanged;
                    WorkChanged();
                };
                Root.Unloaded += delegate {
                    attached = false;
                    owner.StateChanged -= OnState;
                    service.SettingsChanged -= WorkChanged;
                    Cancel();
                };
                Root.IsVisibleChanged += delegate { WorkChanged(); };
            }

            private StackPanel Add(WrapPanel row, UsageProvider provider, string title, string prefix)
            {
                var item = new StackPanel { Orientation=Orientation.Horizontal,Height=26,Margin=new Thickness(0,0,14,0),
                    Background=Brushes.Transparent,VerticalAlignment=VerticalAlignment.Center };
                if (prefix != null) {
                    var caption=FollowCompact(prefix,12,"#57647A");
                    caption.VerticalAlignment=VerticalAlignment.Center;
                    caption.Margin = new Thickness(0,0,10,0);
                    item.Children.Add(caption);
                }
                if (provider == UsageProvider.Gpt)
                {
                    var wallet = FollowCompact("\uE8C7",13,"#047857");
                    wallet.FontFamily = new FontFamily("Segoe MDL2 Assets");
                    wallet.VerticalAlignment = VerticalAlignment.Center;
                    item.Children.Add(wallet);
                }
                else item.Children.Add(new Viewbox { Width=14, Height=14, Child=BuildRecipientIcon(provider.ToString()) });
                var label = FollowCompact(title,12,"#536176");
                label.VerticalAlignment=VerticalAlignment.Center;
                label.Margin = new Thickness(5,0,5,0);
                item.Children.Add(label);
                var value = FollowCompact("…",12.5,"#203047");
                value.FontWeight=FontWeights.SemiBold;
                value.VerticalAlignment=VerticalAlignment.Center;
                value.MinWidth=provider==UsageProvider.DeepSeek ? 0 : 33;
                AutomationProperties.SetAutomationId(value,"group-usage-" + provider);
                values.Add(provider,value);
                item.Children.Add(value);
                if (provider == UsageProvider.Gpt)
                {
                    var open = owner.TaskGroupButton("", "#FFFFFF", "#FFFFFF", "#536176");
                    open.Content = item;
                    open.Padding = new Thickness(0);
                    open.Margin = new Thickness(0, 0, 12, 0);
                    open.MinHeight = open.Height = 26;
                    open.Cursor = Cursors.Hand;
                    item.Margin = new Thickness(0);
                    AutomationProperties.SetName(open,"GPT API 余额，打开密钥设置");
                    AutomationProperties.SetAutomationId(open,"group-gpt-billing-open");
                    open.Click += delegate { owner.OpenWorkbenchSettings("API Key"); };
                    row.Children.Add(open);
                }
                else row.Children.Add(item);
                ToolTipService.SetInitialShowDelay(item,250);
                return item;
            }

            internal void Show(UsageProvider provider, UsageReading reading)
            {
                var value = values[provider];
                var detail = reading == null ? "正在读取…" : reading.Detail + "\n更新于 " +
                    reading.CheckedUtc.ToLocalTime().ToString("HH:mm:ss");
                if (provider == UsageProvider.Gpt) detail += "\n点击查看 GPT 密钥和官方账单";
                value.Text = reading == null ? "…" : reading.Value;
                value.Foreground = CreateBrush(reading != null && reading.Warning ? "#A14B0E" : "#203047");
                AutomationProperties.SetHelpText(value,detail);
                ((FrameworkElement)value.Parent).ToolTip = detail;
            }

            private bool Active
            {
                get { return attached && Root.IsVisible && owner.WindowState != WindowState.Minimized &&
                    !String.IsNullOrEmpty(selected()); }
            }

            private void Cancel() { ++generation; timer.Stop(); profileTimer.Stop(); }
            private void OnState(object sender,EventArgs args) { WorkChanged(); }

            // Expiry and quota fallback can change the active key outside the settings dialog.
            // This timer only observes local state. Manual mode still never requests an account.
            private async void CheckCurrentProfile(object sender, EventArgs args)
            {
                if (!Active || checkingProfile) return;
                int stamp = generation;
                checkingProfile = true;
                try
                {
                    var current = await Task.Run(() => GptApiBalance.Current());
                    if (stamp != generation || !Active) return;
                    if (observedProfile != (current == null ? null : current.BalanceScope)) WorkChanged();
                }
                finally { checkingProfile = false; }
            }

            internal void WorkChanged()
            {
                Cancel();
                Refresh.IsEnabled = Active;
                foreach (var p in values.Keys) Show(p,null);
                if (!Active) return;
                Update(false);
            }

            private async Task<DateTime> Display(UsageProvider provider, UsageContext context, bool force, int stamp)
            {
                var result = await service.Query(provider,context,force);
                if (stamp == generation && Active) Show(provider,result);
                return result.RefreshAt(context.Minutes);
            }

            private async void Update(bool force)
            {
                timer.Stop();
                if (!Active) return;
                int stamp = ++generation;
                var work = selected();
                Refresh.IsEnabled = false;
                try
                {
                    var context = await service.Resolve(work);
                    if (stamp != generation || !Active || work != selected()) return;
                    if (context.Browser != UsageBrowser.None)
                    {
                        var scope = context.Gpt == null ? null : context.Gpt.BalanceScope;
                        if (scope != observedProfile) Show(UsageProvider.Gpt,null);
                        observedProfile = scope;
                        profileTimer.Start();
                    }
                    var due = await Task.WhenAll(values.Keys.Select(p => Display(p,context,force,stamp)));
                    if (stamp != generation || !Active || context.Minutes==0 || due.Min()==DateTime.MaxValue) return;
                    var delay = due.Min() - DateTime.UtcNow;
                    timer.Interval = delay > GroupUsagePolicy.ClockTolerance ? delay : GroupUsagePolicy.ClockTolerance;
                    timer.Start();
                }
                catch (Exception)
                {
                    if (stamp == generation)
                        foreach (var p in values.Keys) Show(p,UsageReading.Missing("请检查额度设置后手动刷新。"));
                }
                finally { if (stamp == generation) Refresh.IsEnabled = true; }
            }
        }
    }
}
