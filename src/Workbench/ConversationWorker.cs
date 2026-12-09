using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed partial class ConversationWorker
    {
        private readonly WorkStore work;
        private readonly SharedConversation chat;
        private readonly Coordination coordination;
        private readonly Dictionary<string, string> sessionFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> subagentNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> revisions = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> browserRetry = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> expiredReceiptByBinding = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> expiredReceiptByRequest = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue, RecursionLimit = 65 };
        private readonly ConcurrentDictionary<string, HashSet<string>> nativeNotices = new ConcurrentDictionary<string, HashSet<string>>();
        private readonly string codex;
        private Process browserReader;
        private string browserReaderKey;
        private readonly Dictionary<string, Task> geminiNotifications = new Dictionary<string, Task>(StringComparer.Ordinal);
        private DateTime nextGeminiRestore;
        private const string ConfigVariable = "DAILY_WORK_DESK_MCP_CONFIG";
        internal const string BrowserProfileVariable = "DAILY_WORK_DESK_BACKGROUND_PROFILE";
        private const string StartupName = "DailyWorkDeskSharedConversation";
        private const string WorkerArgument = "--conversation-worker";
        private const int BoundReplyObservationConcurrency = 3;
        // The DeepSeek web lane is a single-slot queue (maxsize=1) and handles each request
        // serially with a ~24s deadline. Three concurrent polls every 4s overflow that slot,
        // so this work's turn always loses with browser-session-busy. Observe DeepSeek with a
        // dedicated single poll and a longer cadence; Gemini keeps its existing concurrency.
        private const int DeepSeekObservationConcurrency = 1;
        private const int DeepSeekObservationIntervalSeconds = 6;

        internal ConversationWorker(WorkStore work)
        {
            this.work = work;
            coordination = new Coordination(work);
            chat = new SharedConversation(work, coordination, new DispatchQueue(work));
            codex = work.IsDemo ? Path.Combine(work.DirectoryPath, "codex-fixtures") :
                Environment.GetEnvironmentVariable("CODEX_HOME") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        }

        internal static void StartOnOpen(WorkStore work)
        {
            if (BackgroundEnabled(work)) Task.Run(() => TryCollect(() => StartBackground(work, false)));
        }

        private static string BackgroundMarker(WorkStore work)
        {
            return Path.Combine(work.DirectoryPath, "shared-conversations", "background.enabled");
        }

        internal static bool BackgroundEnabled(WorkStore work)
        {
            return !work.IsDemo && File.Exists(BackgroundMarker(work));
        }

        internal static void Enable(WorkStore work, bool startWithWindows = false)
        {
            if (work.IsDemo) return;
            string marker = BackgroundMarker(work);
            Directory.CreateDirectory(Path.GetDirectoryName(marker));
            File.WriteAllText(marker, "enabled\n", new UTF8Encoding(false));
            StartBackground(work, startWithWindows);
        }

        internal static void Disable(WorkStore work)
        {
            if (work.IsDemo) return;
            File.Delete(BackgroundMarker(work));
            using (var startup = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
            {
                if (startup != null && String.Equals(startup.GetValue(StartupName) as string,
                    Quote(work.CommandExecutable) + " " + WorkerArgument, StringComparison.OrdinalIgnoreCase))
                    startup.DeleteValue(StartupName, false);
            }
        }

        private static void StartBackground(WorkStore work, bool startWithWindows)
        {
            string configuration = Environment.GetEnvironmentVariable(ConfigVariable);
            if (!String.IsNullOrWhiteSpace(configuration) && File.Exists(configuration))
            {
                string directory = Path.Combine(work.DirectoryPath, "shared-conversations");
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "mcp-config.path"), configuration, new UTF8Encoding(false));
            }
            string profile = Environment.GetEnvironmentVariable(BrowserProfileVariable);
            if (!String.IsNullOrWhiteSpace(profile) && Directory.Exists(profile))
            {
                string directory = Path.Combine(work.DirectoryPath, "shared-conversations");
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "background-profile.path"), profile, new UTF8Encoding(false));
            }
            if (startWithWindows)
            {
                using (var startup = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (startup == null) throw new IOException("无法登记本机后台归集启动项。");
                    startup.SetValue(StartupName, Quote(work.CommandExecutable) + " " + WorkerArgument, RegistryValueKind.String);
                }
            }
            using (var process = Process.Start(new ProcessStartInfo(work.CommandExecutable, WorkerArgument) {
                UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(work.CommandExecutable)
            })) { }
        }

        internal static bool HasWorkerRegistration(string command)
        {
            const string suffix = "\" " + WorkerArgument;
            return command != null && command.Length > suffix.Length + 1 && command[0] == '"' &&
                command.EndsWith(suffix, StringComparison.Ordinal) &&
                File.Exists(command.Substring(1, command.Length - suffix.Length - 1));
        }

        private static string Quote(string value) { return "\"" + value + "\""; }

        internal int Run(bool once)
        {
            string key;
            using (var hash = SHA256.Create())
                key = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(work.DirectoryPath.ToUpperInvariant()))).Replace("-", "");
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.ConversationWorker." + key))
            {
                bool own;
                try { own = gate.WaitOne(0); } catch (AbandonedMutexException) { own = true; }
                if (!own) return 0;
                try
                {
                    if (once)
                    {
                        Sweep(true, true, true, CancellationToken.None);
                        if (!work.IsDemo && !UsesMemberChrome(work))
                            foreach (var item in work.Read(WorkStore.Now.Date).Work)
                            {
                                TryCollect(() => ReadGeminiReplies(item.WorkId, chat.GeminiFirstBoundUrlForSettings(item.WorkId)));
                                TryCollect(() => ReadDeepSeekHistory(item.WorkId, BoundDeepSeekHistoryTarget(item.WorkId)));
                            }
                        return 0;
                    }
                    using (var stop = new CancellationTokenSource())
                    {
                        // A changing Codex transcript can take several passes to collect. Give the
                        // browser its own worker and reader so that collection never gates sending.
                        var browserWorker = new ConversationWorker(work);
                        var browser = Task.Factory.StartNew(() => browserWorker.PollBrowser(stop.Token, false),
                            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        var directWorker = new ConversationWorker(work);
                        var direct = work.IsDemo ? Task.FromResult(0) :
                            Task.Factory.StartNew(() => directWorker.PollBrowser(stop.Token, true),
                                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        var deepSeekWorker = new ConversationWorker(work);
                        var deepSeek = work.IsDemo ? Task.FromResult(0) :
                            Task.Factory.StartNew(() => deepSeekWorker.PollDeepSeekDirect(stop.Token),
                                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        var gemini = work.IsDemo ? Task.FromResult(0) :
                            Task.Factory.StartNew(() => PollBoundReplies(stop.Token, false),
                                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        var deepSeekHistory = work.IsDemo ? Task.FromResult(0) :
                            Task.Factory.StartNew(() => PollBoundReplies(stop.Token, true),
                                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        var buddy = WorkBuddyHistory.Listen(work, stop.Token);
                        var buddyDelivery = WorkBuddyDelivery.Listen(work, stop.Token);
                        var buddyReview = work.IsDemo ? Task.FromResult(0) :
                            Task.Factory.StartNew(() => PollWorkBuddyDispatch(stop.Token), CancellationToken.None,
                                TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        var guidance = work.IsDemo ? Task.FromResult(0) : Task.Factory.StartNew(() => {
                            var routing = new Coordination(work);
                            while (!stop.IsCancellationRequested)
                            {
                                TryCollect(routing.FollowQueuedGuidance);
                                TryCollect(() => FollowListenerGuidance(routing, stop.Token));
                                stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(4));
                            }
                        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        var dot = work.IsDemo ? Task.FromResult(0) :
                            Task.Factory.StartNew(() => PollDotWorkbench(stop.Token), CancellationToken.None,
                                TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        try
                        {
                            while (true)
                            {
                                Sweep(true, false, false, stop.Token);
                                Thread.Sleep(TimeSpan.FromSeconds(4));
                            }
                        }
                        finally
                        {
                            stop.Cancel();
                            browser.GetAwaiter().GetResult();
                            direct.GetAwaiter().GetResult();
                            deepSeek.GetAwaiter().GetResult();
                            gemini.GetAwaiter().GetResult();
                            deepSeekHistory.GetAwaiter().GetResult();
                            buddy.GetAwaiter().GetResult();
                            buddyDelivery.GetAwaiter().GetResult();
                            buddyReview.GetAwaiter().GetResult();
                            guidance.GetAwaiter().GetResult();
                            dot.GetAwaiter().GetResult();
                        }
                    }
                }
                finally
                {
                    StopBrowserReader();
                    gate.ReleaseMutex();
                }
            }
        }

        private void PollWorkBuddyDispatch(CancellationToken stop)
        {
            string previous = null;
            while (!stop.IsCancellationRequested)
            {
                TryCollect(() => {
                    var active = work.Read(WorkStore.Now.Date).Work.Select(item => item.WorkId)
                        .OrderBy(id => id, StringComparer.Ordinal).ToList();
                    foreach (var id in active.Where(id => StringComparer.Ordinal.Compare(id, previous) > 0)
                        .Concat(active.Where(id => StringComparer.Ordinal.Compare(id, previous) <= 0)))
                    {
                        if (stop.IsCancellationRequested) return;
                        bool processed = false;
                        TryCollect(() => { processed = chat.ProcessWorkBuddyDispatch(id); });
                        if (!processed) continue;
                        previous = id;
                        break;
                    }
                });
                stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(4));
            }
        }

        private void PollDotWorkbench(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                var delay = TimeSpan.FromSeconds(15);
                TryCollect(() => {
                    if (DotWorkbench.UntilNextScan(work.DirectoryPath) == TimeSpan.Zero)
                        DotWorkbench.Scan(work, onlyIfDue: true);
                    var until = DotWorkbench.UntilNextScan(work.DirectoryPath);
                    if (until > TimeSpan.Zero) delay = until;
                });
                stop.WaitHandle.WaitOne(delay);
            }
        }

        private void FollowListenerGuidance(Coordination routing, CancellationToken stop)
        {
            var empty = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in work.Read(WorkStore.Now.Date).Work)
            {
                if (stop.IsCancellationRequested) break;
                TryCollect(() => {
                    var route = routing.CodexRouteFor(item.WorkId);
                    if (route == null) return;
                    string target = "codex://threads/" + route.ThreadId;
                    HashSet<string> observed;
                    nativeNotices.TryGetValue(item.WorkId + "|" + target, out observed);
                    chat.FollowBoundQueue(item.WorkId, target, observed ?? empty);
                });
            }
        }

        private void PollBrowser(CancellationToken stop, bool direct)
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    TryCollect(() => Sweep(false, direct, !direct, stop, collectGemini: UsesMemberChrome(work)));
                    stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(direct ? 4 : 20));
                }
            }
            finally { StopBrowserReader(); }
        }

        private sealed class BoundReplyPoll
        {
            internal ConversationWorker Worker;
            internal string WorkId;
            internal Task Reading = Task.FromResult(0);
        }

        private void PollBoundReplies(CancellationToken stop, bool deepSeek)
        {
            int concurrency = deepSeek ? DeepSeekObservationConcurrency : BoundReplyObservationConcurrency;
            var polls = Enumerable.Range(0, concurrency)
                .Select(_ => new BoundReplyPoll { Worker = new ConversationWorker(work) }).ToArray();
            int cursor = 0;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    TryCollect(() => {
                        if (!deepSeek && UsesMemberChrome(work))
                        {
                            foreach (var poll in polls.Where(p => p.Reading.IsCompleted)) poll.Worker.StopBrowserReader();
                            return;
                        }
                        if (deepSeek && HasPendingDeepSeekPrepare())
                        {
                            // A pending prepare shares the one broker lane with history polling.
                            // Hold the history connection back so it cannot starve the prepare with
                            // browser-session-busy. Clicked/awaiting-receipt rows are not pending
                            // prepares, so receipt collection keeps running.
                            foreach (var poll in polls.Where(p => p.Reading.IsCompleted)) poll.Worker.StopBrowserReader();
                            return;
                        }
                        var active = new List<KeyValuePair<string, string>>();
                        foreach (var item in work.Read(WorkStore.Now.Date).Work.OrderBy(x => x.WorkId, StringComparer.Ordinal))
                            TryCollect(() => {
                                var id = item.WorkId;
                                var target = deepSeek ? BoundDeepSeekHistoryTarget(id) : chat.GeminiFirstBoundUrlForSettings(id);
                                if (target != null) active.Add(new KeyValuePair<string, string>(id, target));
                            });
                        if (active.Count == 0)
                        {
                            foreach (var poll in polls.Where(p => p.Reading.IsCompleted)) poll.Worker.StopBrowserReader();
                            return;
                        }
                        var running = new HashSet<string>(polls.Where(p => !p.Reading.IsCompleted).Select(p => p.WorkId), StringComparer.Ordinal);
                        foreach (var poll in polls.Where(p => p.Reading.IsCompleted))
                        {
                            for (int attempts = 0; attempts < active.Count; ++attempts)
                            {
                                cursor %= active.Count;
                                var next = active[cursor++];
                                if (!running.Add(next.Key)) continue;
                                poll.WorkId = next.Key;
                                poll.Reading = Task.Run(() => TryCollect(() => {
                                    if (deepSeek)
                                        poll.Worker.ReadDeepSeekHistory(next.Key, next.Value);
                                    else
                                    {
                                        poll.Worker.chat.RefreshGeminiListenerState(next.Key);
                                        poll.Worker.ReadGeminiReplies(next.Key, next.Value);
                                    }
                                }));
                                break;
                            }
                        }
                    });
                    stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(
                        deepSeek ? DeepSeekObservationIntervalSeconds : 4));
                }
            }
            finally
            {
                foreach (var poll in polls)
                {
                    try { poll.Reading.GetAwaiter().GetResult(); }
                    finally { poll.Worker.StopBrowserReader(); }
                }
            }
        }

        private void Sweep(bool includeCodex, bool includeDirect, bool includeBrowser, CancellationToken stop, bool collectGemini = true)
        {
            List<WorkEvent> active;
            try { active = work.Read(WorkStore.Now.Date).Work.ToList(); }
            catch (IOException ex) { Program.LogRuntimeFailure(ex); return; }
            catch (InvalidDataException ex) { Program.LogRuntimeFailure(ex); return; }
            catch (InvalidOperationException ex) { Program.LogRuntimeFailure(ex); return; }
            catch (UnauthorizedAccessException ex) { Program.LogRuntimeFailure(ex); return; }
            var directQueue = new List<RequestItem>();
            var directSends = new HashSet<string>(StringComparer.Ordinal);
            if ((includeDirect || includeBrowser) && !work.IsDemo) TryCollect(() => {
                var relay = new WebRelay(work, new DispatchQueue(work), new Coordination(work));
                directQueue = relay.ReadDirectQueue();
                directSends = new HashSet<string>(directQueue.Where(relay.IsDirectAwaitingSend).Select(r => r.Id), StringComparer.Ordinal);
            });
            var directJobs = new Dictionary<string, Action>(StringComparer.Ordinal);
            var browserJobs = new List<Action>();
            foreach (var item in active)
            {
                List<WorkContact> routes;
                bool geminiFirst;
                try
                {
                    routes = chat.Binding(item.WorkId).Contacts.Where(c => chat.CanCollect(item.WorkId, c)).ToList();
                    if (includeBrowser && !work.IsDemo && routes.Any(c => c.Agent == "Gemini" && c.Dedicated))
                        chat.RefreshGeminiListenerState(item.WorkId);
                    geminiFirst = includeBrowser && !work.IsDemo && routes.Any(c => c.Agent == "Gemini") &&
                        chat.GeminiFirstEnabled(item.WorkId);
                }
                catch (IOException ex) { Program.LogRuntimeFailure(ex); continue; }
                catch (InvalidDataException ex) { Program.LogRuntimeFailure(ex); continue; }
                catch (InvalidOperationException ex) { Program.LogRuntimeFailure(ex); continue; }
                catch (UnauthorizedAccessException ex) { Program.LogRuntimeFailure(ex); continue; }
                catch (ArgumentException ex) { Program.LogRuntimeFailure(ex); continue; }
                foreach (var route in routes)
                {
                    string workId = item.WorkId, target = route.Target, agent = route.Agent;
                    if (includeCodex && agent == "Codex") TryCollect(() => ReadCodex(workId, target));
                    else if ((includeDirect || includeBrowser) && agent == "Gemini")
                    {
                        if (includeDirect && route.Dedicated)
                        {
                            var requests = directQueue.Where(r => r.WorkId == workId && r.Target == target).ToList();
                            var newest = requests.FirstOrDefault(r => directSends.Contains(r.Id));
                            var oldReceipt = requests.Where(WebRelay.IsExpiredDirectReceiptOnly).OrderBy(r => {
                                DateTime checkedAt;
                                return expiredReceiptByRequest.TryGetValue(r.Id, out checkedAt) ? checkedAt : DateTime.MinValue;
                            }).FirstOrDefault();
                            foreach (var request in requests.Where(r => (!directSends.Contains(r.Id) || r == newest) &&
                                (!WebRelay.IsExpiredDirectReceiptOnly(r) || r == oldReceipt)))
                                directJobs[request.Id] = () => ReadGeminiOriginal(workId, target, request, collectGemini);
                        }
                        // Receipt checks and sidecar delivery are separate jobs. The send priority is
                        // checked again before the sidecar claims the original page.
                        if (!includeBrowser) continue;
                        if (geminiFirst)
                        {
                            // The independent observer still collects replies. Avoid giving the
                            // command/sidecar poll the same tab ahead of an eligible direct send.
                            if (!route.Dedicated || !directQueue.Any(r => r.WorkId == workId &&
                                r.Target == target && directSends.Contains(r.Id)))
                                browserJobs.Add(() => ReadGeminiOriginal(workId, target, null, collectGemini));
                        }
                        else if (collectGemini || !route.Dedicated) TryCollect(() => chat.UseGeminiReceipts(workId, target));
                    }
                    else if (includeBrowser && agent == "DeepSeek" && route.Dedicated)
                        continue; // The independent bound-reply observer owns this route.
                    else if (includeBrowser && agent != "Codex" && agent != WorkBuddyHistory.Provider && !work.IsDemo)
                        browserJobs.Add(() => ReadBrowser(workId, agent, target));
                }
            }
            var jobs = directQueue.Where(r => directJobs.ContainsKey(r.Id)).Select(r => directJobs[r.Id]).Concat(browserJobs).ToList();
            foreach (var job in jobs)
            {
                if (stop.IsCancellationRequested) break;
                TryCollect(job);
            }
        }

        private static void TryCollect(Action action)
        {
            try { action(); }
            catch (IOException ex) { Program.LogRuntimeFailure(ex); }
            catch (InvalidDataException ex) { Program.LogRuntimeFailure(ex); }
            catch (InvalidOperationException ex) { Program.LogRuntimeFailure(ex); }
            catch (UnauthorizedAccessException ex) { Program.LogRuntimeFailure(ex); }
            catch (ArgumentException ex) { Program.LogRuntimeFailure(ex); }
            catch (System.ComponentModel.Win32Exception ex) { Program.LogRuntimeFailure(ex); }
            catch (System.Security.SecurityException ex) { Program.LogRuntimeFailure(ex); }
        }

        internal void RefreshCodexForDot(string id)
        {
            string target = chat.DotCodexTarget(id);
            if (target != null) ReadCodex(id, target);
        }

        internal string SessionFile(string thread)
        {
            string path;
            if (sessionFiles.TryGetValue(thread, out path) && File.Exists(path)) return path;
            foreach (var name in new[] { "sessions", "archived_sessions" })
            {
                string directory = Path.Combine(codex, name);
                if (!Directory.Exists(directory)) continue;
                path = Directory.EnumerateFiles(directory, "*-" + thread + ".jsonl", SearchOption.AllDirectories).FirstOrDefault();
                if (path != null)
                {
                    sessionFiles[thread] = path;
                    return path;
                }
            }
            return null;
        }

        private static Dictionary<string, object> AsMap(object value) { return value as Dictionary<string, object>; }

        private static object Get(Dictionary<string, object> map, string name)
        {
            object v;
            return map != null && map.TryGetValue(name, out v) ? v : null;
        }

        private static string Str(Dictionary<string, object> map, string name) { return Get(map, name) as string; }

        private void ReadCodex(string workId, string target)
        {
            Guid thread;
            if (!Guid.TryParseExact(target.Substring(target.LastIndexOf('/') + 1), "D", out thread)) return;
            string file = SessionFile(thread.ToString("D"));
            var source = new ConversationSource { Thread = target, State = "等待原生对话记录", Messages = new List<ConversationMessage>() };
            if (file == null) { chat.Ingest(workId, "Codex", source); return; }
            var info = new FileInfo(file);
            string anchor;
            var starts = chat.Policy(workId).StartAt;
            bool hasAnchor = (starts ?? new Dictionary<string, string>()).TryGetValue("Codex|" + target, out anchor);
            string revision = file + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks + "|" + anchor;
            string key = workId + "|" + target;
            string prior;
            if (revisions.TryGetValue(key, out prior) && prior == revision) return;
            var notices = new HashSet<string>(StringComparer.Ordinal);
            var bound = WorkBindings.BindingFor(coordination.Route(), workId);
            var subagents = !work.IsDemo && bound != null &&
                String.Equals(bound.CodexThreadId, thread.ToString("D"), StringComparison.OrdinalIgnoreCase)
                ? new CodexSubagentActivity(thread.ToString("D")) : null;
            bool verified = false;
            using (var handle = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(handle, Encoding.UTF8))
            {
                int index = 0;
                bool running = false, hasTurnBoundary = false, aborted = false;
                string turnStarted = null, turnInput = null;
                bool receiptOnlyTurn = false;
                string question = null;
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    index++;
                    if (!IsCodexRecordCandidate(line)) continue;
                    Dictionary<string, object> entry;
                    try { entry = AsMap(json.DeserializeObject(line)); }
                    catch (ArgumentException) { continue; }
                    catch (InvalidOperationException) { continue; }
                    string type = Str(entry, "type");
                    var payload = AsMap(Get(entry, "payload"));
                    if (type == "session_meta")
                    {
                        verified = String.Equals(Str(payload, "id"), thread.ToString("D"), StringComparison.OrdinalIgnoreCase);
                        if (!verified) break;
                    }
                    if (!verified) continue;
                    string eventType = Str(payload, "type");
                    if (subagents != null && type == "event_msg")
                        subagents.Observe(payload, Str(entry, "timestamp"), turnInput);
                    if (type == "event_msg" && eventType == "task_started")
                    {
                        running = true;
                        aborted = false;
                        receiptOnlyTurn = false;
                        turnStarted = Str(entry, "timestamp");
                        turnInput = null;
                        hasTurnBoundary = true;
                        question = null;
                    }
                    if (type == "event_msg" && (eventType == "task_complete" || eventType == "task_completed" || eventType == "turn_aborted"))
                    {
                        running = false;
                        aborted = eventType == "turn_aborted";
                        turnStarted = null;
                        turnInput = null;
                        hasTurnBoundary = true;
                        question = null;
                    }
                    if (type == "compacted" && !hasAnchor)
                    {
                        string compact = Str(payload, "message");
                        if (!String.IsNullOrWhiteSpace(compact)) source.Compact = SharedConversation.Abbreviate(compact, 9000);
                    }
                    if (type != "response_item" || eventType != "message") continue;
                    string role = Str(payload, "role");
                    if (role != "user" && role != "assistant") continue;
                    if (role == "assistant" && !CompleteCodexReply(payload)) continue;
                    var parts = Get(payload, "content") as object[];
                    if (parts == null) continue;
                    var body = String.Join("\n", parts.Select(AsMap).Where(p => Str(p, "type") == "input_text" ||
                        Str(p, "type") == "output_text" || Str(p, "type") == "text").Select(p => Str(p, "text")));
                    if (String.IsNullOrWhiteSpace(body) || (role == "user" && SharedConversation.IsCodexContextWrapper(body)) ||
                        body.StartsWith("任务 · 每日工作台", StringComparison.Ordinal) || body.StartsWith("每日工作台协调通知", StringComparison.Ordinal))
                        continue;
                    if (role == "user")
                    {
                        string marker = SharedConversation.BoundNoticeMarker(body, workId);
                        if (marker != null) notices.Add(marker);
                        if (SharedConversation.IsDotGeminiReceiptNotice(body) || SharedConversation.GeminiContextMarker(body) != null)
                        {
                            if (!running || question == null)
                            {
                                receiptOnlyTurn = true;
                                question = null;
                                turnInput = null;
                            }
                            continue;
                        }
                        receiptOnlyTurn = false;
                    }
                    else if (receiptOnlyTurn) { running = false; continue; }
                    string messageId = Str(payload, "id") ?? index.ToString(CultureInfo.InvariantCulture);
                    bool isQuestion = role == "user";
                    if (isQuestion) { question = messageId; turnInput = body; }
                    source.Messages.Add(new ConversationMessage { Id = messageId,
                        Author = isQuestion ? "用户" : "Codex", Text = body, RecordedAt = Str(entry, "timestamp"),
                        QuestionId = isQuestion ? null : question ?? (hasTurnBoundary ? "" : null),
                        NativeTurnStart = isQuestion ? null : turnStarted, NativeTurnInput = isQuestion ? null : turnInput });
                    if (role == "assistant") running = false;
                }
                source.State = verified ? (running ? "生成中" : (aborted ? "已中断" : "已同步")) : "原生对话身份未核对";
            }
            chat.Ingest(workId, "Codex", source, verifiedCodexRollout: true);
            if (verified && subagents != null)
                chat.SaveCodexSubagentActivity(workId, target, subagents.Build(workId, SessionFile, subagentNames));
            nativeNotices[key] = notices;
            revisions[key] = revision;
        }

        private static bool CompleteCodexReply(Dictionary<string, object> payload)
        {
            string phase = Str(payload, "phase"), status = Str(payload, "status");
            if (status != null && status != "completed") return false;
            return phase == "final" || phase == "final_answer" || (phase == null && status == "completed");
        }

        private static bool IsCodexRecordCandidate(string line)
        {
            return line.Contains("\"session_meta\"") || line.Contains("\"compacted\"") ||
                (line.Contains("\"response_item\"") && line.Contains("\"message\"")) ||
                (line.Contains("\"event_msg\"") && (line.Contains("\"task_started\"") ||
                    line.Contains("\"task_complete\"") || line.Contains("\"task_completed\"") || line.Contains("\"turn_aborted\"") ||
                    line.Contains("\"SubAgentActivity\"") || line.Contains("\"CollabAgentToolCall\"")));
        }

        internal void ProbeBindings(IEnumerable<WorkContactReport> reports)
        {
            try
            {
                foreach (var group in reports.SelectMany(r => r.Contacts).Where(c => c.Target != null && !c.GeminiDaily)
                    .GroupBy(c => c.Target, StringComparer.Ordinal))
                {
                    var route = group.First();
                    if (route.Agent == "Codex") ProbeCodex(route);
                    else if (route.Agent == "WorkBuddy") WorkBuddySessions.Probe(route, work.IsDemo);
                    else ProbeWeb(route, BrowserProfile(route.Agent));
                    foreach (var contact in group)
                    {
                        contact.LiveStatus = route.LiveStatus;
                        contact.ExactMatches = route.ExactMatches;
                        contact.BrowserConnected = route.BrowserConnected;
                        contact.BrowserProfilePath = route.BrowserProfilePath;
                    }
                }
                foreach (var report in reports)
                {
                    var gemini = report.Contacts.SingleOrDefault(c => c.Agent == "Gemini" && c.Dedicated && c.Target != null);
                    if (gemini == null) continue;
                    gemini.TabOperation = GeminiTabLease.Inspect(work, gemini.Target, gemini.GeminiDaily);
                    var source = chat.Source(report.WorkId, "Gemini");
                    if (source == null || source.Thread != gemini.Target) continue;
                    if (gemini.GeminiDaily && !source.DailyBackup) continue;
                    gemini.LastObservedAt = source.ObservedAt;
                    gemini.LastObservedState = source.State;
                }
            }
            finally { StopBrowserReader(); }
        }

        private void ProbeCodex(WorkContact route)
        {
            route.LiveStatus = "等待原生对话记录";
            try
            {
                string thread = route.Target.Substring(route.Target.LastIndexOf('/') + 1);
                string file = SessionFile(thread);
                if (file == null) return;
                using (var handle = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(handle, Encoding.UTF8))
                {
                    var item = AsMap(json.DeserializeObject(reader.ReadLine() ?? "{}"));
                    route.LiveStatus = Str(item, "type") == "session_meta" &&
                        String.Equals(Str(AsMap(Get(item, "payload")), "id"), thread, StringComparison.OrdinalIgnoreCase)
                        ? "原生对话记录可读" : "原生对话身份未核对";
                }
            }
            catch (IOException) { route.LiveStatus = "原生对话记录暂不可读"; }
            catch (UnauthorizedAccessException) { route.LiveStatus = "原生对话记录暂不可读"; }
            catch (ArgumentException) { route.LiveStatus = "原生对话身份未核对"; }
            catch (InvalidOperationException) { route.LiveStatus = "原生对话身份未核对"; }
        }

        private void ProbeWeb(WorkContact route, string profile)
        {
            route.BrowserProfilePath = profile;
            if (!Directory.Exists(profile))
            {
                route.LiveStatus = "未配置已登录的 Chrome 目录";
                return;
            }
            route.LiveStatus = "浏览器连接未核对";
            try
            {
                var reader = GetBrowserReader("", profile, true);
                reader.StandardInput.WriteLine(json.Serialize(new { model = route.Agent, target = route.Target, probe = true }));
                reader.StandardInput.Flush();
                var reply = reader.StandardOutput.ReadLineAsync();
                if (Task.WhenAny(reply, Task.Delay(TimeSpan.FromSeconds(12))).GetAwaiter().GetResult() != reply)
                {
                    route.LiveStatus = "浏览器核对超时";
                    StopBrowserReader();
                    return;
                }
                var record = AsMap(json.DeserializeObject(reply.GetAwaiter().GetResult() ?? "{}"));
                route.LiveStatus = Str(record, "State") ?? route.LiveStatus;
                var count = Get(record, "ExactMatches");
                route.ExactMatches = count is int ? (int?)count : null;
                var connected = Get(record, "BrowserConnected");
                route.BrowserConnected = connected is bool ? (bool?)connected : null;
            }
            catch (System.ComponentModel.Win32Exception) { route.LiveStatus = "未找到浏览器核对程序"; }
            catch (IOException) { StopBrowserReader(); }
            catch (ArgumentException) { StopBrowserReader(); }
            catch (InvalidOperationException) { StopBrowserReader(); }
        }

        private string BrowserSetting(string name)
        {
            string path = Path.Combine(work.DirectoryPath, "shared-conversations", name);
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8).Trim() : null;
        }

        internal string BrowserProfile(string provider)
        {
            return (provider == "Gemini" ? BrowserSetting("gemini-profile.path") : null) ??
                Environment.GetEnvironmentVariable(BrowserProfileVariable) ?? BrowserSetting("background-profile.path");
        }

        internal static bool IsDefaultChrome(string profile)
        {
            return String.Equals(DailyChromeProfile(), profile.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        }

        internal static string DailyChromeProfile()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Google", "Chrome", "User Data");
        }

        private bool CanReadGeminiOriginal(string workId, string target)
        {
            return target != null && Coordination.NormalizeWebUrl("Gemini", target) == target &&
                chat.GeminiFirstMatches(workId, target);
        }

        internal bool CanObserveGeminiOriginal(string workId, string target)
        {
            return target != null && Coordination.NormalizeWebUrl("Gemini", target) == target &&
                chat.GeminiFirstBoundUrlForSettings(workId) == target;
        }

        private static string[] ObservedGeminiIds(ConversationSource result)
        {
            return result.Messages == null ? new string[0] : result.Messages
                .Where(m => m != null && (m.Author == "用户" || m.Author == "Gemini") && !String.IsNullOrWhiteSpace(m.Id))
                .Select(m => m.Id).ToArray();
        }

        private bool HasPendingDirectGeminiSend(string workId, string target)
        {
            var relay = new WebRelay(work, new DispatchQueue(work), new Coordination(work));
            return relay.ReadDirectQueue().Any(item => item.WorkId == workId && item.Target == target &&
                relay.CanPrepareDirect(item));
        }

        private void ReadGeminiReplies(string workId, string target)
        {
            if (!CanObserveGeminiOriginal(workId, target)) return;
            // A passive observer must not take the only bound tab while a registered upload is ready to send.
            if (chat.HasEligibleGeminiSidecarUpload(workId, target)) return;
            var profile = BrowserProfile("Gemini");
            if (!String.IsNullOrWhiteSpace(profile) && IsDefaultChrome(profile)) return;
            var daily = chat.PrefersDailyGemini(workId, target);
            if (!daily)
            {
                TryCollect(() => MaintainSelectedGeminiInBackground(workId, target));
                ReadObservedGeminiReplies(workId, target, profile, false);
                return;
            }
            // A separately scheduled observer must yield to an eligible direct send
            // just as the command/sidecar sweep does; receipts and expired items do not block reads.
            if (HasPendingDirectGeminiSend(workId, target)) return;
            string owner = Guid.NewGuid().ToString("D");
            if (!GeminiTabLease.Run(work, target, owner, false, processScoped: true,
                purpose: GeminiTabLease.BackgroundRead, daily: true, background: true).Allowed)
            {
                if (CanReadGeminiOriginal(workId, target))
                    chat.ReportGeminiFirstRead(workId, target, GeminiTabLease.Waiting + "，后台将重试");
                return;
            }
            try
            {
                if (chat.PrefersDailyGemini(workId, target) && !HasPendingDirectGeminiSend(workId, target))
                    ReadObservedGeminiReplies(workId, target, profile, true);
            }
            finally { GeminiTabLease.Run(work, target, owner, true); }
        }

        private void ReadObservedGeminiReplies(string workId, string target, string profile, bool daily)
        {
            var state = "无法观察已打开的 Gemini 原会话";
            ConversationSource result = null;
            if (Directory.Exists(profile))
            {
                state = "等待浏览器重连";
                try
                {
                    var reader = daily ? GetBrowserReader(BrowserConfig("Gemini"), profile) : GetBrowserReader("", profile, true);
                    reader.StandardInput.WriteLine(json.Serialize(new { model = "Gemini", target, observeGemini = !daily,
                        appliedGeminiWorkflow = coordination.ReadGeminiWorkflow(),
                        autoReconnect = daily && ModelSettings.Read(work.DirectoryPath).AutoReconnectGemini,
                        sidecar = daily, preferDaily = daily, workId, executable = work.CommandExecutable }));
                    reader.StandardInput.Flush();
                    var reply = reader.StandardOutput.ReadLineAsync();
                    var timeout = TimeSpan.FromSeconds(daily ? 24 : 9);
                    if (Task.WhenAny(reply, Task.Delay(timeout)).GetAwaiter().GetResult() == reply)
                    {
                        var data = reply.GetAwaiter().GetResult();
                        if (!String.IsNullOrEmpty(data)) result = json.Deserialize<ConversationSource>(data);
                    }
                    else state = "浏览器读取超时，等待重试";
                }
                catch (System.ComponentModel.Win32Exception) { state = "未找到 Python 或浏览器连接程序"; }
                catch (IOException) { }
                catch (ArgumentException) { state = "浏览器返回格式未识别"; }
                catch (InvalidOperationException) { state = "浏览器返回格式未识别"; }
                if (result == null) StopBrowserReader();
            }
            if (!CanObserveGeminiOriginal(workId, target) || daily != chat.PrefersDailyGemini(workId, target)) return;
            if (result == null || result.Thread != target)
                result = new ConversationSource { Thread = target, State = state };
            if (!daily && !coordination.RequiresManagedGeminiControl(workId) && result.NeedsGeminiRestore &&
                nextGeminiRestore <= DateTime.UtcNow && CanReadGeminiOriginal(workId, target) &&
                ModelSettings.Read(work.DirectoryPath).AutoReconnectGemini)
            {
                try
                {
                    OpenWebOriginal("Gemini", target, workId);
                    result.State = "已恢复专用 Chrome 原页，等待读取历史";
                }
                catch (IOException ex) { result.State = ex.Message; }
                catch (System.ComponentModel.Win32Exception) { result.State = "未找到 Python 或浏览器连接程序"; }
                nextGeminiRestore = DateTime.UtcNow.AddSeconds(12);
            }
            StoreObservedGeminiReplies(workId, result);
        }

        internal void StoreObservedGeminiReplies(string workId, ConversationSource result)
        {
            var target = result.Thread;
            if (!CanObserveGeminiOriginal(workId, target)) return;
            bool ready = result.State == "已同步" || result.State == "生成中";
            bool automation = !result.ObservationOnly && CanReadGeminiOriginal(workId, target);
            var observed = ready && automation ? ObservedGeminiIds(result) : null;
            chat.Ingest(workId, "Gemini", result, verifiedGeminiPage: ready, scheduleGeminiSummary: automation);
            if (!automation) return;
            if (!ready) chat.ReportGeminiFirstRead(workId, target, result.State);
            // Routing a sidecar notice can wait for Codex. Keep that off the read loop.
            else if (observed.Length != 0)
            {
                foreach (var completed in geminiNotifications.Where(x => x.Value.IsCompleted).Select(x => x.Key).ToArray())
                    geminiNotifications.Remove(completed);
                if (!geminiNotifications.ContainsKey(workId))
                    geminiNotifications[workId] = Task.Run(() => TryCollect(() => {
                        if (CanReadGeminiOriginal(workId, target)) chat.CheckGeminiFirst(workId, observed);
                    }));
            }
        }

        private void ReadGeminiOriginal(string workId, string target, RequestItem direct, bool collectGemini)
        {
            if (!CanReadGeminiOriginal(workId, target) && direct == null) return;
            // An expired receipt check is passive too: it must not hold the only bound tab
            // while a registered upload is ready to be delivered.
            if (direct != null && WebRelay.IsExpiredDirectReceiptOnly(direct) &&
                chat.HasEligibleGeminiSidecarUpload(workId, target)) return;
            string bindingKey = workId + "|" + target;
            bool expiredReceipt = WebRelay.IsExpiredDirectReceiptOnly(direct);
            DateTime retry;
            if (browserRetry.TryGetValue(bindingKey, out retry) && retry > DateTime.UtcNow) return;
            if (expiredReceipt && expiredReceiptByBinding.TryGetValue(bindingKey, out retry) &&
                retry.AddSeconds(30) > DateTime.UtcNow) return;
            string owner = Guid.NewGuid().ToString("D");
            bool daily = chat.PrefersDailyGemini(workId, target);
            var lease = GeminiTabLease.Run(work, target, owner, false, processScoped: true,
                purpose: direct == null ? GeminiTabLease.BackgroundRead : expiredReceipt ? GeminiTabLease.ReceiptCheck :
                    GeminiTabLease.Delivery, daily: daily, background: true);
            if (!lease.Allowed)
            {
                // An already delivered request may still be polled for its answer.
                // Failure to acquire a read slot does not change its delivery status.
                if (direct != null && !direct.Delivered && direct.GeminiQuestionReceipt == null)
                    chat.ReportGeminiCommand(workId, target, GeminiTabLease.Waiting, direct.Id);
                else if (direct == null)
                    chat.ReportRegisteredGeminiUploadWait(workId, target, "lease-unavailable", GeminiTabLease.Waiting);
                return;
            }
            string[] observed;
            try
            {
                if (daily != chat.PrefersDailyGemini(workId, target)) return;
                if (expiredReceipt)
                    expiredReceiptByBinding[bindingKey] = expiredReceiptByRequest[direct.Id] = DateTime.UtcNow;
                observed = ReadBrowser(workId, "Gemini", target, direct, collectGemini);
            }
            finally { GeminiTabLease.Run(work, target, owner, true); }
            if (observed != null && observed.Length != 0 && CanReadGeminiOriginal(workId, target))
                chat.CheckGeminiFirst(workId, observed);
        }

        private string[] ReadBrowser(string workId, string agent, string target, RequestItem direct = null,
            bool collectGemini = true)
        {
            bool gemini = agent == "Gemini";
            bool directBound = direct != null && gemini && target == chat.GeminiFirstBoundUrlForSettings(workId);
            if (gemini ? !(directBound || CanReadGeminiOriginal(workId, target)) : !chat.IsAuthorized(workId, target)) return null;
            var relay = directBound ? new WebRelay(work, new DispatchQueue(work), new Coordination(work)) : null;
            if (gemini) chat.RefreshRegisteredGeminiUploads(workId, target);
            string key = workId + "|" + target;
            DateTime blockedUntil;
            if (browserRetry.TryGetValue(key, out blockedUntil) && blockedUntil > DateTime.UtcNow) return null;
            string config = BrowserConfig(agent);
            if (!gemini && !File.Exists(config))
            {
                ReportBrowserWait(workId, agent, target, "未配置已登录浏览器", key);
                return null;
            }
            string profile = BrowserProfile(agent);
            if (!Directory.Exists(profile))
            {
                var unavailable = gemini ? "无法观察已打开的 Gemini 原会话" : "等待配置静默归集的 Chrome 登录目录";
                if (gemini && !directBound)
                    chat.ReportRegisteredGeminiUploadWait(workId, target, "connection-unavailable", unavailable);
                ReportBrowserWait(workId, agent, target, unavailable, key, collectGemini, directBound);
                return null;
            }
            string state = "等待浏览器重连";
            string temporary = null;
            string commandId = directBound ? direct.Id : null;
            bool daily = gemini && chat.PrefersDailyGemini(workId, target);
            bool registeredUpload = false;
            DateTimeOffset? requestStartedAt = null;
            try
            {
                var mode = gemini ? chat.GeminiFirstState(workId) : null;
                var active = mode == null ? null : chat.ActiveGeminiPreparation(workId, target, mode);
                var pending = mode != null && mode.Enabled && mode.Sidecar
                    ? mode.SidecarReplies.LastOrDefault(r => (active == null || active.Matches("reply", r.BatchId)) &&
                        chat.CanSendGeminiSidecarReply(workId, mode, r)) : null;
                if (commandId == null && pending != null)
                {
                    commandId = pending.BatchId;
                    registeredUpload = pending.RegisteredUpload;
                    if (registeredUpload) requestStartedAt = WorkStore.Now;
                }
                var reader = GetBrowserReader(config, profile);
                reader.StandardInput.WriteLine(json.Serialize(new { model = agent, target, workId,
                    appliedGeminiWorkflow = agent == "Gemini" ? coordination.ReadGeminiWorkflow() : null,
                    executable = work.CommandExecutable, pending = pending == null ? null : new { pending.BatchId, pending.RegisteredUpload },
                    direct = directBound ? new { direct.Id } : null, sidecar = mode != null && mode.Enabled && mode.Sidecar,
                    preferDaily = daily, requireManagedGeminiControl = gemini && coordination.RequiresManagedGeminiControl(workId),
                    managedRecoveryBlocked = gemini && coordination.RequiresManagedGeminiControl(workId) && HasUnconfirmedGeminiSend(workId, target),
                    autoReconnect = daily && ModelSettings.Read(work.DirectoryPath).AutoReconnectGemini }));
                reader.StandardInput.Flush();
                var reply = reader.StandardOutput.ReadLineAsync();
                if (Task.WhenAny(reply, Task.Delay(TimeSpan.FromSeconds(70))).GetAwaiter().GetResult() == reply)
                    temporary = reply.GetAwaiter().GetResult();
                else state = "浏览器读取超时，等待重试";
                if (temporary == null) StopBrowserReader();
            }
            catch (System.ComponentModel.Win32Exception) { state = "未找到 Python 或浏览器连接程序"; StopBrowserReader(); }
            catch (IOException) { StopBrowserReader(); }
            catch (ArgumentException) { state = "浏览器连接配置错误"; StopBrowserReader(); }
            if (temporary != null)
            {
                try
                {
                    var result = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue, RecursionLimit = 65 }
                        .Deserialize<ConversationSource>(temporary);
                    if (result != null && result.Thread == target)
                    {
                        if (gemini && (daily != chat.PrefersDailyGemini(workId, target) ||
                            !(directBound || CanReadGeminiOriginal(workId, target)))) return null;
                        if (directBound && target == chat.GeminiFirstBoundUrlForSettings(workId) && result.DirectQuestion != null)
                        {
                            var receipt = relay.ConfirmDirectReceipt(direct.Id, result.DirectQuestion);
                            if (receipt != null && !String.IsNullOrWhiteSpace(result.DirectAnswer))
                                relay.Finish(direct.Id, result.DirectAnswer, result.DirectAnswerId);
                        }
                        if (gemini && !CanReadGeminiOriginal(workId, target)) return null;
                        bool ready = result.State == "已同步" || result.State == "生成中";
                        var commandStatus = result.CommandStatus ?? (registeredUpload && !ready ? result.State : null);
                        var upload = result.UploadObservation;
                        bool boundaryObservation = upload != null &&
                            (upload.Code == "page-changed" || upload.Code == "bound-history-unreadable");
                        if (gemini && upload != null && upload.WorkId == workId && upload.Target == target &&
                            chat.GeminiFirstState(workId).SidecarReplies.Any(row => row.RegisteredUpload && row.BatchId == upload.BatchId))
                            chat.ReportGeminiCommand(workId, target, commandStatus, upload.BatchId, true, requestStartedAt, upload);
                        else if (gemini && commandStatus != null)
                            chat.ReportGeminiCommand(workId, target, commandStatus, commandId, registeredUpload, requestStartedAt);
                        result.UploadObservation = null;
                        if (ready) browserRetry.Remove(key);
                        // A stale page epoch or unreadable history is transient; re-read in the next sweep
                        // instead of parking the batch for the general 30-second browser backoff.
                        else browserRetry[key] = DateTime.UtcNow.AddSeconds(directBound || boundaryObservation ? 4 : 30);
                        if (gemini && !collectGemini && !result.DailyBackup) return null;
                        // Ingest rewrites message IDs and merges earlier rows. Keep exact snapshot membership
                        // so the Gemini-first hook never mistakes an older receipt or manual import for this read.
                        var observed = gemini ? ObservedGeminiIds(result) : null;
                        chat.Ingest(workId, agent, result, verifiedGeminiPage: gemini && ready, verifiedDeepSeekPage: agent == "DeepSeek" && ready);
                        if (ready) return observed;
                        if (gemini) chat.ReportGeminiFirstRead(workId, target, result.State);
                        return null;
                    }
                }
                catch (ArgumentException) { state = "浏览器返回格式未识别"; }
                catch (InvalidOperationException) { state = "浏览器返回格式未识别"; }
            }
            if (gemini && commandId != null)
                chat.ReportGeminiCommand(workId, target, state, commandId, registeredUpload, requestStartedAt,
                    registeredUpload ? new GeminiUploadObservation { WorkId = workId, Target = target, BatchId = commandId,
                        Source = "worker", Code = "connection-unavailable" } : null);
            ReportBrowserWait(workId, agent, target, state, key, collectGemini, directBound);
            return null;
        }

        internal string BrowserConfig(string provider)
        {
            return (provider == "Gemini" ? BrowserSetting("gemini-mcp-config.path") : null) ??
                Environment.GetEnvironmentVariable(ConfigVariable) ?? BrowserSetting("mcp-config.path") ??
                Environment.GetEnvironmentVariable(ConfigVariable, EnvironmentVariableTarget.User) ?? Path.Combine(codex, "config.toml");
        }

        internal static bool UsesMemberChrome(WorkStore work)
        {
            var profile = new ConversationWorker(work).BrowserProfile("Gemini");
            return !String.IsNullOrWhiteSpace(profile) && IsDefaultChrome(profile);
        }

        internal void OpenWebOriginal(string provider, string target, string restoreGeminiWorkId = null, string boundWorkId = null,
            bool? expectedDaily = null, bool userNavigation = false)
        {
            OpenWebOriginal(provider, target, restoreGeminiWorkId, boundWorkId, expectedDaily, repairLeaseHeld: false, userNavigation: userNavigation);
        }

        private void OpenWebOriginal(string provider, string target, string restoreGeminiWorkId, string boundWorkId,
            bool? expectedDaily, bool repairLeaseHeld, bool userNavigation = false)
        {
            if (work.IsDemo) throw new InvalidDataException("演示数据不打开实际对话。");
            target = Coordination.NormalizeWebUrl(provider, target);
            if (target == null) throw new InvalidDataException("该模型尚未绑定原对话。");
            string requested = boundWorkId ?? restoreGeminiWorkId;
            if (provider == "Gemini")
            {
                if (requested == null) requested = work.Read(WorkStore.Now.Date).Work.Select(item => item.WorkId)
                    .SingleOrDefault(id => chat.PrefersDailyGemini(id, target));
                bool daily = requested != null && chat.PrefersDailyGemini(requested, target);
                if (expectedDaily.HasValue && (requested == null || daily != expectedDaily.Value || coordination.WebUrlFor(requested, provider) != target))
                    throw new IOException("工作绑定或 Chrome 通道已更新，请核对后重试。");
                if (daily)
                {
                    if (restoreGeminiWorkId == null)
                    {
                        GeminiTabLease.OpenDailyWhenAvailable(work, target, () => chat.PrefersDailyGemini(requested, target),
                            () => {
                                if (userNavigation) NavigateDailyBoundPage(requested, provider, target);
                                else OpenDailyOriginal(requested, target);
                            });
                    }
                    return;
                }
            }
            string profile = BrowserProfile(provider);
            if (!Directory.Exists(profile) || IsDefaultChrome(profile))
                throw new InvalidDataException("请先配置已登录的专用 Chrome。");
            bool background = restoreGeminiWorkId != null;
            if (background) CheckGeminiRestore(restoreGeminiWorkId, provider, target);

            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.OpenBoundChrome"))
            {
                bool held;
                try { held = gate.WaitOne(TimeSpan.FromSeconds(background ? 0 : 35)); }
                catch (AbandonedMutexException) { held = true; }
                if (!held) throw new IOException("专用 Chrome 正在打开对话，请稍候。");
                string owner = null;
                try
                {
                    var reader = GetBrowserReader("", profile, true);
                    string preparedEndpoint = null;
                    if (provider == "Gemini")
                    {
                        // Chrome must have a verified new identity before evaluating a lease from its prior instance.
                        var prepared = RunBrowserOpenStep(reader, new { model = provider, target, ensureBrowser = true, background }, "专用 Chrome 已连接");
                        preparedEndpoint = Str(prepared, "BrowserEndpoint");
                        if (String.IsNullOrEmpty(preparedEndpoint)) throw new IOException("专用 Chrome 实例尚未核对。");
                        if (background) CheckGeminiRestore(restoreGeminiWorkId, provider, target);
                        if (!repairLeaseHeld)
                        {
                            var token = Guid.NewGuid().ToString("D");
                            var until = DateTime.UtcNow.AddSeconds(background ? 0 : 5);
                            do
                            {
                                var lease = GeminiTabLease.Run(work, target, token, false, processScoped: true,
                                    purpose: background ? GeminiTabLease.RecoveryUse : GeminiTabLease.DailyOpen, logRefusal: background);
                                if (lease.Allowed)
                                {
                                    owner = token;
                                    break;
                                }
                                if (!background) Thread.Sleep(200);
                            } while (DateTime.UtcNow < until);
                            if (owner == null) throw new IOException("当前无法打开原对话。 " + GeminiTabLease.Inspect(work, target));
                        }
                        if (requested != null && (coordination.WebUrlFor(requested, provider) != target || chat.PrefersDailyGemini(requested, target)))
                            throw new IOException("工作绑定或 Chrome 通道已更新，请核对后重试。");
                    }
                    RunBrowserOpenStep(reader, new { model = provider, target, openOriginal = true, background, preparedEndpoint,
                        trackingDirectory = Path.Combine(work.DirectoryPath, "shared-conversations", "original-opening") }, "已打开原对话");
                }
                finally
                {
                    try
                    {
                        try { StopBrowserReader(); }
                        finally { if (owner != null) GeminiTabLease.Run(work, target, owner, true); }
                    }
                    finally { gate.ReleaseMutex(); }
                }
            }
        }

        internal static ProcessStartInfo DailyChromeLaunch(string chrome, string boundTarget = null)
        {
            return new ProcessStartInfo(chrome, "--user-data-dir=" + Quote(DailyChromeProfile()) + " --profile-directory=Default " + (boundTarget == null ? "about:blank" : Quote(boundTarget))) {
                UseShellExecute = false
            };
        }

        internal static bool StartDailyChrome(string boundTarget = null)
        {
            // The broker, observer and explicit open command can all see the same cold start.
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.DailyChromeLaunch"))
            {
                bool entered;
                try { entered = gate.WaitOne(TimeSpan.FromSeconds(4)); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered) return false;
                try
                {
                    var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "DailyWorkDesk", "GeminiSession");
                    Directory.CreateDirectory(folder);
                    var marker = Path.Combine(folder, "daily-chrome-launch");
                    var elapsed = DateTime.UtcNow - File.GetLastWriteTimeUtc(marker);
                    if (elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromSeconds(20)) return false;
                    LaunchDailyChrome(boundTarget);
                    File.WriteAllText(marker, "", Encoding.UTF8);
                    return true;
                }
                finally { gate.ReleaseMutex(); }
            }
        }

        private static void LaunchDailyChrome(string boundTarget)
        {
            var chrome = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.LocalApplicationData }
                .Select(folder => Environment.GetFolderPath(folder))
                .Where(path => !String.IsNullOrWhiteSpace(path))
                .Select(path => Path.Combine(path, "Google", "Chrome", "Application", "chrome.exe"))
                .FirstOrDefault(File.Exists);
            if (chrome == null) throw new FileNotFoundException("未找到日常 Chrome 的安装入口。");
            using (Process.Start(DailyChromeLaunch(chrome, boundTarget))) { }
        }

        private void NavigateDailyBoundPage(string workId, string provider, string target)
        {
            if (coordination.WebUrlFor(workId, provider) != target)
                throw new IOException("工作绑定已更新，请核对后重试。");
            OpenDailyOriginal(workId, target, userNavigation: true, provider: provider);
        }

        internal void NavigateDailyDeepSeekOriginal(string workId, string target)
        {
            if (work.IsDemo || target == null || Coordination.NormalizeWebUrl("DeepSeek", target) != target)
                throw new InvalidDataException("日常 Chrome 导航目标无效。");
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.NavigateDailyDeepSeekOriginal"))
            {
                bool held;
                try { held = gate.WaitOne(TimeSpan.FromSeconds(35)); }
                catch (AbandonedMutexException) { held = true; }
                if (!held) throw new IOException("日常 Chrome 正在打开另一条 DeepSeek 对话，请稍候。");
                try
                {
                    if (coordination.WebUrlFor(workId, "DeepSeek") != target)
                        throw new IOException("DeepSeek 绑定已更新，请核对后重试。");
                    // User navigation uses the same exact-target Chrome routine as Gemini.
                    // It does not claim the background session or write a send receipt.
                    NavigateDailyBoundPage(workId, "DeepSeek", target);
                }
                finally { gate.ReleaseMutex(); }
            }
        }

        internal void OpenDailyOriginal(string workId, string target, bool reopenAfterClose = false, bool verifyOnly = false,
            int? singletonCount = null, bool userNavigation = false, string provider = "Gemini")
        {
            var profile = BrowserProfile("Gemini");
            var config = BrowserConfig("Gemini");
            if (!userNavigation && (!Directory.Exists(profile) || !File.Exists(config)))
                throw new InvalidDataException("找不到 Gemini 已登录浏览器的本机配置。");

            try
            {
                var reader = userNavigation ? GetBrowserReader("", DailyChromeProfile(), true) : GetBrowserReader(config, profile);
                DateTime? openedAt = null;
                while (true)
                {
                    reader.StandardInput.WriteLine(json.Serialize(new { model = provider, target, workId,
                        executable = work.CommandExecutable, openDaily = true, reopenAfterClose, verifyDailyOpen = verifyOnly, singletonCount, userNavigation }));
                    reader.StandardInput.Flush();
                    var read = reader.StandardOutput.ReadLineAsync();
                    if (!read.Wait(TimeSpan.FromSeconds(66)) || String.IsNullOrEmpty(read.Result))
                        throw new IOException("日常 Chrome 原对话尚未确认，请先核对工作台连接状态。");
                    var result = json.Deserialize<ConversationSource>(read.Result);
                    if (result == null || result.Thread != target)
                        throw new IOException("日常 Chrome 原对话地址尚未确认。");
                    if (result.State == (reopenAfterClose || verifyOnly ? "已恢复日常 Chrome 原对话" : "已显示日常 Chrome 原对话")) return;
                    if (verifyOnly) throw new IOException(result.State);
                    bool absent = result.State == "已确认日常 Chrome 进程未运行";
                    if (userNavigation && (absent || result.State == "daily-original-tab-absent"))
                    {
                        if (provider == "Gemini")
                        {
                            LaunchDailyChrome(target);
                            return;
                        }
                        if (openedAt.HasValue)
                        {
                            if (DateTime.UtcNow - openedAt.Value >= TimeSpan.FromSeconds(6))
                                throw new IOException("已请求打开 DeepSeek，但 Chrome 未核对到原网址；未重复打开。");
                            Thread.Sleep(600);
                            continue;
                        }
                        LaunchDailyChrome(target);
                        openedAt = DateTime.UtcNow;
                        Thread.Sleep(1800);
                        continue;
                    }
                    bool starting = result.State == "已请求启动日常 Chrome，等候核对绑定原页" ||
                        result.State == "等待日常 Chrome 启动并载入绑定原页";
                    if (!absent && !starting) throw new IOException(result.State);
                    if (!openedAt.HasValue)
                    {
                        if (absent) StartDailyChrome();
                        openedAt = DateTime.UtcNow;
                    }
                    if (DateTime.UtcNow - openedAt.Value >= TimeSpan.FromSeconds(12))
                        throw new IOException("日常 Chrome 已请求启动，绑定原对话仍待核对。");
                    Thread.Sleep(500);
                }
            }
            finally { StopBrowserReader(); }
        }

        private void CheckGeminiRestore(string workId, string provider, string target)
        {
            if (provider != "Gemini" || !CanReadGeminiOriginal(workId, target) ||
                !ModelSettings.Read(work.DirectoryPath).AutoReconnectGemini)
                throw new IOException("Gemini 自动重连已关闭，或工作绑定已变更。");
        }

        internal object RepairBoundWebTabs(string workId, string provider)
        {
            string target = coordination.WebUrlFor(workId, provider);
            if (work.IsDemo || target == null)
                throw new InvalidDataException("请先绑定该工作的原对话。");
            string profile = BrowserProfile(provider);
            if (!Directory.Exists(profile)) throw new InvalidDataException("找不到已配置的 Chrome 登录环境。");
            bool daily = provider == "Gemini" && (IsDefaultChrome(profile) || chat.PrefersDailyGemini(workId, target));
            // Daily Chrome's address-bar inspection temporarily selects candidates in a
            // window. Dedicated Chrome uses exact CDP target IDs and can repair separately.
            var scope = daily || IsDefaultChrome(profile) ? "Daily" : new Uri(target).Segments.Last().TrimEnd('/');
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.RepairBoundWebTabs." + provider + "." + scope))
            {
                bool entered;
                try { entered = gate.WaitOne(0); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered) throw new IOException("另一个绑定对话正在恢复。");
                string owner = null;
                try
                {
                    if (provider == "Gemini")
                    {
                        var token = Guid.NewGuid().ToString("D");
                        var lease = GeminiTabLease.Run(work, target, token, false, processScoped: true,
                            purpose: GeminiTabLease.RecoveryUse, daily: daily);
                        if (!lease.Allowed)
                            throw new IOException("绑定原对话正由其它操作使用。" + lease.Detail);
                        owner = token;
                    }
                    var reader = GetBrowserReader("", profile, true);
                    var closed = RunBrowserOpenStep(reader, new { model = provider, target, closeBoundTabs = true, preferDaily = daily },
                        "已关闭绑定网址的旧标签", 50);
                    StopBrowserReader();
                    if (coordination.WebUrlFor(workId, provider) != target || BrowserProfile(provider) != profile ||
                        (provider == "Gemini" && daily != (IsDefaultChrome(profile) || chat.PrefersDailyGemini(workId, target))))
                        throw new IOException("工作绑定已变化，停止重开。");
                    if (daily)
                    {
                        try { OpenDailyOriginal(workId, target, reopenAfterClose: true); }
                        catch (IOException)
                        {
                            try { OpenDailyOriginal(workId, target, verifyOnly: true); }
                            catch (IOException error)
                            {
                                throw new IOException("已关闭 " + Get(closed, "Closed") + " 个旧标签，重开回执待核对。 " + error.Message);
                            }
                        }
                    }
                    else
                    {
                        OpenWebOriginal(provider, target, null, workId, expectedDaily: provider == "Gemini" ? (bool?)false : null,
                            repairLeaseHeld: owner != null);
                    }
                    return new { Opened = true, Target = target, Closed = Get(closed, "Closed") };
                }
                finally
                {
                    try { StopBrowserReader(); }
                    finally
                    {
                        try { if (owner != null) GeminiTabLease.Run(work, target, owner, true); }
                        finally { gate.ReleaseMutex(); }
                    }
                }
            }
        }

        private Dictionary<string, object> RunBrowserOpenStep(Process reader, object request, string expectedState, int timeoutSeconds = 30)
        {
            reader.StandardInput.WriteLine(json.Serialize(request));
            reader.StandardInput.Flush();
            var reply = reader.StandardOutput.ReadLineAsync();
            if (Task.WhenAny(reply, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds))).GetAwaiter().GetResult() != reply)
                throw new IOException("Chrome 原对话操作超时，等待核对原页。");
            var record = AsMap(json.DeserializeObject(reply.GetAwaiter().GetResult() ?? "{}"));
            var state = Str(record, "State");
            if (state != expectedState) throw new IOException(state ?? "专用 Chrome 的原对话暂不可打开。");
            return record;
        }

        internal static void ApplyConfiguredModel(WorkStore work, string workId, string target)
        {
            var coordination = new Coordination(work);
            var conversation = new SharedConversation(work, coordination, new DispatchQueue(work));
            ApplyBrowserSettings(work, workId, target, connectDailyBackup: false,
                applyDailyModel: conversation.PrefersDailyGemini(workId, target));
        }

        internal static void ConnectDailyBackup(WorkStore work, string workId, string target)
        {
            var coordination = new Coordination(work);
            var conversation = new SharedConversation(work, coordination, new DispatchQueue(work));
            if (!work.IsDemo && conversation.PrefersDailyGemini(workId, target))
            {
                GeminiTabLease.OpenDailyWhenAvailable(work, target,
                    () => coordination.WebUrlFor(workId, "Gemini") == target && conversation.PrefersDailyGemini(workId, target),
                    () => ApplyBrowserSettings(work, workId, target, connectDailyBackup: true, reservedDaily: true),
                    purpose: GeminiTabLease.ModelSelection);
                return;
            }
            ApplyBrowserSettings(work, workId, target, connectDailyBackup: true);
        }

        private static void ApplyBrowserSettings(WorkStore work, string workId, string target, bool connectDailyBackup,
            bool applyDailyModel = false, bool reservedDaily = false)
        {
            if (work.IsDemo) return;
            const string provider = "Gemini";
            var selection = ModelSettings.Read(work.DirectoryPath).GeminiSelection();
            if (selection == null && !connectDailyBackup) return;
            if (target == null || Coordination.NormalizeWebUrl(provider, target) != target)
                throw new InvalidDataException("没有可核对的 " + provider + " 原对话。");
            var worker = new ConversationWorker(work);
            var profile = worker.BrowserProfile(provider);
            var config = worker.BrowserConfig(provider);
            if (!Directory.Exists(profile) || !File.Exists(config))
                throw new InvalidDataException("找不到 " + provider + " 已登录浏览器的本机配置。");
            var memberChrome = IsDefaultChrome(profile);
            string owner = null;
            if (!reservedDaily && (!memberChrome || applyDailyModel || connectDailyBackup))
            {
                var token = Guid.NewGuid().ToString("D");
                var lease = GeminiTabLease.Run(work, target, token, false, processScoped: true,
                    purpose: GeminiTabLease.ModelSelection, daily: memberChrome || applyDailyModel || connectDailyBackup);
                if (!lease.Allowed)
                    throw new InvalidDataException("Gemini 后续投递会自动应用设置。" + lease.Detail);
                owner = token;
            }
            try
            {
                if (memberChrome && (String.IsNullOrWhiteSpace(workId) ||
                    new Coordination(work).WebUrlFor(workId, "Gemini") != target))
                    throw new InvalidDataException("无法核对该工作的 Gemini 原对话。");
                var reader = worker.GetBrowserReader(config, profile);
                reader.StandardInput.WriteLine(worker.json.Serialize(new { model = provider, target, workId,
                    appliedGeminiWorkflow = worker.coordination.ReadGeminiWorkflow(),
                    executable = work.CommandExecutable, applySelection = connectDailyBackup ? null : selection,
                    connectDailyBackup, applyDailyModel }));
                reader.StandardInput.Flush();
                var read = reader.StandardOutput.ReadLineAsync();
                if (!read.Wait(TimeSpan.FromSeconds(memberChrome || connectDailyBackup || applyDailyModel ? 66 : 30)) || String.IsNullOrWhiteSpace(read.Result))
                    throw new InvalidDataException(provider + " 网页模型未确认，消息保留待投递。");
                var result = worker.json.Deserialize<ConversationSource>(read.Result);
                var expected = connectDailyBackup ? "已连接日常 Chrome 后备" : "已确认模型";
                if (result == null || result.Thread != target || result.State != expected)
                    throw new InvalidDataException(result == null ? provider + " 网页模型未确认。" : result.State);
            }
            finally
            {
                try { worker.StopBrowserReader(); }
                finally { if (owner != null) GeminiTabLease.Run(work, target, owner, true); }
            }
        }

        private Process GetBrowserReader(string config, string profile, bool probeOnly = false, bool deepSeekSession = false)
        {
            string key = probeOnly ? "probe|" + profile : config + "|" + File.GetLastWriteTimeUtc(config).Ticks + "|" + profile;
            if (deepSeekSession) key = "deepseek|" + key;
            if (browserReader != null && !browserReader.HasExited && browserReaderKey == key) return browserReader;
            StopBrowserReader();
            string python = Environment.GetEnvironmentVariable("DAILY_WORK_DESK_PYTHON") ?? "python.exe";
            string args = Quote(ExtractReaderModule(probeOnly)) + " " + Quote(config) + " " + Quote(profile.TrimEnd(Path.DirectorySeparatorChar));
            if (deepSeekSession) args = Quote(ExtractReaderModule(false)) + " --deepseek-local-session " +
                Quote(config) + " " + Quote(profile.TrimEnd(Path.DirectorySeparatorChar)) + " " + Quote(work.CommandExecutable);
            var readerStart = new ProcessStartInfo(python, args) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            // DIAG-MARK deepseek-tail: let the reader write de-identified tail diagnostics into the work data directory.
            readerStart.EnvironmentVariables["DWD_DATA_DIRECTORY"] = work.DirectoryPath;
            browserReader = Process.Start(readerStart);
            browserReader.BeginErrorReadLine();
            browserReaderKey = key;
            return browserReader;
        }

        private void StopBrowserReader()
        {
            if (browserReader == null) return;
            using (var reader = browserReader)
            {
                browserReader = null;
                if (reader.HasExited) return;
                try { reader.StandardInput.Close(); }
                catch (IOException) { }
                if (!reader.WaitForExit(4500) && !reader.HasExited) reader.Kill();
            }
        }

        internal string ExtractReaderModule(bool probeOnly)
        {
            byte[] body;
            using (var stream = typeof(ConversationWorker).Assembly.GetManifestResourceStream("DailyWorkDesk.ConversationWebReader.py"))
            using (var content = new MemoryStream())
            {
                stream.CopyTo(content);
                body = content.ToArray();
            }
            byte[] rendering;
            using (var stream = typeof(ConversationWorker).Assembly.GetManifestResourceStream("DailyWorkDesk.GeminiBackgroundRendering.cjs"))
            using (var content = new MemoryStream())
            {
                stream.CopyTo(content);
                rendering = content.ToArray();
            }
            using (var sha = SHA256.Create())
                body = body.Concat(Encoding.UTF8.GetBytes("\n# Rendering adapter: " +
                    BitConverter.ToString(sha.ComputeHash(rendering)).Replace("-", "") + "\n")).ToArray();
            string suffix;
            using (var sha = SHA256.Create())
                suffix = BitConverter.ToString(sha.ComputeHash(body)).Replace("-", "");
            string directory = probeOnly ? Path.Combine(Path.GetTempPath(), "DailyWorkDesk") :
                Path.Combine(work.DirectoryPath, "shared-conversations");
            string module = Path.Combine(directory, "ConversationWebReader-" + suffix + ".py");
            string adapter = Path.ChangeExtension(module, ".rendering.cjs");
            if (!File.Exists(adapter) || !File.ReadAllBytes(adapter).SequenceEqual(rendering))
            {
                Directory.CreateDirectory(directory);
                string stage = adapter + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(stage, rendering);
                    if (File.Exists(adapter)) File.Replace(stage, adapter, null);
                    else File.Move(stage, adapter);
                }
                finally { if (File.Exists(stage)) File.Delete(stage); }
            }
            if (!File.Exists(module) || !File.ReadAllBytes(module).SequenceEqual(body))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(module));
                string stage = module + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(stage, body);
                    if (File.Exists(module)) File.Replace(stage, module, null);
                    else File.Move(stage, module);
                }
                finally { if (File.Exists(stage)) File.Delete(stage); }
            }
            return module;
        }

        private void ReportBrowserWait(string workId, string agent, string target, string state, string key,
            bool collectGemini = true, bool direct = false)
        {
            browserRetry[key] = DateTime.UtcNow.AddSeconds(direct ? 4 : 30);
            if (agent == "Gemini" && (!collectGemini || !CanReadGeminiOriginal(workId, target))) return;
            PublishBrowserState(workId, agent, target, state);
            if (agent == "Gemini") chat.ReportGeminiFirstRead(workId, target, state);
        }

        // The footer consumes ConversationSource; do not manufacture a history snapshot for a state-only result.
        private void PublishBrowserState(string workId, string agent, string target, string state)
        {
            chat.Ingest(workId, agent, new ConversationSource { Thread = target, State = state });
        }
    }
}
