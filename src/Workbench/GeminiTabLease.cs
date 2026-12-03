using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Threading;
using System.Web.Script.Serialization;
using System.Collections.Generic;

namespace DailyWorkDesk
{
    internal static class GeminiTabLease
    {
        // The resident browser command may still finish after its desktop caller exits.
        internal const int ProcessReclaimDelaySeconds = 30;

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

        private static bool PreviousBrowser(ChromeSession browser, string savedIdentity, DateTime written)
        {
            // Legacy records can only be set aside when the confirmed Chrome instance started later.
            return browser != null && (String.IsNullOrEmpty(savedIdentity) ? written < browser.Started :
                savedIdentity != browser.Identity) && browser.IsCurrent();
        }

        internal const string Guidance = "打开网页前，给本轮生成一个随机 GUID，用 --gemini-tab-acquire <DesignUrl> <GUID> 获取操作权。Allowed=false 时等待当前操作者交回。操作期间每隔数分钟用同一 GUID 续期，结束用 --gemini-tab-release <DesignUrl> <GUID> 交回。核对同一登录配置的整个 Chrome 窗口中是否已有该 URL，再检查当前 Playwright 连接；连接列表只显示本连接控制的标签。已有原页就复用，若原页在其他连接且无法接管则等待，不能另开副本。只在证实原页不存在时开一个。";
        internal static readonly string Recovery = "达到上述卡住标准或明确拒答时，按 gemini-single-tab-recovery 关闭原 URL 的故障标签并确认已关。再次检查整个登录配置，若还有该原对话就复用，否则只重开一个原 URL，跳过刷新。手动恢复每轮至多一次，工作台自动恢复每轮最多 " +
            ModelSettings.GeminiReconnectLimit + " 次，相邻两次至少间隔 " + ModelSettings.GeminiReconnectIntervalMinutes +
            " 分钟。核对历史、原消息、附件、回复和模型。已点击过发送但历史暂为空时，只读核对，禁止自动补发。";

        internal static string Inspect(WorkStore store, string target)
        {
            string path = LeasePath(store, ConversationId(target));
            try
            {
                var lease = ReadLease(path);
                if (lease == null) return "标签操作权空闲";
                if (!lease.Recorded) return "标签操作状态未核实";
                DateTime now = DateTime.UtcNow;
                if (lease.Expires <= now) return "标签锁已到期，可回收";
                if (PreviousBrowser(ReadChromeSession(store), lease.Browser, lease.Written))
                    return "标签锁属于先前的 Chrome 实例，可回收";
                if (lease.ProcessExited())
                    return "持有进程 PID " + lease.ProcessId + " 已退出，" + (lease.ExitObserved == default(DateTime) ?
                        "可开始回收等待期" : lease.DrainUntil <= now ? "可回收" :
                        "等待至 " + BeijingTime(lease.DrainUntil) + "（北京时间）再回收");
                return (lease.ProcessId > 0 ? "标签由工作台进程 PID " + lease.ProcessId + " 持有" : "有标签锁，持有进程未登记") +
                    "，预计 " + BeijingTime(lease.Expires) + " 到期（北京时间）";
            }
            catch (IOException) { return "标签操作状态暂不可读取"; }
            catch (UnauthorizedAccessException) { return "标签操作状态暂不可读取"; }
        }

        private sealed class Lease
        {
            internal string Owner, Browser;
            internal bool Recorded;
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
                            if (SharedConversation.TryBeijingTime(reader.ReadLine(), out observed))
                                lease.ExitObserved = observed.UtcDateTime;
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
                    if (lease.ExitObserved != default(DateTime)) lines.Add(lease.ExitObserved.ToString("o", CultureInfo.InvariantCulture));
                }
                File.WriteAllLines(temporary, lines);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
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
                if (lease.Expires > now && !PreviousBrowser(ReadChromeSession(store), lease.Browser, lease.Written) &&
                    !ExitedProcessCanBeReclaimed(path, lease, now)) return false;
                File.Delete(path);
                return true;
            });
        }

        internal static object Run(WorkStore store, string target, string owner, bool release, bool processScoped = false)
        {
            string url = Coordination.NormalizeWebUrl("Gemini", target);
            Guid token;
            if (url == null || !Guid.TryParseExact(owner, "D", out token) || token == Guid.Empty)
                throw new InvalidDataException("需要 Gemini 原对话链接和有效的操作 GUID。");
            string id = ConversationId(url);
            string path = LeasePath(store, id);
            string ownerId = token.ToString("D");
            return WithGate<object>(store, id, () => {
                var lease = ReadLease(path);
                DateTime now = DateTime.UtcNow;
                bool active = lease != null && lease.Recorded && lease.Expires > now;
                bool sameOwner = lease != null && lease.Recorded && lease.Owner == ownerId;
                var browser = release ? null : ReadChromeSession(store);
                bool allowed = release ? sameOwner : !active || sameOwner || PreviousBrowser(browser, lease.Browser, lease.Written) ||
                    (ExitedProcessCanBeReclaimed(path, lease, now) && ModelSettings.Read(store.DirectoryPath).AutoReclaimGeminiProcessLock);
                if (allowed)
                {
                    if (release) File.Delete(path);
                    else
                    {
                        var replacement = new Lease { Owner = ownerId, Expires = now.AddMinutes(15), Browser = browser == null ? null : browser.Identity };
                        if (processScoped)
                        {
                            using (var process = Process.GetCurrentProcess())
                            {
                                replacement.ProcessId = process.Id;
                                replacement.ProcessStart = process.StartTime.ToUniversalTime().Ticks;
                            }
                        }
                        WriteLease(path, replacement);
                    }
                }
                return new { Allowed = allowed, DesignUrl = url, Status = allowed ? (release ? "已交回" : "已取得操作权") : "已有操作者" };
            });
        }
    }
}
