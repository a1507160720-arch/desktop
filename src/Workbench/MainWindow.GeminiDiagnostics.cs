using System;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private Panel BuildGeminiDiagnosticsSetting(bool readOnly = false)
        {
            var panel = new StackPanel { Margin = new Thickness(12) };
            panel.Children.Add(FollowHeading("Gemini 后台控制与投递诊断"));
            panel.Children.Add(FollowText("后台优先：自动操作不切换前台标签。仅在你为某项工作启用严格专用后台控制后执行无回退约束；日常 Chrome 不能提供全量原生句柄。"));
            var selector = new ComboBox { DisplayMemberPath = "Title", Margin = new Thickness(0, 6, 0, 6) };
            selector.ItemsSource = _services.Coordination.ReadWorkBindings();
            selector.SelectedIndex = 0;
            panel.Children.Add(selector);
            var buttons = new WrapPanel();
            var inspect = MakeActionButton("只读核对", "#FFFFFF", "#334155", "#CBD5E1");
            var enable = MakeActionButton("要求专用后台控制", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            var disable = MakeActionButton("取消专用强制", "#FFFFFF", "#334155", "#CBD5E1");
            var shownButtons = readOnly ? new[] { inspect } : new[] { inspect, enable, disable };
            foreach (var button in shownButtons)
            {
                button.Margin = new Thickness(0, 0, 6, 4);
                buttons.Children.Add(button);
            }
            panel.Children.Add(buttons);
            var status = FollowText("选择工作后核对。只读取绑定、浏览器句柄与已有回执元数据。");
            panel.Children.Add(status);
            var records = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 380, MinHeight = 110 };
            panel.Children.Add(records);
            Func<bool?, Task> run = async update => {
                if (readOnly && update.HasValue) return;
                var choice = selector.SelectedItem as WorkContactReport;
                if (choice == null) return;
                foreach (var b in new[] { inspect, enable, disable }) b.IsEnabled = false;
                selector.IsEnabled = false;
                try
                {
                    var result = await Task.Run(() => _services.ReadGeminiManagedControl(choice.WorkId, update));
                    status.Text = "工作 " + result.WorkId + " · " + (result.Required ? "已要求专用后台控制" : "未强制专用通道")
                        + " · 持久绑定：" + LabelGeminiDiagnostic(result.Binding)
                        + (result.Route == "daily-unsupported" ? " · 日常 Chrome：投递只核对本工作独立组" : " · 后台清单：" + (result.Inventory.HasValue ? result.Inventory.Value + " 个匹配原页" : "不可用"))
                        + " · 控制：" + (result.ControlProof == null ? "当前未核实原生句柄" : "已核实全量唯一原生句柄")
                        + " · 标签操作：" + result.Lease;
                    var health = result.DailyTabHealth;
                    records.Text = "核对时间 " + result.CheckedAt + Environment.NewLine +
                        (health == null ? "" : "独立组 " + health.Group + " · " +
                            (health.State == "ready" ? "原页已核实" : health.State) + " · " +
                            health.Target + " · 每 " + health.IntervalMinutes + " 分钟记录，最近 " +
                            health.CheckedAt + Environment.NewLine) +
                        (result.ControlProof == null ? "" : new JavaScriptSerializer().Serialize(result.ControlProof) + Environment.NewLine) +
                        (result.Recent.Length == 0 ? "暂无该工作直发或截图交接记录。" : String.Join(Environment.NewLine, result.Recent.Select(x =>
                            x.At + "  " + LabelGeminiDiagnostic(x.Stage) + " [" + x.Code + "] · 票 " + x.Ticket + (x.Batch == null ? "" : " · 批次 " + x.Batch) +
                            (x.Origin == null ? "" : " · " + x.Origin) + (x.CheckedAt == null ? "" : " · 最近检查 " + x.CheckedAt) +
                            (x.NativeReceipt == null ? "" : " · 原页回执 " + x.NativeReceipt) +
                            (x.LastFaultCode == null ? "" : " · 最近历史故障 " + x.LastFaultCode + " " + x.LastFaultAt))));
                }
                catch (Exception error)
                {
                    status.Text = error is System.IO.InvalidDataException ? error.Message : "无法核对当前工作，请检查绑定和浏览器配置。";
                    records.Clear();
                }
                finally
                {
                    selector.IsEnabled = true;
                    foreach (var b in new[] { inspect, enable, disable }) b.IsEnabled = true;
                }
            };
            inspect.Click += async delegate { await run(null); };
            enable.Click += async delegate { await run(true); };
            disable.Click += async delegate { await run(false); };
            return panel;
        }

        private static string LabelGeminiDiagnostic(string value)
        {
            switch (value)
            {
                case "exclusive": return "已核实一对一";
                case "conflict": return "与其他工作冲突";
                case "unbound": return "未绑定";
                case "delivered": return "已送达";
                case "reply-linked": return "回复已归原票";
                case "clicked-awaiting-receipt": return "已点击待回执";
                case "send-claim-awaiting-check": return "已领取，是否点击待核对";
                case "image-preview": return "图片预览";
                case "tab-scope": return "独立组页数或网址不符";
                case "global-inventory": return "全局标签唯一性核验";
                case "tab-authorization": return "原标签授权";
                case "tab-operation-lease": return "标签操作权";
                case "registered": return "已登记，未核实送达";
                case "blocked": return "受阻";
                case "expired": return "过期";
                default: return value;
            }
        }
    }
}
