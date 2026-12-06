using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Collections.Generic;

namespace DailyWorkDesk
{
    internal static class GeminiTabLease
    {
        // The resident browser command may still finish after its desktop caller exits.
        internal const int ProcessReclaimDelaySeconds = 30;
        internal const int DailyOpenWaitSeconds = 75;
        internal const string DailyOpen = "主动打开原对话";
        internal const string BackgroundRead = "后台归集或协作回传";
        internal const string Delivery = "消息投递或回执核对";
        internal const string ReceiptCheck = "过期请求只读核对回执";
        internal const string RecoveryUse = "恢复绑定原对话";
        internal const string ModelSelection = "应用网页设置";
        internal const string Waiting = "等待绑定原页操作权";
        internal const string Available = "标签操作权空闲";

        private sealed class ChromeSession
        {
            internal string Identity;
            internal DateTime Started;
            internal Uri Endpoint;

            internal bool IsCurrent()
            {
                try
                {
                    var request = (HttpWebRequest)WebRequest.Create(Endpoint);
                    request.Proxy = null;
                    request.AllowAutoRedirect = false;
                    request.Timeout = request.ReadWriteTimeout = 1500;
                    using (var response = request.GetResponse())
                    using (var reader = new StreamReader(response.GetResponseStream()))
                    {
                        var fields = new JavaScriptSerializer { MaxJsonLength = 8192 }
                            .Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
                        object endpoint;
                        return fields != null && fields.TryGetValue("webSocketDebuggerUrl", out endpoint) &&
                            Equals(endpoint, "ws://" + Endpoint.Authority + Identity);
                    }
                }
                catch (IOException) { return false; }
                catch (WebException) { return false; }
                catch (ArgumentException) { return false; }
                catch (InvalidOperationException) { return false; }
            }
        }

