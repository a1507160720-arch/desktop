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
    internal sealed class WorkBuddyHistory
    {
        internal const string Provider = "WorkBuddy";
        internal const string Generating = "生成中";
        internal const string ListeningPaused = "WorkBuddy 监听已暂停";
        private readonly WorkStore store;
        private readonly Coordination coordination;
        private readonly SharedConversation conversation;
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
            conversation = new SharedConversation(store, coordination, new DispatchQueue(store));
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
            if (route == null || route.WorkRoutes == null || !route.WorkRoutes.Values.Any(entry => entry != null && entry.WorkBuddy != null)) return;
            bool listenByDefault = ModelSettings.Read(store.DirectoryPath).DefaultWorkBuddyListening;
            foreach (var work in store.Read(WorkStore.Now.Date).Work)
            {
                if (requestedWork != null && requestedWork != work.WorkId) continue;
                var buddy = WorkBindings.WorkBuddyContact(route, work.WorkId);
                if (!buddy.Dedicated) continue;
                TryRead(() => {
                    if (conversation.WorkBuddyListeningOverride(work.WorkId) ?? listenByDefault)
                        Refresh(work, route, buddy.Target);
                    else
                        Pause(work.WorkId, buddy.Target);
                });
            }
        }

        private void Pause(string workId, string target)
        {
            string paused = target + "|" + ListeningPaused;
            string previous;
            if (revisions.TryGetValue(workId, out previous) && previous == paused) return;
            if (conversation.PauseWorkBuddyHistory(workId, target)) revisions[workId] = paused;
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

        private void Refresh(WorkEvent work, CoordinationRoute route, string target)
        {
            var codexContact = WorkBindings.Describe(route, work).Contacts.Single(c => c.Agent == "Codex");
            string folder = codexContact.Dedicated ? CodexFolder(codexContact.Target) : null;
            var session = WorkBuddySessions.Inspect(target, Path.Combine(home, "workbuddy.db"));
            var source = new ConversationSource { Thread = target, Messages = new List<ConversationMessage>() };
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
            }
            var file = path == null ? null : new FileInfo(path);
            string revision = target + "|" + folder + "|" + source.State + "|" + path + "|" +
                (session == null ? "" : session.Status) + "|" +
                (file == null ? "" : file.Length + ":" + file.LastWriteTimeUtc.Ticks);
            string previous;
            if (revisions.TryGetValue(work.WorkId, out previous) && previous == revision) return;
            if (path != null)
            {
                // While the session is generating, the last log row is an intermediate progress
                // note with a fresh Id; defer it until the turn completes to avoid duplicate replies.
                string latestQuestion;
                var messages = ReadLog(path, WorkBindings.WorkBuddyId(target), folder, session.Status == "completed", out latestQuestion);
                if (messages == null)
                {
                    source.State = "WorkBuddy 日志目录待核对";
                    source.WorkBuddyDirectoryAligned = false;
                }
                else
                {
                    source.Messages = messages;
                    if (source.State == Generating) source.WorkBuddyGeneratingQuestionId = latestQuestion;
                }
            }
            if (conversation.CollectWorkBuddyHistory(work.WorkId, source)) revisions[work.WorkId] = revision;
        }

        internal WorkBuddySession OpenDeliverySession(WorkEvent work, string target, out string path)
        {
            path = null;
            var binding = WorkBindings.Describe(coordination.Route(), work);
            var buddy = binding.Contacts.Single(contact => contact.Agent == Provider);
            var codexContact = binding.Contacts.Single(contact => contact.Agent == "Codex");
            if (!buddy.Dedicated || buddy.Target != target || !codexContact.Dedicated) return null;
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

        private static List<ConversationMessage> ReadLog(string path, string sessionId, string folder,
            bool includePending, out string latestQuestion)
        {
            latestQuestion = null;
            var rows = new List<ConversationMessage>();
            var roots = new Dictionary<string, string>(StringComparer.Ordinal);
            var serializer = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
            string question = null;
            ConversationMessage pending = null;
            string turnQuestion = null;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    var row = Decode(serializer, line);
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
                        if (text != null && time != null)
                        {
                            var message = new ConversationMessage { Id = id, Author = user ? "用户" : Provider, Text = text,
                                QuestionId = user ? null : root ?? "", RecordedAt = time,
                                WorkBuddyRequestId = Text(Value(row, "providerData") as Dictionary<string, object>, "conversationRequestId"),
                                WorkBuddyEffectiveModel = Text(Value(row, "providerData") as Dictionary<string, object>, "model") };
                            if (user)
                            {
                                // One desktop reply can span several assistant log rows (progress notes plus
                                // the final answer). Keep only the last row of a turn so the shared timeline
                                // records one reply per question, matching what the user sees in the client.
                                latestQuestion = question = root = id;
                                rows.Add(message);
                            }
                            else
                            {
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
            if (pending != null && includePending)
            {
                if (String.IsNullOrEmpty(pending.QuestionId)) pending.QuestionId = turnQuestion ?? "";
                rows.Add(pending);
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
                var source = Source(workId, WorkBuddyHistory.Provider);
                if (source != null && source.Thread == target && source.State != WorkBuddyHistory.ListeningPaused)
                {
                    source.State = WorkBuddyHistory.ListeningPaused;
                    source.WorkBuddyGeneratingQuestionId = null;
                    Write(Path.Combine(WorkFolder(workId), WorkBuddyHistory.Provider + ".json"), source);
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
