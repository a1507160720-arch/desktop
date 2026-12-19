using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private sealed class GptBalancePanel
        {
            internal readonly Border Root;
            private readonly MainWindow owner;
            private readonly Button refresh, billing;
            private readonly TextBlock amount, detail, checkedAt;
            private ApiKeys.GptProfileInfo selected;
            private int generation;
            private DateTime nextRead = DateTime.MinValue;

            internal GptBalancePanel(MainWindow owner)
            {
                this.owner = owner;
                var content = new StackPanel();
                Root = new Border { Background = CreateBrush("#F5F8FC"), CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 10), Child = content };
                var row = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
                content.Children.Add(row);
                var title = FollowCompact("GPT API 余额", 12, "#475569");
                title.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(title);
                amount = FollowCompact("—", 17, "#047857");
                amount.Margin = new Thickness(9, 0, 14, 0);
                amount.FontWeight = FontWeights.SemiBold;
                amount.VerticalAlignment = VerticalAlignment.Center;
                AutomationProperties.SetAutomationId(amount, "gpt-api-balance");
                row.Children.Add(amount);
                checkedAt = FollowCompact("", 11, "#64748B");
                checkedAt.VerticalAlignment = VerticalAlignment.Center;
                checkedAt.Margin = new Thickness(0, 0, 12, 0);
                row.Children.Add(checkedAt);
                refresh = MakeActionButton("刷新余额", "#FFFFFF", "#1D4ED8", "#CBD5E1");
                billing = MakeActionButton("打开官方账单", "#FFFFFF", "#334155", "#CBD5E1");
                foreach (var button in new[] { refresh, billing })
                {
                    button.Margin = new Thickness(0, 2, 6, 2);
                    button.Padding = new Thickness(10, 2, 10, 2);
                    AutomationProperties.SetName(button, (string)button.Content);
                    row.Children.Add(button);
                }
                AutomationProperties.SetAutomationId(refresh, "gpt-api-balance-refresh");
                AutomationProperties.SetAutomationId(billing, "gpt-api-billing-open");
                detail = FollowText("", "#475569");
                detail.FontSize = 11.5;
                detail.Margin = new Thickness(0, 4, 0, 0);
                content.Children.Add(detail);
                refresh.Click += delegate { Update(true); };
                billing.IsEnabled = !owner._services.UsesDemoData;
                billing.ToolTip = "在日常 Chrome 查看 OpenAI 组织账单";
                billing.Click += delegate {
                    try
                    {
                        Process.Start(new ProcessStartInfo("chrome.exe", "--profile-directory=Default " + GptApiBalance.BillingUrl)
                            { UseShellExecute=true });
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        detail.Text = "请在日常 Chrome 打开 " + GptApiBalance.BillingUrl;
                    }
                };
                Root.IsVisibleChanged += delegate {
                    ++generation;
                    nextRead = DateTime.MinValue;
                    if (Root.IsVisible) Update(false);
                };
            }

            internal void Select(ApiKeys.GptProfileInfo profile)
            {
                bool changed = (selected == null ? null : selected.BalanceScope) !=
                    (profile == null ? null : profile.BalanceScope);
                selected = profile;
                if (changed) { ++generation; nextRead = DateTime.MinValue; }
                if (Root.IsVisible && nextRead <= DateTime.UtcNow) Update(false);
            }

            private async void Update(bool force)
            {
                int stamp = ++generation;
                nextRead = DateTime.MaxValue;
                refresh.IsEnabled = false;
                checkedAt.Text = "";
                amount.Text = "—";
                amount.Foreground = CreateBrush("#475569");
                if (selected == null || !selected.HasKey || selected.Expired || owner._services.UsesDemoData)
                {
                    detail.Text = owner._services.UsesDemoData ? "演示模式不查询账户。" :
                        selected != null && selected.Expired ? "所选密钥已到期。" : "保存有效密钥后可查询余额。";
                    return;
                }
                try
                {
                    int minutes = ModelSettings.Read(owner._services.DataDirectory).UsageMinutes;
                    var context = new UsageContext(minutes, UsageBrowser.Daily, selected);
                    var pending = owner._services.GroupUsage.Query(UsageProvider.Gpt, context, force);
                    if (!pending.IsCompleted)
                    {
                        amount.Text = "读取中…";
                        detail.Text = "正在核对密钥所属项目和官方账单，可继续操作。";
                    }
                    var result = await pending;
                    if (stamp != generation || !Root.IsVisible) return;
                    amount.Text = result.Value;
                    amount.Foreground = CreateBrush(result.Warning ? "#A14B0E" : "#047857");
                    detail.Text = result.Detail;
                    if (result.Value != "—" || result.Warning)
                        checkedAt.Text = result.CheckedUtc.ToLocalTime().ToString("HH:mm:ss") + " 更新";
                    nextRead = result.RefreshAt(minutes);
                }
                catch (Exception)
                {
                    if (stamp != generation) return;
                    amount.Text = "—";
                    detail.Text = "请检查本机连接或额度设置后刷新。";
                }
                finally { if (stamp == generation) refresh.IsEnabled = true; }
            }
        }
    }
}