        private static ChromeSession ReadChromeSession(WorkStore store)
        {
            if (store.IsDemo) return null;
            var profile = new ConversationWorker(store).BrowserProfile("Gemini");
            if (!Directory.Exists(profile) || ConversationWorker.IsDefaultChrome(profile)) return null;
            var marker = Path.Combine(profile, "DevToolsActivePort");
            try
            {
                using (var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                {
                    var started = File.GetLastWriteTimeUtc(marker);
                    int port;
                    if (!Int32.TryParse(reader.ReadLine(), NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
                        port < 1 || port > 65535) return null;
                    var identity = reader.ReadLine();
                    const string prefix = "/devtools/browser/";
                    Guid instance;
                    if (identity == null || !identity.StartsWith(prefix, StringComparison.Ordinal) ||
                        !Guid.TryParseExact(identity.Substring(prefix.Length), "D", out instance) ||
                        File.GetLastWriteTimeUtc(marker) != started) return null;
                    return new ChromeSession { Identity = identity, Started = started,
                        Endpoint = new Uri("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/json/version") };
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static bool PreviousBrowser(ChromeSession browser, Lease lease)
        {
            return browser != null && lease.ProcessExited() && !String.IsNullOrEmpty(lease.Browser) &&
                lease.Browser != browser.Identity && lease.Written < browser.Started && browser.IsCurrent();
        }

        internal const string Guidance = "打开网页前，给本轮生成一个随机 GUID，用 --gemini-tab-acquire <DesignUrl> <GUID> 获取操作权。Allowed=false 时等待当前操作者交回。操作期间每隔数分钟用同一 GUID 续期，结束用 --gemini-tab-release <DesignUrl> <GUID> 交回。核对同一登录配置的整个 Chrome 窗口中是否已有该 URL，再检查当前 Playwright 连接；连接列表只显示本连接控制的标签。已有原页就复用，若原页在其他连接且无法接管则等待，不能另开副本。只在证实原页不存在时开一个。";
        internal static string Recovery(WorkStore store)
        {
            var config = ModelSettings.Read(store.DirectoryPath);
            return "达到卡住标准或明确拒答时，按 gemini-single-tab-recovery 关闭原 URL 的故障标签并确认已关。再次检查整个登录配置，已有同一原对话则复用，否则只重开一个原 URL。手动恢复每轮至多一次，当前设置允许每轮自动恢复 " +
                config.GeminiRecoveryLimit + " 次，相邻两次至少间隔 " + config.GeminiRecoveryInterval +
                " 分钟。核对历史、原消息、附件、回复和模型。已点击发送但历史暂为空时保留领取，仅核对原页。";
        }

        internal static string Inspect(WorkStore store, string target, bool daily = false)
        {
            string path = LeasePath(store, ConversationId(target));
            try
            {
                var lease = ReadLease(path);
                if (lease == null) return Available;
                if (lease.Recorded && lease.Expires > DateTime.UtcNow && !daily && !lease.Daily &&
                    PreviousBrowser(ReadChromeSession(store), lease))
                    return "标签锁属于先前的 Chrome 实例，可回收";
                return Describe(lease, DateTime.UtcNow);
            }
            catch (IOException) { return "标签操作状态暂不可读取"; }
            catch (UnauthorizedAccessException) { return "标签操作状态暂不可读取"; }
        }

        private sealed class Lease
        {
            internal string Owner, Browser, Family, Purpose;
            internal bool Recorded, Daily;
            internal DateTime Expires, Written, ExitObserved;
            internal int ProcessId;
            internal long ProcessStart;
            internal DateTime DrainUntil { get { return ExitObserved == default(DateTime) ? DateTime.MaxValue : ExitObserved.AddSeconds(ProcessReclaimDelaySeconds); } }

            internal bool ProcessExited()
            {
                if (ProcessId <= 0) return false;
                try
                {
                    using (var process = Process.GetProcessById(ProcessId))
                        return process.HasExited || process.StartTime.ToUniversalTime().Ticks != ProcessStart;
                }
                catch (ArgumentException) { return true; }
                catch (InvalidOperationException) { return true; }
                catch (Win32Exception) { return false; }
            }
        }

        private static Lease ReadLease(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                {
                    var lease = new Lease { Written = File.GetLastWriteTimeUtc(path), Owner = reader.ReadLine() };
                    DateTimeOffset expires;
                    Guid owner;
                    string deadline = reader.ReadLine();
                    lease.Recorded = SharedConversation.TryBeijingTime(deadline, out expires) &&
                        Guid.TryParseExact(lease.Owner, "D", out owner) && owner != Guid.Empty;
                    lease.Expires = expires.UtcDateTime;
                    lease.Browser = reader.ReadLine();
                    var process = reader.ReadLine();
                    if (process != null)
                    {
                        string[] parts = process.Split(':');
                        int pid;
                        long start;
                        if (parts.Length == 2 && Int32.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out pid) && pid > 0 &&
                            Int64.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out start) && start > 0)
                        {
                            lease.ProcessId = pid;
                            lease.ProcessStart = start;
                            DateTimeOffset observed;
                            var marker = reader.ReadLine();
                            if (SharedConversation.TryBeijingTime(marker, out observed))
                                lease.ExitObserved = observed.UtcDateTime;
                            var metadata = reader.ReadLine();
                            if (metadata != null)
                            {
                                var fields = metadata.Split('\t');
                                if (fields.Length == 4 && fields[0] == "dwd-v2" && (fields[1] == "daily" || fields[1] == "dedicated"))
                                {
                                    lease.Daily = fields[1] == "daily";
                                    lease.Family = fields[2];
                                    lease.Purpose = fields[3];
                                }
                            }
                        }
                    }
                    return lease;
                }
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static string BeijingTime(DateTime utc)
        {
            return new DateTimeOffset(utc, TimeSpan.Zero).ToOffset(TimeSpan.FromHours(8)).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        private static string ConversationId(string target)
        {
            string url = Coordination.NormalizeWebUrl("Gemini", target);
            if (url == null) throw new InvalidDataException("需要绑定的 Gemini 原对话链接。");
            return new Uri(url).Segments[2].TrimEnd('/');
        }

        private static string LeasePath(WorkStore store, string id)
        {
            return Path.Combine(store.DirectoryPath, "shared-conversations", "gemini-tab-leases", id + ".txt");
        }

        private static void WriteLease(string path, Lease lease)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + lease.Owner + ".tmp";
            try
            {
                var lines = new List<string> { lease.Owner, lease.Expires.ToString("o", CultureInfo.InvariantCulture) };
                if (lease.Browser != null || lease.ProcessId > 0) lines.Add(lease.Browser ?? "");
                if (lease.ProcessId > 0)
                {
                    lines.Add(lease.ProcessId.ToString(CultureInfo.InvariantCulture) + ":" +
                        lease.ProcessStart.ToString(CultureInfo.InvariantCulture));
                    if (lease.ExitObserved != default(DateTime) || lease.Purpose != null)
                        lines.Add(lease.ExitObserved == default(DateTime) ? "" : lease.ExitObserved.ToString("o", CultureInfo.InvariantCulture));
                    if (lease.Purpose != null)
                        lines.Add("dwd-v2\t" + (lease.Daily ? "daily" : "dedicated") + "\t" + lease.Family + "\t" + lease.Purpose);
                }
                File.WriteAllLines(temporary, lines);
                SharedConversation.RetrySharingViolation(() => {
                    if (File.Exists(path)) File.Replace(temporary, path, null);
                    else File.Move(temporary, path);
                    return true;
                });
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static string Describe(Lease lease, DateTime now)
        {
            if (!lease.Recorded) return "标签操作状态未核实";
            if (lease.Expires <= now) return "标签锁已到期，可回收";
            if (lease.ProcessExited())
                return "持有进程 PID " + lease.ProcessId + " 已退出，" + (lease.ExitObserved == default(DateTime) ?
                    "确认退出后等候 30 秒回收" : lease.DrainUntil <= now ? "可回收" :
                    "等待至 " + BeijingTime(lease.DrainUntil) + "（北京时间）再回收");
            return (lease.ProcessId > 0 ? "标签由工作台进程 PID " + lease.ProcessId + " 持有" : "有标签锁，持有进程未登记") +
                (lease.Purpose == null ? "，用途未登记" : " · " + (lease.Daily ? "日常 Chrome" : "专用 Chrome") + " · " + lease.Purpose) +
                "，锁到期 " + BeijingTime(lease.Expires) + "（北京），剩余 " + Math.Ceiling((lease.Expires - now).TotalSeconds) + " 秒";
        }

        private static string Family(WorkStore store)
        {
            var key = Path.GetFullPath(store.DirectoryPath).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant() + "\n" +
                Path.GetFullPath(store.CommandExecutable).ToUpperInvariant() + "\n" +
                Path.GetFullPath(ConversationWorker.DailyChromeProfile()).ToUpperInvariant() + "\nDefault";
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", "");
        }

        private static Mutex DailyOpenGate(WorkStore store, string id)
        {
            return new Mutex(false, @"Local\DailyWorkDesk.GeminiDailyOpen." + Family(store) + "." + id);
        }

        private static bool TryEnter(Mutex gate)
        {
            try { return gate.WaitOne(0); }
            catch (AbandonedMutexException) { return true; }
        }

        private static bool DailyOpenWaiting(WorkStore store, string id)
        {
            using (var gate = DailyOpenGate(store, id))
            {
                if (!TryEnter(gate)) return true;
                gate.ReleaseMutex();
                return false;
            }
        }

        private static void RecordEvent(string path, string action, string purpose, Lease holder, string reason = null)
        {
            try
            {
                var history = Path.ChangeExtension(path, ".events.jsonl");
                Directory.CreateDirectory(Path.GetDirectoryName(history));
                var file = new FileInfo(history);
                if (file.Exists && file.Length >= 512 * 1024)
                {
                    var previous = history + ".previous";
                    if (File.Exists(previous)) File.Replace(history, previous, null);
                    else File.Move(history, previous);
                }
                var text = new JavaScriptSerializer().Serialize(new { At = WorkStore.Now.ToString("o"), Action = action,
                    Purpose = purpose, HolderPid = holder == null || holder.ProcessId == 0 ? (int?)null : holder.ProcessId,
                    HolderPurpose = holder == null ? null : holder.Purpose, Reason = reason });
                File.AppendAllText(history, text + Environment.NewLine, new UTF8Encoding(false));
            }
            catch (IOException error) { Program.LogRuntimeFailure(error); }
            catch (UnauthorizedAccessException error) { Program.LogRuntimeFailure(error); }
        }

        private static bool ExitedProcessCanBeReclaimed(string path, Lease lease, DateTime now)
        {
            if (!lease.ProcessExited()) return false;
            if (lease.ExitObserved == default(DateTime))
            {
                lease.ExitObserved = now;
                WriteLease(path, lease);
            }
            return lease.DrainUntil <= now;
        }

        private static bool RemoveLease(string path)
        {
            return SharedConversation.RetrySharingViolation(() => {
                File.Delete(path);
                return true;
            });
        }

        private static T WithGate<T>(WorkStore store, string id, Func<T> action)
        {
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.GeminiTab." + id + (store.IsDemo ? ".Demo" : "")))
            {
                bool entered;
                try { entered = gate.WaitOne(TimeSpan.FromSeconds(5)); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered) throw new IOException("Gemini 标签操作权正在更新，请稍后重试。");
                try { return action(); }
                finally { gate.ReleaseMutex(); }
            }
        }

        internal static bool Reclaim(WorkStore store, string target)
        {
            string id = ConversationId(target);
            string path = LeasePath(store, id);
            return WithGate(store, id, () => {
                var lease = ReadLease(path);
                if (lease == null || !lease.Recorded) return false;
                DateTime now = DateTime.UtcNow;
                if (lease.Expires > now && (lease.Daily || !PreviousBrowser(ReadChromeSession(store), lease)) &&
                    !ExitedProcessCanBeReclaimed(path, lease, now)) return false;
                RemoveLease(path);
                RecordEvent(path, "回收", "手动回收", lease);
                return true;
            });
        }

        internal sealed class Result
        {
            public bool Allowed { get; set; }
            public string DesignUrl { get; set; }
            public string Status { get; set; }
            public string Detail { get; set; }
            internal bool CanWaitForHolder;
        }

        internal static void OpenDailyWhenAvailable(WorkStore store, string target, Func<bool> stillBound, Action open,
            int waitSeconds = DailyOpenWaitSeconds, string purpose = DailyOpen)
        {
            string id = ConversationId(target);
            using (var reservation = DailyOpenGate(store, id))
            {
                if (!TryEnter(reservation)) throw new IOException("本工作台已有打开请求，正在等候同一原对话。" + Inspect(store, target, true));
                try
                {
                    var token = Guid.NewGuid().ToString("D");
                    var clock = Stopwatch.StartNew();
                    bool firstAttempt = true;
                    Result result;
                    do
                    {
                        if (!stillBound()) throw new IOException("工作绑定或 Chrome 通道已更新，请核对后重试。");
                        result = Run(store, target, token, false, processScoped: true, purpose: purpose, daily: true,
                            logRefusal: firstAttempt);
                        firstAttempt = false;
                        if (result.Allowed)
                        {
                            try
                            {
                                if (!stillBound()) throw new IOException("工作绑定或 Chrome 通道已更新，请核对后重试。");
                                open();
                                return;
                            }
                            finally { Run(store, target, token, true); }
                        }
                        if (!result.CanWaitForHolder)
                            throw new IOException("当前操作者未交回标签，请在交回后重试。" + result.Detail);
                        int remaining = waitSeconds * 1000 - (int)clock.ElapsedMilliseconds;
                        if (remaining <= 0) break;
                        Thread.Sleep(Math.Min(250, remaining));
                    } while (clock.Elapsed.TotalSeconds < waitSeconds);
                    WithGate(store, id, () => {
                        RecordEvent(LeasePath(store, id), "等待到期", purpose, ReadLease(LeasePath(store, id)), "后台操作仍未交回");
                        return false;
                    });
                    throw new IOException("已等待 " + waitSeconds + " 秒。本工作台后台操作仍在使用原对话，待其交回后可再打开。" + result.Detail);
                }
                finally { reservation.ReleaseMutex(); }
            }
        }

        internal static Result Run(WorkStore store, string target, string owner, bool release, bool processScoped = false,
            string purpose = null, bool daily = false, bool background = false, bool logRefusal = true)
        {
            string url = Coordination.NormalizeWebUrl("Gemini", target);
            Guid token;
            if (url == null || !Guid.TryParseExact(owner, "D", out token) || token == Guid.Empty)
                throw new InvalidDataException("需要 Gemini 原对话链接和有效的操作 GUID。");
            string id = ConversationId(url);
            string path = LeasePath(store, id);
            string ownerId = token.ToString("D");
            return WithGate(store, id, () => {
                var lease = ReadLease(path);
                DateTime now = DateTime.UtcNow;
                bool active = lease != null && lease.Recorded && lease.Expires > now;
                bool sameOwner = lease != null && lease.Recorded && lease.Owner == ownerId;
                // Daily Chrome and dedicated Chrome can have independent browser identities.
                var browser = release || daily || (lease != null && lease.Daily) ? null : ReadChromeSession(store);
                bool yieldToOpen = !release && !sameOwner && daily && background && DailyOpenWaiting(store, id);
                bool allowed = release ? sameOwner : !yieldToOpen && (!active || sameOwner || PreviousBrowser(browser, lease) ||
                    (ExitedProcessCanBeReclaimed(path, lease, now) && ModelSettings.Read(store.DirectoryPath).AutoReclaimGeminiProcessLock));
                string family = processScoped && purpose != null ? Family(store) : null;
                if (allowed)
                {
                    if (release)
                    {
                        RemoveLease(path);
                        RecordEvent(path, "释放", lease.Purpose, lease);
                    }
                    else
                    {
                        var replacement = new Lease { Owner = ownerId, Expires = now.AddMinutes(15), Browser = browser == null ? null : browser.Identity,
                            Purpose = purpose, Family = family, Daily = daily };
                        if (processScoped)
                        {
                            using (var process = Process.GetCurrentProcess())
                            {
                                replacement.ProcessId = process.Id;
                                replacement.ProcessStart = process.StartTime.ToUniversalTime().Ticks;
                            }
                        }
                        WriteLease(path, replacement);
                        RecordEvent(path, sameOwner ? "续期" : "获取", purpose, replacement,
                            !sameOwner && lease != null ? Describe(lease, now) : null);
                    }
                }
                string detail = allowed ? null : yieldToOpen ? "已有主动打开请求，后台将在交回后再获取操作权。" :
                    lease == null ? "没有可交回的标签锁" : Describe(lease, now);
                if (!allowed && logRefusal) RecordEvent(path, "拒绝", purpose, lease, detail);
                return new Result { Allowed = allowed, DesignUrl = url, Status = allowed ? (release ? "已交回" : "已取得操作权") : "已有操作者",
                    Detail = detail, CanWaitForHolder = active && daily && lease.Daily && family != null && lease.Family == family &&
                        lease.ProcessId > 0 && lease.Purpose != DailyOpen };
            });
        }
    }
}
