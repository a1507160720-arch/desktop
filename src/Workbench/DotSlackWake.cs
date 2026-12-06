using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DailyWorkDesk
{
    internal interface IDotWakeNotifier { void Notify(string localMessageId); }

    internal sealed class SlackDotWakeNotifier : IDotWakeNotifier
    {
        internal static readonly IDotWakeNotifier Current = new SlackDotWakeNotifier();
        private static readonly object Gate = new object();
        private static string latest = "尚无通知记录";
        private static readonly Regex Endpoint = new Regex(@"\Ahttps://hooks\.slack\.com/services/T[A-Z0-9]{8,15}/B[A-Z0-9]{8,15}/[A-Za-z0-9]+\z", RegexOptions.CultureInvariant);
        private static byte[] BuildPayload()
        {
            string dotMember = Environment.GetEnvironmentVariable("DAILY_WORK_DESK_SLACK_DOT_MEMBER");
            string text = Regex.IsMatch(dotMember ?? "", @"\A[UW][A-Z0-9]{8,15}\z", RegexOptions.CultureInvariant)
                ? "<@" + dotMember + "> DWD-WAKE" : "DWD-WAKE";
            return Encoding.UTF8.GetBytes("{\"text\":\"" + text + "\"}");
        }
        private static string PathName { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DailyWorkDeskPublic", "dot-slack-wake.dat"); } }
        internal static bool Configured { get { return File.Exists(PathName); } }
        internal static string Latest { get { lock (Gate) return latest; } }

        internal static void Save(string value)
        {
            var url = (value ?? "").Trim();
            if (!Endpoint.IsMatch(url)) throw new InvalidDataException("请输入有效的 Slack Incoming Webhook URL。");
            ProtectedLocalSecret.Save(PathName, url);
        }
        internal static void Disable() { File.Delete(PathName); }
        private static void Record(string id, string result)
        {
            lock (Gate) latest = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz") + " · " + id + " · " + result;
        }
        public void Notify(string id)
        {
            if (!Configured) return;
            Record(id, "已入队，等待 Slack 回执");
            Task.Run(() => {
                try
                {
                    var url = ProtectedLocalSecret.Read(PathName);
                    if (url == null || !Endpoint.IsMatch(url)) { Record(id, "Slack 凭据未配置或无效"); return; }
                    // Old .NET Framework processes may default to SSL3/TLS 1.0.
                    // Preserve OS negotiated defaults; on legacy defaults add TLS 1.2.
                    var protocols = ServicePointManager.SecurityProtocol;
                    if ((int)protocols != 0)
                        ServicePointManager.SecurityProtocol = protocols | SecurityProtocolType.Tls12;
                    var request = (HttpWebRequest)WebRequest.Create(url);
                    request.Method = "POST";
                    request.ContentType = "application/json";
                    request.AllowAutoRedirect = false;
                    request.Timeout = request.ReadWriteTimeout = 6000;
                    byte[] payload = BuildPayload();
                    request.ContentLength = payload.Length;
                    using (var stream = request.GetRequestStream()) stream.Write(payload, 0, payload.Length);
                    using (var response = (HttpWebResponse)request.GetResponse())
                    using (var reader = new StreamReader(response.GetResponseStream()))
                    {
                        var prefix = new char[3];
                        bool ok = response.StatusCode == HttpStatusCode.OK && reader.ReadBlock(prefix, 0, 3) == 2 && prefix[0] == 'o' && prefix[1] == 'k';
                        Record(id, ok ? "Slack 已接收；不代表 Dot 已领取" : "Slack 回执未确认，等待定时领取");
                    }
                }
                catch (WebException error)
                {
                    using (var response = error.Response as HttpWebResponse)
                        Record(id, response == null ? "Slack 网络未确认，等待定时领取" : "Slack HTTP " + (int)response.StatusCode + "，等待定时领取");
                }
                catch (Exception) { Record(id, "Slack 通知失败，等待定时领取"); }
            });
        }
    }

    public partial class MainWindow
    {
        private UIElement BuildDotSlackWakeSettings()
        {
            var p = new StackPanel { Margin = new Thickness(12) };
            p.Children.Add(FollowHeading("Dot 的 Slack 唤醒接口"));
            p.Children.Add(FollowText("适用于内置 Dot 和每项工作的 Dot 消息。Slack 只发送唤醒标记，不发正文或附件。", "#526075"));
            var input = new PasswordBox { Margin = new Thickness(0, 8, 0, 8) };
            AutomationProperties.SetName(input, "Slack Webhook URL");
            p.Children.Add(input);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var status = FollowText("", "#526075");
            Action redraw = () => status.Text = (SlackDotWakeNotifier.Configured ? "已配置" : "未配置；使用原领单计划") + " · " + SlackDotWakeNotifier.Latest;
            var save = MakeActionButton("保存并启用", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            var disable = MakeActionButton("停用并移除本机配置", "#FFFFFF", "#334155", "#CBD5E1");
            var refresh = MakeActionButton("刷新状态", "#FFFFFF", "#334155", "#CBD5E1");
            save.IsEnabled = disable.IsEnabled = !_services.UsesDemoData;
            save.Click += delegate {
                try { SlackDotWakeNotifier.Save(input.Password); input.Clear(); redraw(); }
                catch (InvalidDataException) { status.Text = "请输入有效的 Slack Incoming Webhook URL。"; }
                catch (Exception) { status.Text = "未能保存本机凭据。"; }
            };
            disable.Click += delegate {
                try { SlackDotWakeNotifier.Disable(); input.Clear(); redraw(); }
                catch (Exception) { status.Text = "未能移除本机凭据。"; }
            };
            refresh.Click += delegate { redraw(); };
            row.Children.Add(save); row.Children.Add(disable); row.Children.Add(refresh);
            p.Children.Add(row); p.Children.Add(status); redraw(); return p;
        }
    }
}