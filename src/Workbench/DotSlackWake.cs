using System;
using System.Globalization;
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
    internal static class CodexDotWake
    {
        internal const string WorkId = "work-public-fixture";
        internal const string ThreadId = "00000000-0000-4000-8000-000000000021";
        internal const string Mode = "codex-slack-v1";
        internal const string LoopMode = "loop-workbench-v1";
        internal const string PilotMode = "coordination-pilot-v1";

        internal static bool Supports(string workId, string boundTarget)
        {
            return false;
        }

        internal static bool Enabled(string data) { return false; }
        internal static void SetEnabled(string data, bool enabled)
        {
            if (enabled) throw new NotSupportedException("公开版不支持私人中继。");
        }

        private static string IndexPath(string data, string id)
        {
            if (!Regex.IsMatch(id ?? "", @"\A[0-9a-f]{32}\z"))
                throw new InvalidDataException("唤醒编号无效。");
            return Path.Combine(data, "dot-codex-wake-v1", id + ".ref");
        }
        internal static void WriteIndex(string data, GroupPost post, bool fast = false)
        {
            var path = IndexPath(data, post.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false))) writer.Write(post.WorkId);
            if (fast)
                using (var flag = new FileStream(path + ".single-call", FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                    flag.Flush(true);
        }

        internal static void EnsureFastIndex(string data, GroupPost post)
        {
            var path = IndexPath(data, post.Id);
            if (!File.Exists(path))
            {
                WriteIndex(data, post, fast: true);
                return;
            }
            if (File.ReadAllText(path, Encoding.UTF8) != post.WorkId)
                throw new InvalidDataException("唤醒索引归属于其他工作。");
            if (!File.Exists(path + ".single-call"))
                using (var flag = new FileStream(path + ".single-call", FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                    flag.Flush(true);
        }
        internal static GroupPost ReadIndexedPost(string data, string id, bool fast = false)
        {
            var path = IndexPath(data, id);
            if (fast && !File.Exists(path + ".single-call"))
                throw new InvalidDataException("原帖没有有效的单次投递记录。");
            var workId = File.ReadAllText(path, Encoding.UTF8);
            if (!Regex.IsMatch(workId ?? "", @"\A[a-zA-Z0-9_-]{1,128}\z"))
                throw new InvalidDataException("唤醒任务编号无效。");
            var post = new WorkGroupLedger(data).ReadPost(workId, id);
            var dot = System.Linq.Enumerable.Single(post.Deliveries, d => d.Member == "Dot");
            RequireWakePost(post, dot);
            return post;
        }

        internal static object Resolve(string data, string id)
        {
            var post = ReadIndexedPost(data, id);
            var dot = System.Linq.Enumerable.Single(post.Deliveries, d => d.Member == "Dot");
            string args = post.WorkId + " " + post.Id;
            return new { post.Id, post.WorkId, post.DotWakeMode, Ticket = dot.Ticket,
                Claim = "--dot-group-claim " + args,
                Finish = "--dot-group-finish " + args + " <UTF8结果文件> [交付文件...]",
                Verify = "--conversation-group-post " + args };
        }

        private static void RequireWakePost(GroupPost post, GroupDelivery dot)
        {
            if (post == null || !WakeModeMatches(post) || String.IsNullOrEmpty(post.WorkId) || dot == null ||
                dot.Member != "Dot" || dot.Target != "task-dot:" + post.WorkId ||
                dot.Ticket != WorkGroupLedger.QueueKey(post, dot) || dot.State != "已登记")
                throw new InvalidDataException("只可唤醒已登记且已获授权的本任务 Dot 原单。");
        }

        private static bool WakeModeMatches(GroupPost post)
        {
            return post.DotWakeMode == Mode || (post.DotWakeMode == PilotMode && post.WorkId == WorkId &&
                !String.IsNullOrEmpty(post.LoopRootPostId)) || (post.DotWakeMode == LoopMode &&
                post.WorkId == WorkId && !String.IsNullOrEmpty(post.LoopRootPostId) &&
                !String.IsNullOrEmpty(post.LoopDotGrantId));
        }

        // The private installation's Slack relay is not part of the portable distribution.
        internal static string CreateNotice(GroupPost post, GroupDelivery dot)
        {
            throw new InvalidOperationException("公开版未配置专用中继。请使用本机队列。");
        }

        internal static string CreateFastNotice(GroupPost post, GroupDelivery dot, bool? useStagedCandidate = null)
        {
            return CreateNotice(post, dot);
        }

        internal sealed class WakeGate
        {
            public string Id { get; set; }
            public string WorkId { get; set; }
            public string Ticket { get; set; }
            public long Since { get; set; }
            public bool AttemptReserved { get; set; }
            public bool Acquired { get; set; }
            public string WakeStatus { get; set; }
        }

        internal static WakeGate RelayGate(WorkStore store, string id, bool arm)
        {
            var data = store.DirectoryPath;
            if (!Enabled(data)) throw new InvalidDataException("工作台唤醒开关已关闭。");
            var post = ReadIndexedPost(data, id, true);
            var row = System.Linq.Enumerable.Single(post.Deliveries, d => d.Member == "Dot");
            if (post.DotWakeMode == LoopMode)
                new UiReviewLoop(store).VerifyDotAuthorization(store, post.WorkId, post.Id);
            var pilot = post.DotWakeMode == PilotMode ? new UiCoordinationPilot(store) : null;
            if (pilot != null) pilot.WithDotChild(post, () => true);
            var dispatch = new DispatchQueue(store);
            var created = DateTimeOffset.Parse(post.CreatedAt, CultureInfo.InvariantCulture);
            long since = (long)Math.Floor((created.UtcDateTime - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds) - 60;
            string attempt = Path.Combine(data, "dot-codex-wake-attempts-v1", id + ".ref");
            Func<string> status = () => {
                var ticket = dispatch.DotTask(post.WorkId, row.Ticket);
                if (!DispatchQueue.IsTaskGroupDotRelay(ticket))
                    throw new InvalidDataException("此原帖未登记有效的 Dot 工单。");
                if (ticket.State == "完成") return "dot_already_completed";
                if (ticket.State == "处理中") return "dot_already_claimed";
                return ticket.State == DispatchQueue.Pending && PendingInbox.CanDispatch(PendingInbox.Read(data), ticket)
                    ? "ready" : "dot_not_pending";
            };
            var gate = new WakeGate {
                Id = id, WorkId = post.WorkId, Ticket = row.Ticket, Since = since,
                AttemptReserved = File.Exists(attempt), WakeStatus = status()
            };
            if (!arm || gate.WakeStatus != "ready") return gate;
            try
            {
                Func<bool> reserve = () => dispatch.ReserveTaskGroupDotWake(post.WorkId, row.Ticket, attempt);
                gate.Acquired = pilot != null ? pilot.WithDotChild(post, reserve) :
                    String.IsNullOrEmpty(post.LoopRootPostId) ? reserve() :
                    new UiReviewLoop(store).ReserveWakeForActiveStep(store, post, reserve);
            }
            catch (InvalidDataException)
            {
                gate.WakeStatus = status();
                if (gate.WakeStatus == "ready") throw;
            }
            gate.AttemptReserved = File.Exists(attempt);
            return gate;
        }
    }

    internal static class CodexDotWakeDelivery
    {
        internal static bool Send(WorkStore store, GroupPost post, GroupDelivery dot, out string detail)
        {
            var route = new Coordination(store).CodexRouteFor(CodexDotWake.WorkId);
            if (route == null || !CodexDotWake.Supports(CodexDotWake.WorkId, "codex://threads/" + route.ThreadId))
                throw new InvalidDataException("绑定的 Codex 对话已改变。");
            var relay = new CodexDesktopRelay(store);
            var entry = relay.StageDotWake(post);
            relay.AdvanceProgramWake(entry.Ticket, guide: true);
            detail = CodexDesktopRelay.DotWakeDetail(store.DirectoryPath, post, dot);
            return true;
        }
    }

    internal static class UiReviewLoopWake
    {
        internal static bool TryWake(WorkStore store, string workId, string postId)
        {
            return false;
        }
    }

    internal interface IDotWakeNotifier { void Notify(string localMessageId); }

    internal sealed class SlackDotWakeNotifier : IDotWakeNotifier
    {
        internal static readonly IDotWakeNotifier Current = new SlackDotWakeNotifier();
        private static readonly object Gate = new object();
        private static string latest = "尚无通知记录";
        private static readonly Regex Endpoint = new Regex(@"\Ahttps://hooks\.slack\.com/services/T[A-Z0-9]+/B[A-Z0-9]+/[A-Za-z0-9]+\z", RegexOptions.CultureInvariant);
        private static byte[] WakePayload()
        {
            string recipient = (Environment.GetEnvironmentVariable("DAILY_WORK_DESK_SLACK_DOT_MEMBER") ?? "").Trim();
            string text = Regex.IsMatch(recipient, @"\A[UW][A-Z0-9]{8,}\z", RegexOptions.CultureInvariant)
                ? "<@" + recipient + "> DWD-WAKE" : "DWD-WAKE";
            return Encoding.UTF8.GetBytes("{\"text\":\"" + text + "\"}");
        }
        private static string PathName { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DailyWorkDesk", "dot-slack-wake.dat"); } }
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
                    var payload = WakePayload(); request.ContentLength = payload.Length;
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


    // Text belongs to the local workbench, not to the Slack notifier or other members.
    internal static class TaskGroupDotNotice
    {
        internal const int Limit = 2000;
        internal const string DefaultText = "你是工作台T3code的中转站，用户请求中可能会提到需要你去执行的操作，如果有，按用户要求去做，如果没有，静默。";
        internal const string Separator = "\n\nDot 须知事项：\n";
        private static readonly object Gate = new object();
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static string NoticePath(string data) { return Path.Combine(data, "t3code-dot-notice.txt"); }
        internal static string Read(string data)
        {
            try { return File.ReadAllText(NoticePath(data), Utf8); }
            catch (FileNotFoundException) { return DefaultText; }
            catch (DirectoryNotFoundException) { return DefaultText; }
        }
        internal static void Save(string data, string value)
        {
            value = (value ?? "").Trim().Replace("\r\n", "\n").Replace("\r", "\n");
            if (value.Length > Limit) throw new InvalidDataException("Dot 须知事项最多 " + Limit + " 字。");
            lock (Gate)
            {
                Directory.CreateDirectory(data);
                string path = NoticePath(data), temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temp, value, Utf8);
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
        }
        internal static string Compose(string userBody, string notice)
        {
            return String.IsNullOrEmpty(notice) ? userBody : userBody + Separator + notice;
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

            p.Children.Add(row); p.Children.Add(status); redraw();
            var heading = FollowHeading("Dot 须知事项");
            heading.Margin = new Thickness(0, 22, 0, 0);
            p.Children.Add(heading);
            p.Children.Add(FollowText("保存后，T3code 新消息发给 Dot 时会在用户原文后附上这段。不会发给 Slack 或其他成员；留空保存即不附带。", "#526075"));
            var editor = new TextBox {
                Margin = new Thickness(0, 8, 0, 8), MinHeight = 96, MaxHeight = 150,
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxLength = TaskGroupDotNotice.Limit
            };
            AutomationProperties.SetName(editor, "Dot 须知事项");
            var noticeStatus = FollowText("", "#526075");
            bool loaded = true;
            try { editor.Text = TaskGroupDotNotice.Read(_services.DataDirectory); }
            catch (Exception) { loaded = false; noticeStatus.Text = "无法读取现有须知，未改动配置。"; }
            var noticeRow = new StackPanel { Orientation = Orientation.Horizontal };
            var saveNotice = MakeActionButton("保存须知", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            var resetNotice = MakeActionButton("恢复默认文本", "#FFFFFF", "#334155", "#CBD5E1");
            saveNotice.IsEnabled = resetNotice.IsEnabled = loaded && !_services.UsesDemoData;
            editor.IsReadOnly = !saveNotice.IsEnabled;
            saveNotice.Click += delegate {
                try {
                    TaskGroupDotNotice.Save(_services.DataDirectory, editor.Text);
                    editor.Text = TaskGroupDotNotice.Read(_services.DataDirectory);
                    noticeStatus.Text = "已保存，下次发送生效。";
                }
                catch (Exception) { noticeStatus.Text = "未能保存，原设置未变。"; }
            };
            resetNotice.Click += delegate {
                editor.Text = TaskGroupDotNotice.DefaultText;
                noticeStatus.Text = "已填入默认文本，点击「保存须知」后生效。";
            };
            noticeRow.Children.Add(saveNotice); noticeRow.Children.Add(resetNotice);
            p.Children.Add(editor); p.Children.Add(noticeRow); p.Children.Add(noticeStatus);
            return p;
        }
    }
}