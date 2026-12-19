using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Security.Cryptography;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed partial class UiPilotRun
    {
        public string Page { get; set; }
        public string CoordinatorThread { get; set; }
        public string ReviewerTarget { get; set; }
        public string EnabledAt { get; set; }
        public string LastProgress { get; set; }
        public string NextCycleCheck { get; set; }
        public string EvidenceVersion { get; set; }
        public string BeforeImage { get; set; }
        public string AfterImage { get; set; }
        public string GeminiReply { get; set; }
        public string GeminiDesignPost { get; set; }
        public string CandidateCommit { get; set; }
        public string FinalReview { get; set; }
        public string WakeDetail { get; set; }
        public bool Paused { get; set; }
        public UiPilotAction Reminder { get; set; }
    }

    internal sealed class UiCoordinationPilot
    {
        private readonly WorkStore store;
        private readonly WorkGroupLedger ledger;
        private readonly DispatchQueue queue;
        private readonly Coordination coordination;
        private readonly SharedConversation conversation;
        private const string PilotDirectory = "ui-coordination-pilots-v1";
        private readonly UiReviewLoopTransport transport;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly string folder;

        internal UiCoordinationPilot(WorkStore store)
        {
            this.store = store;
            ledger = new WorkGroupLedger(store.DirectoryPath);
            queue = new DispatchQueue(store);
            coordination = new Coordination(store);
            conversation = new SharedConversation(store, coordination, queue);
            transport = new UiReviewLoopTransport(store);
            folder = Path.Combine(store.DirectoryPath, PilotDirectory);
        }

        internal string[] Roots()
        {
            return Directory.Exists(folder) ? Directory.GetFiles(folder, "*.json").Select(Path.GetFileNameWithoutExtension).ToArray()
                : new string[0];
        }

        internal UiPilotRun Start(string work, string root, string ticket, string page, int cycle, int progress, int repairs)
        {
            if (store.IsDemo || cycle < 1 || progress < 1 || progress > cycle || repairs < 0 || repairs > 5 ||
                String.IsNullOrWhiteSpace(page) || page.Length > 80)
                throw new InvalidDataException("试跑周期、页面或补救次数无效。");
            return Locked(root, () => {
                var post = ledger.ReadPost(work, root);
                var dot = post.Deliveries.Single(row => row.Member == DispatchQueue.DotDestination);
                var lead = post.Deliveries.SingleOrDefault(row => row.Member == "Codex" && row.BotId == null);
                var reviewer = post.Deliveries.SingleOrDefault(row => row.Member == WorkBuddyHistory.Provider && row.BotId == null);
                if (post.LoopRootPostId != null || post.DotWakeMode != CodexDotWake.Mode || reviewer == null || lead == null || lead.Ticket != ticket ||
                    dot.Ticket != WorkGroupLedger.QueueKey(post, dot) || !post.Body.Contains(page))
                    throw new InvalidDataException("请选择已授权、已发出执行和验收请求的单页原帖。");
                var prior = Load(root);
                if (prior != null)
                {
                    if (prior.WorkId != work || prior.CoordinatorTicket != ticket || prior.Page != page ||
                        prior.CycleMinutes != cycle || prior.ProgressIntervalMinutes != progress || prior.MaxRepairs != repairs)
                        throw new InvalidDataException("这条原帖已登记为其他试跑配置。");
                    return prior;
                }
                var exact = coordination.Get(ticket);
                var route = coordination.CodexRouteFor(work);
                if (route == null || exact.Latest.Status != Coordination.Accepted || exact.ThreadId != route.ThreadId ||
                    exact.Request.Body != post.Body || exact.OwnerWorkId != work ||
                    !CodexDotWake.Supports(work, "codex://threads/" + route.ThreadId) ||
                    reviewer.Target != transport.ResolveTarget(work, WorkBuddyHistory.Provider) ||
                    !DispatchQueue.IsTaskGroupDotRelay(queue.DotTask(work, dot.Ticket)))
                    throw new InvalidDataException("Codex、Dot 或 WorkBuddy 原工单未通过同帖校验。");
                var now = WorkStore.Now;
                var run = new UiPilotRun {
                    WorkId = work, RootPostId = root, CoordinatorTicket = ticket, DotTicket = dot.Ticket,
                    Page = page, CoordinatorThread = route.ThreadId, ReviewerTarget = reviewer.Target,
                    Phase = "execute", Detail = "复用已派发的 Dot 原单，等待本页交付。",
                    CycleMinutes = cycle, ProgressIntervalMinutes = progress, MaxRepairs = repairs,
                    EnabledAt = Stamp(now), NextCycleCheck = Stamp(now.AddMinutes(cycle))
                };
                UiCoordinationPilotState.ScheduleProgress(run, now);
                new UiReviewLoop(store).RegisterSinglePagePilot(work, root, () => Save(run));
                return run;
            });
        }

        internal UiPilotRun Read(string root) { return Locked(root, () => RequireRun(root)); }

        internal static bool HasRegisteredRoot(string directory, string root)
        {
            return File.Exists(Path.Combine(directory, PilotDirectory, root + ".json"));
        }

        internal UiPilotRun Pause(string root)
        {
            return Locked(root, () => {
                var run = RequireRun(root);
                run.Paused = true;
                Save(run);
                return run;
            });
        }

        internal UiPilotRun Tick(string root)
        {
            var run = Locked(root, () => {
                var state = RequireRun(root);
                if (state.Paused || state.Phase == "done" || state.Phase == "blocked") return state;
                var route = coordination.CodexRouteFor(state.WorkId);
                if (route == null || route.ThreadId != state.CoordinatorThread ||
                    transport.ResolveTarget(state.WorkId, WorkBuddyHistory.Provider) != state.ReviewerTarget)
                    throw new InvalidDataException("试跑绑定已变化，保留在途工单。");

                var dotTicket = queue.DotTask(state.WorkId, state.DotTicket);
                var now = WorkStore.Now;
                var turns = conversation.Timeline(state.WorkId, false).ToArray();
                var original = state.Phase == "execute" ? ReadDot(state, state.RootPostId, dotTicket, turns) : null;
                var previous = state.Active;
                PublishPending(state, previous);
                var active = Observe(state, previous, turns);
                if (original != null && original.EvidenceReady) state.EvidenceVersion = original.ReplyId;
                if (active != null && active.EvidenceReady) state.EvidenceVersion = active.ReplyId;
                UiCoordinationPilotState.Advance(state, original, active);
                if (state.Active != null && state.Active != previous)
                {
                    if (state.Active.Kind == "repair")
                    {
                        state.AfterImage = null;
                        state.CandidateCommit = null;
                    }
                    state.Reminder = null;
                    if (state.Active.Member == WorkBuddyHistory.Provider)
                        state.Active.Text += "\n\n已核对的交付证据（本机）：\n原始截图：" + state.BeforeImage +
                            "\nGemini 原生回复：" + state.GeminiReply + "\n候选提交：" + state.CandidateCommit +
                            "\nGemini 示意图原帖：" + state.GeminiDesignPost +
                            "\n改后截图：" + state.AfterImage + "\n只验收这个候选。";
                }
                if (state.Phase == "done")
                {
                    state.FinalReview = active.Text;
                    Save(state);
                    return state;
                }

                if (now >= DateTimeOffset.Parse(state.NextCycleCheck, CultureInfo.InvariantCulture))
                    state.NextCycleCheck = Stamp(now.AddMinutes(state.CycleMinutes));
                var progressTicket = state.Phase == "execute" ? dotTicket :
                    state.Active != null && state.Active.Member == DispatchQueue.DotDestination && state.Active.Published
                        ? queue.DotTask(state.WorkId, state.Active.Ticket) : null;
                if (progressTicket != null) CheckProgress(state, progressTicket, turns, now);
                PublishPending(state, state.Active);
                if (progressTicket != null) PublishPending(state, state.Reminder);
                Save(state);
                return state;
            });
            if (!run.Paused && run.Phase == "done")
                FinalizeOriginal(run);
            else if (!run.Paused && run.Phase != "blocked")
            {
                Wake(run, run.Active);
                Wake(run, run.Reminder);
            }
            return run;
        }

        private void FinalizeOriginal(UiPilotRun run)
        {
            var ticket = coordination.Get(run.CoordinatorTicket);
            if (ticket.Latest.Status == Coordination.Resolved) return;
            if (ticket.Latest.Status != Coordination.Accepted || String.IsNullOrWhiteSpace(run.FinalReply) ||
                run.Active == null || run.Active.Kind != "review" || String.IsNullOrWhiteSpace(run.FinalReview))
                throw new InvalidDataException("最终验收与原协调工单不一致，保留验收回执。");
            string summary = "「" + run.Page + "」首轮已通过 WorkBuddy 验收。\n候选提交：" + run.CandidateCommit +
                "\nDot 原执行单：" + run.DotTicket + "\n交付回执：" + run.EvidenceVersion +
            "\nGemini 示意图：" + run.GeminiReply + "\nGemini 示意图原帖：" + run.GeminiDesignPost +
            "\nWorkBuddy 验收原生回执：" + run.FinalReply +
                "\n改前截图：" + run.BeforeImage + "\n改后截图：" + run.AfterImage +
                "\n补证与返工次数：" + run.RepairCount +
                "\n\n" + run.FinalReview.Substring(0, Math.Min(1300, run.FinalReview.Length));
            coordination.Acknowledge(run.CoordinatorTicket, Coordination.Resolved, summary, null);
        }

        private UiPilotObservation Observe(UiPilotRun run, UiPilotAction action, ConversationMessage[] turns)
        {
            if (action == null || !action.Published) return null;
            if (action.Member == DispatchQueue.DotDestination)
                return ReadDot(run, action.Id, queue.DotTask(run.WorkId, action.Ticket), turns);
            var read = transport.Read(Order(run, action));
            return new UiPilotObservation { State = read.State, ReplyId = read.Id, Text = read.Text };
        }

        private UiPilotObservation ReadDot(UiPilotRun run, string postId, RequestItem ticket, ConversationMessage[] turns)
        {
            if (ticket.State == "已取消" || ticket.State == "受阻")
                return new UiPilotObservation { State = "blocked", Text = ticket.Receipt };
            if (ticket.State != "完成")
                return new UiPilotObservation { State = "waiting" };
            var post = ledger.ReadPost(run.WorkId, postId);
            var row = post.Deliveries.Single(item => item.Ticket == ticket.Id);
            Func<ConversationMessage, bool> isResult = item => item.Id == "result-" + ticket.Id &&
                WorkGroupLedger.MayDisplayReply(post, row, ticket, item);
            var result = turns.SingleOrDefault(isResult);
            if (result == null)
            {
                turns = conversation.Timeline(run.WorkId, false).ToArray();
                result = turns.SingleOrDefault(isResult);
            }
            if (result == null)
                return new UiPilotObservation { State = "blocked", Text = "Dot 已结束，原单缺少可用于验收的最终交付回执。" };

            foreach (var uri in result.Files ?? new string[0])
            {
                var path = CheckedImage(uri, ticket.Id);
                if (path == null) continue;
                string name = Path.GetFileNameWithoutExtension(path);
                if (Regex.IsMatch(name, "before|原版|原始|改前|修改前", RegexOptions.IgnoreCase))
                    run.BeforeImage = path;
                if (Regex.IsMatch(name, "after|candidate|改后|修改后|候选", RegexOptions.IgnoreCase))
                    run.AfterImage = path;
            }
            string commit = Field(result.Text, "CandidateCommit", "候选提交");
            if (Regex.IsMatch(commit ?? "", @"\A[0-9a-f]{7,40}\z", RegexOptions.IgnoreCase))
                run.CandidateCommit = ResolveCommit(commit);
            string gemini = Field(result.Text, "GeminiReplyId", "Gemini 回复编号");
            if (gemini != null || run.GeminiReply != null)
                run.GeminiReply = VerifiedGeminiImage(run, gemini ?? run.GeminiReply);
            var missing = new[] {
                run.BeforeImage == null || !File.Exists(run.BeforeImage) ? "改前截图（文件名含 before 或改前）" : null,
                run.GeminiReply == null ? "本页已核验的 Gemini 示意图回复编号（GeminiReplyId）" : null,
                run.CandidateCommit == null ? "本机可核验的候选提交编号（CandidateCommit）" : null,
                run.AfterImage == null || !File.Exists(run.AfterImage) ||
                    (run.BeforeImage != null && File.Exists(run.BeforeImage) && SameImage(run.BeforeImage, run.AfterImage))
                    ? "与改前截图内容不同的改后截图（文件名含 after 或改后）" : null
            }.Where(item => item != null).ToArray();
            return new UiPilotObservation {
                State = "returned", ReplyId = result.Id, Text = result.Text, EvidenceReady = missing.Length == 0,
                Missing = String.Join("、", missing)
            };
        }

        private string VerifiedGeminiImage(UiPilotRun run, string id)
        {
            var bound = coordination.GeminiUrlFor(run.WorkId);
            var source = conversation.Source(run.WorkId, "Gemini");
            if (bound == null || source == null || source.Thread != bound || source.Messages == null) return null;
            var native = Regex.IsMatch(id, @"\Ar_[0-9a-fA-F]{8,64}\z")
                ? SharedConversation.NativeId("Gemini", bound, "Gemini:" + id) : id;
            var reply = source.Messages.SingleOrDefault(item => item.Id == native && item.Author == "Gemini" &&
                item.Source == bound && item.Thread == bound && item.VerifiedGeminiReply);
            if (reply == null || reply.GeminiArtifactNeedsOriginal ||
                !(reply.LocalGeminiFiles ?? new string[0]).Any(HasImageHeader))
                return null;
            var question = source.Messages.SingleOrDefault(item => item.Id == reply.QuestionId &&
                item.Author == "用户" && item.Source == bound && item.Thread == bound);
            if (question == null || String.IsNullOrEmpty(question.Text) || !question.Text.Contains(run.Page)) return null;
            var started = DateTimeOffset.Parse(ledger.ReadPost(run.WorkId, run.RootPostId).CreatedAt, CultureInfo.InvariantCulture);
            DateTimeOffset questionAt;
            if (!DateTimeOffset.TryParse(question.RecordedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out questionAt) ||
                questionAt < started || (!question.VerifiedUploadUser &&
                    !(question.AttachmentNames ?? new string[0]).Any(name => !String.IsNullOrWhiteSpace(name)) &&
                    !(question.Files ?? new string[0]).Any(file => !String.IsNullOrWhiteSpace(file))))
                return null;
            var progress = queue.ReadFeedback(run.WorkId).Where(item =>
                item.Project == "Dot" && item.Source == "Dot 执行进度" && item.Next == run.DotTicket).ToArray();
            var submitted = ledger.Read(run.WorkId, null).Where(post => {
                DateTimeOffset sentAt;
                if (!String.Equals((post.Body ?? "").Trim(), question.Text.Trim(), StringComparison.Ordinal) ||
                    !DateTimeOffset.TryParse(post.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out sentAt) ||
                    sentAt < started || sentAt > questionAt ||
                    !(post.AttachmentNames ?? new string[0]).Any(name => Regex.IsMatch(name ?? "", @"\.(png|jpe?g)$", RegexOptions.IgnoreCase)) ||
                    post.Deliveries.Count(item => item.Member == "Gemini" && item.Target == bound) != 1)
                    return false;
                if (post.SourcePostId == run.RootPostId) return true;
                return Regex.Matches(post.Body, @"\bDWD-[A-Za-z0-9-]{6,80}\b").Cast<Match>()
                    .Any(marker => progress.Any(item => (item.Note ?? "").Contains(marker.Value)));
            }).ToArray();
            if (submitted.Length != 1) return null;
            run.GeminiDesignPost = submitted[0].Id;
            return reply.Id;
        }

        private string CheckedImage(string value, string ticket)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || !uri.IsFile) return null;
            var path = Path.GetFullPath(uri.LocalPath);
            var directory = Path.Combine(store.DirectoryPath, "dot-deliveries", ticket) + Path.DirectorySeparatorChar;
            return path.StartsWith(directory, StringComparison.OrdinalIgnoreCase) && HasImageHeader(path) ? path : null;
        }

        private static bool HasImageHeader(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".png" && ext != ".jpg" && ext != ".jpeg") return false;
            var header = new byte[8];
            using (var file = File.OpenRead(path))
                if (file.Read(header, 0, header.Length) != header.Length) return false;
            bool png = header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            bool jpeg = header[0] == 255 && header[1] == 216 && header[2] == 255;
            return png || jpeg;
        }

        private static string Field(string text, string name, string chinese)
        {
            var pattern = @"(?m)^[ \t]*(?:" + name + "|" + chinese + @")[ \t]*[:：][ \t]*([^\s`]+)[ \t]*\r?$";
            var match = Regex.Match(text ?? "", pattern, RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : null;
        }

        private string ResolveCommit(string prefix)
        {
            try
            {
                using (var process = Process.Start(new ProcessStartInfo("git", "rev-parse --verify " + prefix + "^{commit}") {
                    WorkingDirectory = Path.GetDirectoryName(store.DirectoryPath), UseShellExecute = false,
                    CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                }))
                {
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(3000))
                    {
                        process.Kill();
                        return null;
                    }
                    string value = stdout.GetAwaiter().GetResult().Trim();
                    return process.ExitCode == 0 && Regex.IsMatch(value, @"\A[0-9a-f]{40}\z") ? value : null;
                }
            }
            catch (System.ComponentModel.Win32Exception) { return null; }
        }

        private static bool SameImage(string first, string second)
        {
            using (var hash = SHA256.Create())
            using (var before = File.OpenRead(first))
            using (var after = File.OpenRead(second))
                return hash.ComputeHash(before).SequenceEqual(hash.ComputeHash(after));
        }

        private void CheckProgress(UiPilotRun run, RequestItem ticket, ConversationMessage[] turns, DateTimeOffset now)
        {
            if (ticket.State != "处理中")
            {
                run.Reminder = null;
                return;
            }
            var evidence = turns.Where(turn => turn.Author == "Dot" && turn.QuestionId == ticket.Id + ":request" &&
                turn.Id.StartsWith("dot-progress-", StringComparison.Ordinal)).LastOrDefault();
            var key = ticket.Id + ":" + (evidence == null ? ticket.UpdatedAt : evidence.Id);
            if (run.LastProgress != key)
            {
                run.LastProgress = key;
                run.Reminder = null;
                UiCoordinationPilotState.ScheduleProgress(run, now);
            }
            if (!UiCoordinationPilotState.DueProgress(run, now)) return;
            UiCoordinationPilotState.ScheduleProgress(run, now);
            if (run.Reminder != null)
            {
                if (!run.Reminder.Published) return;
                var current = queue.DotTask(run.WorkId, run.Reminder.Ticket);
                if (current.State != "完成" && current.State != "已取消") return;
            }
            var window = now.UtcDateTime.Ticks / TimeSpan.FromMinutes(run.ProgressIntervalMinutes).Ticks;
            run.Reminder = new UiPilotAction {
                Id = DispatchQueue.DotHash(run.RootPostId + "|" + ticket.Id + "|progress|" + window).Substring(0, 32),
                Member = DispatchQueue.DotDestination, Kind = "progress", SourcePostId = run.RootPostId,
                Text = "Codex 进度检查 · " + run.Page + "\n只查看已领取的在途工单 " + ticket.Id +
                    "，请回报当前实际步骤、缺项及下一动作。继续在该执行单回填阶段证据。此单只问进度，不得重新领取或执行相同任务。"
            };
        }

        private UiReviewLoopOrder Order(UiPilotRun run, UiPilotAction action)
        {
            return new UiReviewLoopOrder {
                WorkId = run.WorkId, RootPostId = run.RootPostId, PostId = action.Id,
                Member = action.Member, Target = action.Member == DispatchQueue.DotDestination
                    ? "task-dot:" + run.WorkId : run.ReviewerTarget,
                Body = action.Text, SourcePostId = action.SourcePostId, SourceReplyId = action.SourceReplyId,
                EnabledAt = run.EnabledAt, IsCoordinationPilot = true
            };
        }

        private void PublishPending(UiPilotRun run, UiPilotAction action)
        {
            if (action == null || action.Published || run.Phase == "blocked") return;
            Save(run);
            transport.Publish(Order(run, action));
            var post = ledger.ReadPost(run.WorkId, action.Id);
            action.Ticket = post.Deliveries.Single().Ticket;
            action.Published = true;
            Save(run);
        }

        private void Wake(UiPilotRun run, UiPilotAction action)
        {
            if (action == null || !action.Published || action.Member != DispatchQueue.DotDestination ||
                !CodexDotWake.Enabled(store.DirectoryPath)) return;
            var task = queue.DotTask(run.WorkId, action.Ticket);
            if (task.State != DispatchQueue.Pending) return;
            var post = ledger.ReadPost(run.WorkId, action.Id);
            bool admitted = WithDotChild(post, () => {
                if (post.DotWakeMode == null)
                {
                    post.DotWakeMode = CodexDotWake.PilotMode;
                    ledger.Save(post);
                }
                if (post.DotWakeMode != CodexDotWake.PilotMode)
                    throw new InvalidDataException("试跑子单已绑定其他唤醒方式。");
                CodexDotWake.EnsureFastIndex(store.DirectoryPath, post);
                var path = Path.Combine(folder, "wake-admissions", post.Id + ".ref");
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                try
                {
                    using (var marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                        marker.Flush(true);
                }
                catch (IOException)
                {
                    if (File.Exists(path)) return false;
                    throw;
                }
                return true;
            });
            if (!admitted) return;
            string detail;
            CodexDotWakeDelivery.Send(store, post, post.Deliveries.Single(), out detail);
            Locked(run.RootPostId, () => {
                var latest = RequireRun(run.RootPostId);
                latest.WakeDetail = post.Id + " · " + detail;
                Save(latest);
                return true;
            });
        }

        internal T WithDotChild<T>(GroupPost post, Func<T> action)
        {
            return Locked(post.LoopRootPostId, () => {
                var run = RequireRun(post.LoopRootPostId);
                var route = coordination.CodexRouteFor(run.WorkId);
                var step = new[] { run.Active, run.Reminder }.SingleOrDefault(item => item != null && item.Id == post.Id);
                if (run.Paused || run.Phase == "done" || run.Phase == "blocked" || run.WorkId != post.WorkId ||
                    route == null || route.ThreadId != run.CoordinatorThread ||
                    transport.ResolveTarget(run.WorkId, WorkBuddyHistory.Provider) != run.ReviewerTarget ||
                    step == null || !step.Published || step.Member != DispatchQueue.DotDestination ||
                    post.Deliveries.Length != 1 || post.Deliveries[0].Ticket != step.Ticket ||
                    post.Body != step.Text || post.SourcePostId != step.SourcePostId || post.SourceReplyId != step.SourceReplyId)
                    throw new InvalidDataException("试跑子单已推进、暂停或与原帖不符。");
                return action();
            });
        }

        private string StatePath(string root) { return Path.Combine(folder, root + ".json"); }
        private UiPilotRun Load(string root)
        {
            var path = StatePath(root);
            if (!File.Exists(path)) return null;
            var run = json.Deserialize<UiPilotRun>(File.ReadAllText(path, Encoding.UTF8));
            if (run == null || run.RootPostId != root)
                throw new InvalidDataException("试跑原单状态损坏，保留现场。");
            return run;
        }

        private UiPilotRun RequireRun(string root)
        {
            var run = Load(root);
            if (run == null) throw new InvalidDataException("未登记此原帖的试跑。");
            return run;
        }

        private void Save(UiPilotRun run)
        {
            Directory.CreateDirectory(folder);
            var path = StatePath(run.RootPostId);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
                {
                    var data = Encoding.UTF8.GetBytes(json.Serialize(run));
                    file.Write(data, 0, data.Length);
                    file.Flush(true);
                }
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        private T Locked<T>(string root, Func<T> body)
        {
            if (!Regex.IsMatch(root ?? "", @"\A[0-9a-f]{32}\z"))
                throw new InvalidDataException("试跑原帖编号无效。");
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.UiCoordinationPilot." + DispatchQueue.DotHash(folder + "|" + root)))
            {
                bool taken;
                try { taken = gate.WaitOne(TimeSpan.FromSeconds(15)); }
                catch (AbandonedMutexException) { taken = true; }
                if (!taken) throw new IOException("试跑状态正在核对，稍后按原单恢复。");
                try { return body(); }
                finally { gate.ReleaseMutex(); }
            }
        }

        private static string Stamp(DateTimeOffset time) { return time.ToString("o", CultureInfo.InvariantCulture); }
    }
}
