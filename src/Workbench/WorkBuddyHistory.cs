using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed partial class WorkBuddyHistory
    {
        internal const string Provider = "WorkBuddy";
        internal const string Generating = "生成中";
        internal const string ListeningPaused = "WorkBuddy 监听已暂停";
        private readonly WorkStore store;
        private readonly Coordination coordination;
        private readonly SharedConversation conversation;
        private readonly DispatchQueue queue;
        private readonly ConversationWorker codex;
        private readonly string home;
        private readonly Dictionary<string, string> logFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> codexFolders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> revisions = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly DateTimeOffset Epoch = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);

        internal WorkBuddyHistory(WorkStore store, string home = null)
        {
            this.store = store;
            this.home = home ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".workbuddy");
            coordination = new Coordination(store);
            queue = new DispatchQueue(store);
            conversation = new SharedConversation(store, coordination, queue);
            codex = new ConversationWorker(store);
        }

        internal static Task Listen(WorkStore store, CancellationToken stop)
        {
            if (store.IsDemo) return Task.FromResult(0);
            return Task.Factory.StartNew(() => new WorkBuddyHistory(store).Run(stop),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private void Run(CancellationToken stop)
        {
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.WorkBuddy." + DispatchQueue.DotHash(store.DirectoryPath.ToUpperInvariant())))
            {
                int owner;
                try { owner = WaitHandle.WaitAny(new WaitHandle[] { stop.WaitHandle, gate }); }
                catch (AbandonedMutexException) { owner = 1; }
                if (owner != 1) return;
                try
                {
                    while (!stop.IsCancellationRequested && ConversationWorker.BackgroundEnabled(store))
                    {
                        TryRead(() => Scan(null));
                        stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
                    }
                }
                finally { gate.ReleaseMutex(); }
            }
        }

        internal void Scan(string requestedWork)
        {
            var route = coordination.Route();
            if (route == null || route.WorkRoutes == null) return;
            bool listenByDefault = ModelSettings.Read(store.DirectoryPath).DefaultWorkBuddyListening;
            var confirmedTickets = queue.Read().Where(IsVerifiedReplyTicket).ToLookup(ticket => ticket.WorkId, StringComparer.Ordinal);
            foreach (var work in store.Read(WorkStore.Now.Date).Work)
            {
                if (requestedWork != null && requestedWork != work.WorkId) continue;
                var buddy = WorkBindings.WorkBuddyContact(route, work.WorkId);
                TryRead(() => {
                    var targets = conversation.BotRoutes.Joined(work.WorkId,Provider).Select(b => b.Target).ToList();
                    if (buddy.Dedicated) targets.Insert(0,buddy.Target);
                    foreach (var target in targets.Where(t=>monitorTarget==null || t==monitorTarget))
                        TryRead(() => {
                            if (conversation.WorkBuddyListeningOverride(work.WorkId) ?? listenByDefault)
                                Refresh(work,route,target,confirmedTickets[work.WorkId]);
                            else if (monitorTarget==null) Pause(work.WorkId,target);
                        });
                });
            }
        }

        private void Pause(string workId, string target)
        {
            string paused = target + "|" + ListeningPaused;
            string previous;
            if (revisions.TryGetValue(workId+"|"+target, out previous) && previous == paused) return;
            if (conversation.PauseWorkBuddyHistory(workId, target)) revisions[workId+"|"+target] = paused;
        }

        private static void TryRead(Action action)
        {
            try { action(); }
            catch (IOException error) { Program.LogRuntimeFailure(error); }
            catch (InvalidDataException error) { Program.LogRuntimeFailure(error); }
            catch (UnauthorizedAccessException error) { Program.LogRuntimeFailure(error); }
            catch (ArgumentException error) { Program.LogRuntimeFailure(error); }
            catch (InvalidOperationException error) { Program.LogRuntimeFailure(error); }
        }

        internal static bool IsVerifiedReplyTicket(RequestItem ticket)
        {
            return ticket != null && ticket.Destination == Provider && ticket.Delivered &&
                !String.IsNullOrEmpty(ticket.WorkBuddyNativeQuestionId) &&
                (ticket.State == "待验收" || ticket.State == "完成") &&
                (ticket.Receipt ?? "").StartsWith("WorkBuddy 原对话已接收 " + ticket.WorkBuddyNativeQuestionId, StringComparison.Ordinal) &&
                (ticket.Receipt.Contains(" 回复已核对") || ticket.Receipt.Contains(" 回复已归集"));
        }

        private void Refresh(WorkEvent work, CoordinationRoute route, string target, IEnumerable<RequestItem> confirmedTickets)
        {
            var codexContact = WorkBindings.Describe(route, work).Contacts.Single(c => c.Agent == "Codex");
            string folder = codexContact.Dedicated ? CodexFolder(codexContact.Target) : null;
            var session = WorkBuddySessions.Inspect(target, Path.Combine(home, "workbuddy.db"));
            var source = new ConversationSource { Thread = target, Messages = new List<ConversationMessage>() };
            bool confirmedTerminal = false;
            string path = null;
            if (folder == null) source.State = "待核对 Codex 原对话目录";
            else if (session == null) source.State = "待核对本机会话索引";
            else if (!SameFolder(folder, session.Directory)) source.State = "目录与 Codex 不一致";
            else
            {
                source.WorkBuddyDirectoryAligned = true;
                path = FindLog(WorkBindings.WorkBuddyId(target));
                source.State = path == null ? "等待 WorkBuddy 原生记录" :
                    session.Status == "working" ? Generating :
                    session.Status == "failed" ? "本轮失败" :
                    session.Status == "cancelled" || session.Status == "terminated" ? "本轮已中断" : "已同步";
                if (path != null && (session.Status == "working" || session.Status == "active"))
                {
                    var readiness = WorkBuddyReadinessPolicy.Check(session, path, target,
                        WorkBuddyRuntimeSettings.Read(store.DirectoryPath), work.WorkId, confirmedTickets);
                    confirmedTerminal = readiness == WorkBuddyReadiness.NativeTurnEnded;
                    source.State = confirmedTerminal ? "本轮结束 · 原生回执已核对" :
                        readiness == WorkBuddyReadiness.NeedsReview ? "需核对 WorkBuddy 忙闲状态" : Generating;
                }
            }
            var file = path == null ? null : new FileInfo(path);
            var verified = confirmedTickets.Where(ticket => ticket.Target == target)
                .GroupBy(ticket => ticket.WorkBuddyNativeQuestionId, StringComparer.Ordinal)
                .Where(group => group.Count() == 1).ToDictionary(group => group.Key,
                    group => group.Single().WorkBuddyOptions ?? WorkBuddyOptions.Read(store.DirectoryPath), StringComparer.Ordinal);
            string receiptRevision = String.Join(",", verified.Keys.OrderBy(id => id, StringComparer.Ordinal));
            string revision = receiptRevision + "|" + target + "|" + folder + "|" + source.State + "|" + path + "|" +
                (session == null ? "" : session.Status) + "|" +
                (file == null ? "" : file.Length + ":" + file.LastWriteTimeUtc.Ticks);
            string previous;
            if (revisions.TryGetValue(work.WorkId+"|"+target, out previous) && previous == revision) return;
            if (path != null)
            {
                // While the session is generating, the last log row is an intermediate progress
                // note with a fresh Id; defer it until the turn completes to avoid duplicate replies.
                string latestQuestion;
                var messages = ReadLog(path, WorkBindings.WorkBuddyId(target), folder, session.Status == "completed" || confirmedTerminal,
                    out latestQuestion, reply => {
                        WorkBuddyOptions options;
                        return !String.IsNullOrEmpty(reply.QuestionId) && verified.TryGetValue(reply.QuestionId, out options) &&
                            options.MatchesModel(reply.WorkBuddyEffectiveModel);
                    });
                if (messages == null)
                {
                    source.State = "WorkBuddy 日志目录待核对";
                    source.WorkBuddyDirectoryAligned = false;
                }
                else
                {
                    source.Messages = messages;
                    if (latestQuestion != null && verified.ContainsKey(latestQuestion) && messages.Any(message =>
                        message.Author == Provider && message.QuestionId == latestQuestion))
                        source.State = "本轮结束 · 原生回执已核对";
                    if (source.State == Generating || source.State == "需核对 WorkBuddy 忙闲状态") source.WorkBuddyGeneratingQuestionId = latestQuestion;
                }
            }
            if(monitorTarget!=null) { monitorProof=GroupMonitorEvidence.Capture(Provider,source); return; }
            if (conversation.CollectWorkBuddyHistory(work.WorkId, source)) revisions[work.WorkId+"|"+target] = revision;
        }

        internal WorkBuddySession OpenDeliverySession(WorkEvent work, RequestItem request, out string path)
        {
            path = null;
            var binding = WorkBindings.Describe(coordination.Route(), work);
            var buddy = binding.Contacts.Single(contact => contact.Agent == Provider);
            var codexContact = binding.Contacts.Single(contact => contact.Agent == "Codex");
            if (request.WorkId != work.WorkId || request.Destination != Provider || !codexContact.Dedicated ||
                !conversation.BotRoutes.Matches(request,buddy.Dedicated ? buddy.Target : null)) return null;
            var target = request.Target;
            var folder = CodexFolder(codexContact.Target, useCache: false);
            var session = WorkBuddySessions.Inspect(target, Path.Combine(home, "workbuddy.db"));
            if (session == null || !SameFolder(folder, session.Directory) || !Directory.Exists(folder)) return null;
            path = FindLog(WorkBindings.WorkBuddyId(target));
            return path == null ? null : session;
        }

        internal bool MatchesCodexFolder(string id, string target)
        {
            var route = coordination.Route();
            var binding = WorkBindings.BindingFor(route, id);
            if (binding == null || String.IsNullOrEmpty(binding.CodexThreadId)) return false;
            string folder = CodexFolder("codex://threads/" + binding.CodexThreadId, useCache: false);
            var session = WorkBuddySessions.Inspect(target, Path.Combine(home, "workbuddy.db"));
            return session != null && SameFolder(folder, session.Directory) && Directory.Exists(folder);
        }

        private string CodexFolder(string target, bool useCache = true)
        {
            string threadId = target.Substring(target.LastIndexOf('/') + 1);
            var path = codex.SessionFile(threadId);
            if (path == null) return null;
            string cached;
            if (useCache && codexFolders.TryGetValue(path, out cached)) return cached;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
                for (int i = 0; i < 12; ++i)
                {
                    string line = reader.ReadLine();
                    if (line == null) break;
                    var metadata = Decode(serializer, line);
                    if (Text(metadata, "type") != "session_meta") continue;
                    var payload = Value(metadata, "payload") as Dictionary<string, object>;
                    if (!String.Equals(Text(payload, "id"), threadId, StringComparison.OrdinalIgnoreCase)) return null;
                    string folder = Text(payload, "cwd");
                    if (folder != null) codexFolders[path] = folder;
                    return folder;
                }
            }
            return null;
        }

        private string FindLog(string id)
        {
            string existing;
            if (logFiles.TryGetValue(id, out existing) && File.Exists(existing)) return existing;
            var projects = Path.Combine(home, "projects");
            if (!Directory.Exists(projects)) return null;
            var matches = Directory.EnumerateDirectories(projects).Select(project => Path.Combine(project, id + ".jsonl"))
                .Where(File.Exists).Take(2).ToArray();
            if (matches.Length != 1) return null;
            logFiles[id] = matches[0];
            return matches[0];
        }

        internal static bool SameFolder(string first, string second)
        {
            if (String.IsNullOrWhiteSpace(first) || String.IsNullOrWhiteSpace(second) ||
                !Path.IsPathRooted(first) || !Path.IsPathRooted(second)) return false;
            return String.Equals(Path.GetFullPath(first).TrimEnd('\\', '/'), Path.GetFullPath(second).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);
        }

        internal static List<ConversationMessage> ReadLog(string path, string sessionId, string folder,
            bool includePending = true)
        {
            string latestQuestion;
            return ReadLog(path, sessionId, folder, includePending, out latestQuestion);
        }

        internal static List<ConversationMessage> ReadLog(string path, string sessionId, string folder,
            bool includePending, out string latestQuestion, Func<ConversationMessage, bool> verifiedReply = null, bool strict = false)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
                return ReadNativeTurns(reader,sessionId,folder,includePending,out latestQuestion,verifiedReply,strict);
        }

        internal static List<ConversationMessage> ReadNativeTurns(TextReader reader, string sessionId, string folder,
            bool includePending, out string latestQuestion, Func<ConversationMessage,bool> verifiedReply = null, bool strict = false)
        {
            latestQuestion = null;
            var rows = new List<ConversationMessage>();
            var roots = new Dictionary<string, string>(StringComparer.Ordinal);
            var serializer = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
            string question = null;
            ConversationMessage pending = null;
            string turnQuestion = null;
            var nativeQuestions = new Dictionary<string, string>(StringComparer.Ordinal);
            var byQuestion = new Dictionary<string, ConversationMessage>(StringComparer.Ordinal);
            var delayedReplies = new Dictionary<string, ConversationMessage>(StringComparer.Ordinal);
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    var row = Decode(serializer, line);
                    if (strict && row == null && !String.IsNullOrWhiteSpace(line)) return null;
                    if (Text(row, "sessionId") != sessionId) continue;
                    string cwd = Text(row, "cwd");
                    if (cwd != null && !SameFolder(cwd, folder)) return null;
                    string id = Text(row, "id");
                    if (String.IsNullOrWhiteSpace(id) || id.Length > 200 || roots.ContainsKey(id)) continue;
                    var parent = Text(row, "parentId");
                    string root = question;
                    if (parent != null && !roots.TryGetValue(parent, out root)) root = null;
                    string role = Text(row, "role");
                    bool user = role == "user";
                    if (Text(row, "type") == "message" && cwd != null && (user || role == "assistant"))
                    {
                        var meta = Value(row, "providerData") as Dictionary<string, object>;
                        string request = Text(meta, "conversationRequestId");
                        if (user && Object.Equals(true,Value(meta,"isCompactInternal")) &&
                            Object.Equals(true,Value(meta,"isCompacted")) && !Object.Equals(true,Value(meta,"startsNewUserRequest")))
                        {
                            roots[id] = root;
                            continue;
                        }
                        string originalQuestion;
                        if (user && Object.Equals(true,Value(meta,"isMeta")) && Object.Equals(false,Value(meta,"startsNewUserRequest")) &&
                            parent != null && root != null && root == latestQuestion && !String.IsNullOrEmpty(request) &&
                            nativeQuestions.TryGetValue(request,out originalQuestion) && originalQuestion == root)
                        {
                            // A same-request CLI continuation is not a second user or a new turn boundary.
                            roots[id] = root;
                            continue;
                        }
                        if (user)
                        {
                            // A user row is a turn boundary even when its text is client-injected context
                            // that must not be stored. Flush before filtering so the previous reply survives.
                            if (pending != null)
                            {
                                if (String.IsNullOrEmpty(pending.QuestionId)) pending.QuestionId = turnQuestion ?? "";
                                rows.Add(pending);
                                pending = null;
                            }
                            turnQuestion = latestQuestion = null;
                        }
                        string text = MessageText(row, user);
                        string time = Timestamp(Value(row, "timestamp"));
                        if (!user && Value(meta,"error") != null)
                        {
                            var failure = WorkBuddyFailure.FromNative(meta, Text(row,"status"), time);
                            if (failure != null)
                            {
                                string exact;
                                if (!String.IsNullOrEmpty(request) && nativeQuestions.TryGetValue(request,out exact) &&
                                    exact != null && (parent == null || root == exact))
                                {
                                    ConversationMessage owner;
                                    if (byQuestion.TryGetValue(exact,out owner))
                                    {
                                        owner.WorkBuddyFailure = failure;
                                        if (pending != null && pending.QuestionId == exact) pending = null;
                                        delayedReplies.Remove(exact);
                                        rows.RemoveAll(r => r.Author == Provider && r.QuestionId == exact);
                                        roots[id] = exact;
                                    }
                                }
                                // A provider error envelope may have output_text, but never constitutes a reply.
                                continue;
                            }
                        }
                        if (text != null && time != null)
                        {
                            var message = new ConversationMessage { Id = id, Author = user ? "用户" : Provider, Text = text,
                                QuestionId = user ? null : root ?? "", RecordedAt = time,
                                WorkBuddyRequestId = request, WorkBuddyEffectiveModel = Text(meta, "model") };
                            if (user)
                            {
                                // One desktop reply can span several assistant log rows (progress notes plus
                                // the final answer). Keep only the last row of a turn so the shared timeline
                                // records one reply per question, matching what the user sees in the client.
                                latestQuestion = question = root = id;
                                byQuestion[id] = message;
                                rows.Add(message);
                                if (!String.IsNullOrEmpty(message.WorkBuddyRequestId))
                                {
                                    string existingQuestion;
                                    if (!nativeQuestions.TryGetValue(message.WorkBuddyRequestId, out existingQuestion))
                                        nativeQuestions.Add(message.WorkBuddyRequestId, id);
                                    else if (!String.Equals(existingQuestion, id, StringComparison.Ordinal))
                                        nativeQuestions[message.WorkBuddyRequestId] = null;
                                }
                            }
                            else
                            {
                                string nativeQuestion;
                                if (!String.IsNullOrEmpty(message.WorkBuddyRequestId) &&
                                    nativeQuestions.TryGetValue(message.WorkBuddyRequestId, out nativeQuestion))
                                {
                                    // A second user turn may be written before the first assistant finishes.
                                    // Keep independent replies only with an unambiguous provider request ID.
                                    if (nativeQuestion == null ||
                                        (parent != null && root != null && root != nativeQuestion))
                                        continue;
                                    root = message.QuestionId = nativeQuestion;
                                    ConversationMessage original;
                                    if (byQuestion.TryGetValue(nativeQuestion,out original) && original.WorkBuddyFailure != null)
                                    {
                                        if (String.IsNullOrWhiteSpace(message.WorkBuddyEffectiveModel) ||
                                            Text(row,"status") != "completed") continue;
                                        original.WorkBuddyFailure = null;
                                    }
                                    if (nativeQuestion != question)
                                    {
                                        message.WorkBuddyInterleavedReply = true;
                                        delayedReplies[nativeQuestion] = message;
                                        roots[id] = root;
                                        continue;
                                    }
                                }
                                pending = message;
                                if (!String.IsNullOrEmpty(message.QuestionId)) turnQuestion = message.QuestionId;
                            }
                        }
                    }
                    roots[id] = root;
                }
            }
            // A trailing assistant row belongs to the still-open turn. Its Id changes with every
            // progress segment, so storing it on each scan would multiply replies. Only keep it
            // when the caller has confirmed the turn is finished.
            if (pending != null)
            {
                if (String.IsNullOrEmpty(pending.QuestionId)) pending.QuestionId = turnQuestion ?? "";
                if (includePending || (verifiedReply != null && verifiedReply(pending)))
                    rows.Add(pending);
            }
            foreach (var pair in delayedReplies)
            {
                    if (!includePending && (verifiedReply == null || !verifiedReply(pair.Value))) continue;
                    // One visible answer per question. Its final native segment replaces earlier segments.
                    rows.RemoveAll(item => item.Author == Provider && item.QuestionId == pair.Key);
                    rows.Add(pair.Value);
            }
            return rows;
        }

        private static string MessageText(Dictionary<string, object> row, bool user)
        {
            var content = Value(row, "content") as System.Collections.IEnumerable;
            if (content == null || content is string) return null;
            var texts = content.OfType<Dictionary<string, object>>()
                .Where(block => Text(block, "type") == (user ? "input_text" : "output_text"))
                .Select(block => Text(block, "text")).Where(text => !String.IsNullOrWhiteSpace(text))
                .Select(text => user ? UserText(text) : text).Where(text => !String.IsNullOrWhiteSpace(text));
            var joined = String.Join("\n", texts);
            return joined.Length == 0 || joined.Length > 1000000 ? null : joined;
        }

        private static string UserText(string text)
        {
            const string begin = "<user_query>", end = "</user_query>";
            text = text.Trim();
            const string reminder = "</system-reminder>";
            bool wrapped = text.StartsWith("<system-reminder", StringComparison.Ordinal);
            if (wrapped)
            {
                int close = text.LastIndexOf(reminder, StringComparison.Ordinal);
                if (close < 0) return null;
                text = text.Substring(close + reminder.Length).Trim();
            }
            // A compaction summary embeds historical <user_query> rows; none of them is a fresh
            // request. Filter only after the system-reminder wrapper is stripped, so a real
            // <user_query> carried alongside context is still recognized as a question.
            int open = text.IndexOf(begin, StringComparison.Ordinal);
            int finish = open < 0 ? -1 : text.IndexOf(end, open + begin.Length, StringComparison.Ordinal);
            if (open >= 0 && finish > open + begin.Length)
            {
                string question = text.Substring(open + begin.Length, finish - open - begin.Length).Trim();
                if (text.StartsWith("<cb_summary", StringComparison.Ordinal) ||
                    text.StartsWith("<session-reminder", StringComparison.Ordinal) ||
                    text.StartsWith("<local-command", StringComparison.Ordinal)) return null;
                return question;
            }
            return wrapped ? null : text;
        }

        private static string Timestamp(object raw)
        {
            DateTimeOffset stamp;
            var text = raw as string;
            if (text != null && SharedConversation.TryBeijingTime(text, out stamp)) return stamp.ToString("o", CultureInfo.InvariantCulture);
            long millis;
            if (!Int64.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), out millis) || millis < 0 || millis > 253402243199999L) return null;
            return Epoch.AddMilliseconds(millis).ToOffset(TimeSpan.FromHours(8)).ToString("o", CultureInfo.InvariantCulture);
        }


        // The native index may retain "active" even after its last ACP request completed.
        // This is evidence about the exact bound turn, not a general allowance for active sessions.
        internal static bool HasCompletedActiveTurn(string path, string sessionId, string folder, long afterActivityMs = 0)
        {
            if (String.IsNullOrEmpty(path) || String.IsNullOrEmpty(sessionId) || String.IsNullOrEmpty(folder)) return false;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long length = stream.Length;
                    long start = Math.Max(0L, length - 4L * 1024L * 1024L);
                    stream.Seek(start, SeekOrigin.Begin);
                    var bytes = new byte[(int)(length - start)];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int n = stream.Read(bytes, offset, bytes.Length - offset);
                        if (n == 0) return false;
                        offset += n;
                    }
                    if (bytes.Length == 0 || bytes[bytes.Length - 1] != 10 || stream.Length != length) return false;
                    var text = Encoding.UTF8.GetString(bytes);
                    if (start > 0) text = text.Substring(text.IndexOf('\n') + 1);
                    return CompletedActiveTurn(text, sessionId, folder, afterActivityMs) && stream.Length == length;
                }
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static long NativeEventTimeMs(Dictionary<string, object> row)
        {
            long value;
            return Int64.TryParse(Convert.ToString(Value(row, "timestamp"), System.Globalization.CultureInfo.InvariantCulture),
                out value) && value > 0 ? value : 0;
        }

        internal static bool CompletedActiveTurn(string tail, string sessionId, string folder, long afterActivityMs = 0)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
            string latestRequest = null;
            long requestTimeMs = 0;
            bool completed = false;
            using (var reader = new StringReader(tail ?? ""))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (String.IsNullOrWhiteSpace(line)) continue;
                    var row = Decode(serializer, line);
                    if (row == null) return false;
                    string type = Text(row, "type");
                    string role = Text(row, "role");
                    if (type == "message" && role == "user")
                    {
                        var providerData = Value(row, "providerData") as Dictionary<string, object>;
                        latestRequest = Text(row, "sessionId") == sessionId && SameFolder(Text(row, "cwd"), folder)
                            ? Text(providerData, "conversationRequestId") : null;
                        requestTimeMs = NativeEventTimeMs(row);
                        completed = false;
                    }
                    else if (type == "acp-terminal-state")
                    {
                        var meta = Value(row, "_meta") as Dictionary<string, object>;
                        var tags = (Text(meta, "baggage") ?? "").Split(',');
                        completed = !String.IsNullOrWhiteSpace(latestRequest) &&
                            SameFolder(Text(row, "cwd"), folder) &&
                            tags.Count(tag => tag == "codebuddy.session_id=" + sessionId) == 1 &&
                            tags.Count(tag => tag == "codebuddy.conversation_request_id=" + latestRequest) == 1 &&
                            Text(row, "stopReason") == "end_turn" &&
                            (afterActivityMs == 0 || (requestTimeMs > 0 && NativeEventTimeMs(row) >= afterActivityMs &&
                                NativeEventTimeMs(row) >= requestTimeMs));
                    }
                    else if (type == "reasoning" || type == "function_call" ||
                        (type == "message" && role == "assistant"))
                        completed = false;
                }
            }
            return completed;
        }

        private static Dictionary<string, object> Decode(JavaScriptSerializer serializer, string line)
        {
            if (line.Length > serializer.MaxJsonLength) return null;
            try { return serializer.DeserializeObject(line) as Dictionary<string, object>; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        private static object Value(Dictionary<string, object> value, string key)
        {
            object found;
            return value != null && value.TryGetValue(key, out found) ? found : null;
        }

        private static string Text(Dictionary<string, object> value, string key) { return Value(value, key) as string; }
    }

    internal sealed partial class SharedConversation
    {
        private string WorkBuddyListeningFile(string workId) { return Path.Combine(WorkFolder(workId), "workbuddy-listening.json"); }

        internal bool? WorkBuddyListeningOverride(string workId)
        {
            var settings = Read<Dictionary<string, bool?>>(WorkBuddyListeningFile(workId));
            bool? enabled;
            return settings != null && settings.TryGetValue("Enabled", out enabled) ? enabled : null;
        }

        internal bool WorkBuddyListeningEnabled(string workId)
        {
            return WorkBuddyListeningOverride(workId) ?? ModelSettings.Read(store.DirectoryPath).DefaultWorkBuddyListening;
        }

        internal void SetWorkBuddyListening(string workId, bool? enabled)
        {
            Work(workId);
            WithLock(workId, () => {
                if (WorkBuddyListeningOverride(workId) != enabled)
                    Write(WorkBuddyListeningFile(workId), new Dictionary<string, bool?> { { "Enabled", enabled } });
            });
        }

        internal bool PauseWorkBuddyHistory(string workId, string target)
        {
            bool paused = false;
            WithLock(workId, () => {
                if (WorkBuddyListeningEnabled(workId)) return;
                var source = SourceForTarget(workId,WorkBuddyHistory.Provider,target);
                if (source != null && source.Thread == target && source.State != WorkBuddyHistory.ListeningPaused)
                {
                    source.State = WorkBuddyHistory.ListeningPaused;
                    source.WorkBuddyGeneratingQuestionId = null;
                    Write(ConversationFile(workId,WorkBuddyHistory.Provider,target), source);
                }
                paused = true;
            });
            return paused;
        }

        internal bool CollectWorkBuddyHistory(string workId, ConversationSource source)
        {
            bool collected = false;
            WithLock(workId, () => {
                if (!WorkBuddyListeningEnabled(workId)) return;
                Ingest(workId, WorkBuddyHistory.Provider, source, verifiedWorkBuddyLog: true);
                collected = true;
            });
            return collected;
        }
    }
}
