using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    public sealed class WorkBuddyDispatchReview
    {
        public string SourceId { get; set; }
        public string SourceProvider { get; set; }
        public string SourceAuthor { get; set; }
        public string SourceTarget { get; set; }
        public string ThreadRoot { get; set; }
        public string Target { get; set; }
        public string SourceFingerprint { get; set; }
        public string RecordedAt { get; set; }
        public bool? Flag { get; set; }
        public bool FastPath { get; set; }
        public string Task { get; set; }
        public string Stage { get; set; }
        public string Reason { get; set; }
        public string Claim { get; set; }
        public string ReviewAt { get; set; }
        public string RetryAt { get; set; }
        public int Attempts { get; set; }
        public string RequestId { get; set; }
    }

    internal sealed class WorkBuddyDispatchRowStatus
    {
        public string SourceId { get; set; }
        public string SourceAuthor { get; set; }
        public string SourceProvider { get; set; }
        public string RecordedAt { get; set; }
        public bool? Flag { get; set; }
        public bool FastPath { get; set; }
        public string Task { get; set; }
        public string Stage { get; set; }
        public string Reason { get; set; }
        public int Attempts { get; set; }
        public string RetryAt { get; set; }
        public string RequestId { get; set; }
        public string DeliveryState { get; set; }
        public int? AttachmentCount { get; set; }
        public string DeliveryReceipt { get; set; }
        public string NativeQuestionId { get; set; }
        public bool HasNativeQuestionId { get; set; }
        public bool? SendAttempted { get; set; }
        public string DisplayStage { get; set; }
        public string SendEvidence { get; set; }
        public bool CanRetryReview { get; set; }
    }

    internal sealed class WorkBuddyDispatchStatus
    {
        public bool Enabled { get; set; }
        public bool Bound { get; set; }
        public int PendingReview { get; set; }
        public int PendingDelivery { get; set; }
        public int RequiresReview { get; set; }
        public WorkBuddyDispatchRowStatus[] Reviews { get; set; }
    }

    internal sealed partial class SharedConversation
    {
        private const string WorkBuddyFlagTitle = "WorkBuddy · 对话委派";
        private const string WorkBuddyReviewPending = "待审核";
        private const string WorkBuddyReviewing = "审核中";
        private const string WorkBuddyPendingDelivery = "待登记投递";
        private const string WorkBuddyQueued = "已登记投递";
        private const string WorkBuddyReviewBlocked = "需核对";
        private const int WorkBuddyReviewMaxAttempts = 8;
        private static readonly TimeSpan WorkBuddyReviewLease = TimeSpan.FromMinutes(3);
        private static readonly Regex WorkBuddyMention = new Regex(@"(?<![A-Za-z0-9_])WorkBuddy(?![A-Za-z0-9_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal Func<string, string, SidecarTransmissionReview.DispatchDecision> ReviewWorkBuddyDispatch { get; set; }

        internal static bool IsWorkBuddyFlagAssignment(RequestItem row)
        {
            return row != null && row.Destination == WorkBuddyHistory.Provider &&
                IsWorkBuddyFlagAssignment(row.Id, row.Title, row.SharedWorkContext);
        }

        internal static bool IsWorkBuddyFlagAssignment(string id, string title, string sharedContext)
        {
            return id != null && id.StartsWith("wb-assignment-", StringComparison.Ordinal) && title == WorkBuddyFlagTitle &&
                IsBodyOnly(sharedContext) && RecordedThreadRoot(sharedContext) != null;
        }

        internal bool WorkBuddyFlagDeliveryAllowed(RequestItem item)
        {
            if (!IsWorkBuddyFlagAssignment(item) || String.IsNullOrWhiteSpace(item.WorkId)) return false;
            bool allowed = false;
            WithLock(item.WorkId, () => {
                if (!WorkBuddyListeningEnabled(item.WorkId)) return;
                string sourceId = RecordedReference(item.SharedWorkContext);
                var row = WorkBuddyDispatchRows(item.WorkId).SingleOrDefault(x => x.SourceId == sourceId);
                if (row == null || row.Flag != true || (row.Stage != WorkBuddyQueued && row.Stage != WorkBuddyPendingDelivery) ||
                    row.Target != item.Target || WorkBuddyDispatchKey(item.WorkId, row.SourceId) != item.Id ||
                    item.SharedWorkContext != BodyOnlyContext(row.ThreadRoot, row.SourceId) ||
                    String.IsNullOrWhiteSpace(row.Task) || item.Body != row.Task) return;
                string problem;
                var original = CurrentWorkBuddyDispatchSource(item.WorkId, row, out problem);
                if (original == null) return;
                try
                {
                    bool waiting;
                    var handoff = ResolveWorkBuddyAttachment(item.WorkId, row, original, out waiting);
                    allowed = !waiting && (handoff == null ? item.Attachments == null || item.Attachments.Count == 0 :
                        handoff.Matches(dispatch, item));
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)) throw;
                }
            });
            return allowed;
        }

        internal bool WorkBuddyAssignmentUsesExistingTools(RequestItem item)
        {
            if (!WorkBuddyDelivery.IsAutomaticAssignment(item)) return true;
            if (!IsWorkBuddyFlagAssignment(item)) return true; // Before flag review, this queue only accepted explicit user prefixes.
            string sourceId = RecordedReference(item.SharedWorkContext);
            return WorkBuddyDispatchRows(item.WorkId).Any(row => row.SourceId == sourceId && row.Target == item.Target &&
                row.Flag == true && row.FastPath && row.SourceAuthor == "用户" && row.Task == item.Body);
        }

        private string WorkBuddyDispatchFile(string id)
        {
            return Path.Combine(WorkFolder(id), "workbuddy-dispatch.json");
        }

        private List<WorkBuddyDispatchReview> WorkBuddyDispatchRows(string id)
        {
            return Read<List<WorkBuddyDispatchReview>>(WorkBuddyDispatchFile(id)) ?? new List<WorkBuddyDispatchReview>();
        }

        private static string WorkBuddySourceText(ConversationMessage row)
        {
            return row.Author != "用户" && !String.IsNullOrWhiteSpace(row.Markdown) ? row.Markdown : row.Text;
        }

        private static string WorkBuddyDispatchKey(string id, string source)
        {
            return "wb-assignment-" + DispatchQueue.DotHash(id + "|" + source);
        }

        private static bool WorkBuddyGeneratedQuestion(string id, ConversationMessage row)
        {
            var text = (row.Text ?? "").TrimStart();
            return IsListenerNotice(text, id) || IsCodexContextWrapper(text) ||
                text.StartsWith("每日工作台 · WorkBuddy", StringComparison.OrdinalIgnoreCase) ||
                (text.StartsWith("每日工作台：", StringComparison.Ordinal) &&
                    text.IndexOf("--workbuddy-desktop-claim", StringComparison.Ordinal) >= 0) ||
                text.StartsWith("任务 · 每日工作台「问 Codex」", StringComparison.Ordinal) ||
                text.StartsWith("<codex_delegation", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("<cb_summary", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("<system-reminder", StringComparison.OrdinalIgnoreCase);
        }

        private static bool WorkBuddyGeminiEcho(string target, GeminiFirstState state, string questionId)
        {
            return state != null && state.GeminiUrl == target && state.SidecarReplies.Any(reply =>
                (!String.IsNullOrEmpty(reply.NativeId) && NativeId("Gemini", target, reply.NativeId) == questionId) ||
                (!String.IsNullOrEmpty(reply.ClickNativeId) && NativeId("Gemini", target, reply.ClickNativeId) == questionId));
        }

        private HashSet<string> WorkBuddyGeminiMirrorQuestions(string id, string target)
        {
            var delegations = Read<List<GeminiDelegation>>(GeminiDelegationPath(id)) ?? new List<GeminiDelegation>();
            return new HashSet<string>(delegations.Where(link => link != null && link.GeminiThread == target)
                .Select(link => link.GeminiQuestionId), StringComparer.Ordinal);
        }

        // Called under the same work lock as source ingestion. Persist candidates before the
        // native checkpoint is committed, then permit delivery only after that exact source is readable.
        private List<WorkBuddyDispatchReview> RecordWorkBuddyDispatch(string id, string provider, string target,
            string since, List<ConversationMessage> fresh, Dictionary<string, ConversationMessage> messages)
        {
            if (fresh.Count == 0 || !WorkBuddyListeningEnabled(id)) return null;
            DateTimeOffset cutoff;
            if (!TryBeijingTime(since, out cutoff)) return null;
            var relevant = fresh.Where(row => WorkBuddyMention.IsMatch(WorkBuddySourceText(row) ?? "")).ToList();
            if (relevant.Count == 0) return null;
            var destination = WorkBindings.WorkBuddyContact(coordination.Route(), id);
            if (!destination.Dedicated || destination.Target == null) return null;
            var reviews = WorkBuddyDispatchRows(id);
            var indexed = new HashSet<string>(reviews.Select(row => row.SourceId), StringComparer.Ordinal);
            var gemini = provider == "Gemini" ? GeminiFirstState(id) : null;
            var mirrorQuestions = provider == "Gemini" ? WorkBuddyGeminiMirrorQuestions(id, target) : null;
            bool changed = false;
            bool readyFastPath = false;
            foreach (var row in relevant)
            {
                DateTimeOffset stamp;
                if (indexed.Contains(row.Id) || row.Thread != target || row.Source != target ||
                    !TryBeijingTime(row.RecordedAt, out stamp) || stamp < cutoff) continue;
                ConversationMessage question;
                if (row.Author == "用户") question = row;
                else if ((provider != "Gemini" || !row.VerifiedGeminiReply) &&
                    (provider != "Codex" || !row.VerifiedCodexReply) ||
                    row.QuestionId == null || !messages.TryGetValue(row.QuestionId, out question)) continue;
                if (question.Author != "用户" || question.Source != target || WorkBuddyGeneratedQuestion(id, question) ||
                    WorkBuddyGeminiEcho(target, gemini, question.Id) ||
                    (row.Author == "用户" && mirrorQuestions != null && mirrorQuestions.Contains(question.Id))) continue;
                string raw = WorkBuddySourceText(row);
                // Only native user invocations bypass review. A model can write the same prefix,
                // but its proposed task still has to be interpreted as untrusted conversation data.
                string fast = row.Author == "用户" ? WorkBuddyAssignmentBody(raw) : null;
                var entry = new WorkBuddyDispatchReview {
                    SourceId = row.Id, SourceProvider = provider, SourceAuthor = row.Author, SourceTarget = target,
                    ThreadRoot = question.Id, Target = destination.Target, SourceFingerprint = DispatchQueue.DotHash(raw),
                    RecordedAt = row.RecordedAt, Stage = WorkBuddyReviewPending
                };
                try
                {
                    string material = SidecarTransmissionReview.WorkBuddyDelegationMaterial(raw);
                    if (SidecarTransmissionReview.WorkBuddyDelegationOnHold(raw))
                    {
                        entry.Flag = false;
                        entry.Stage = "已归入共享时间轴";
                    }
                    else if (String.IsNullOrEmpty(material)) continue;
                    else if (fast != null && fast == WorkBuddyAssignmentBody(material))
                    {
                        SidecarTransmissionReview.ValidateWorkBuddyDelegationText(fast);
                        entry.Flag = true;
                        entry.FastPath = true;
                        entry.Task = fast;
                        entry.Stage = WorkBuddyPendingDelivery;
                        readyFastPath = true;
                    }
                }
                catch (InvalidDataException)
                {
                    entry.Stage = WorkBuddyReviewBlocked;
                    entry.Reason = "原消息含受保护或无法安全提取的信息，保留原处，请另发最小任务摘要。";
                }
                indexed.Add(row.Id);
                reviews.Add(entry);
                changed = true;
            }
            if (changed) Write(WorkBuddyDispatchFile(id), reviews);
            return readyFastPath ? reviews : null;
        }

        private ConversationMessage CurrentWorkBuddyDispatchSource(string id, WorkBuddyDispatchReview row, out string problem)
        {
            problem = null;
            var route = coordination.Route();
            var destination = WorkBindings.WorkBuddyContact(route, id);
            var origin = Binding(id).Contacts.SingleOrDefault(c => c.Agent == row.SourceProvider && c.Dedicated);
            if (!destination.Dedicated || destination.Target != row.Target || origin == null || origin.Target != row.SourceTarget)
            {
                problem = "原对话或 WorkBuddy 绑定已变化，候选保留在共享时间轴。";
                return null;
            }
            var source = Source(id, row.SourceProvider);
            var original = source == null || source.Thread != row.SourceTarget || source.Messages == null ? null :
                source.Messages.SingleOrDefault(m => m.Id == row.SourceId);
            if (original == null) return null;
            var question = source.Messages.SingleOrDefault(m => m.Id == row.ThreadRoot);
            bool validTurn = original.Author == "用户" ? ReferenceEquals(original, question) :
                (row.SourceProvider == "Gemini" ? original.VerifiedGeminiReply :
                    row.SourceProvider == "Codex" && original.VerifiedCodexReply) && original.QuestionId == row.ThreadRoot;
            if (validTurn && question != null && question.Author == "用户" &&
                question.Source == row.SourceTarget && !WorkBuddyGeneratedQuestion(id, question) &&
                !WorkBuddyGeminiEcho(row.SourceTarget, row.SourceProvider == "Gemini" ? GeminiFirstState(id) : null, question.Id) &&
                !(row.SourceProvider == "Gemini" && row.SourceAuthor == "用户" &&
                    WorkBuddyGeminiMirrorQuestions(id, row.SourceTarget).Contains(question.Id)) &&
                original.Author == row.SourceAuthor && original.Source == row.SourceTarget &&
                DispatchQueue.DotHash(WorkBuddySourceText(original) ?? "") == row.SourceFingerprint)
                return original;
            problem = "原消息记录已变化，请从绑定原对话重新发起。";
            return null;
        }

        private bool QueueReviewedWorkBuddyDispatch(string id, WorkBuddyDispatchReview row)
        {
            if (row.Stage != WorkBuddyPendingDelivery || row.Flag != true || !WorkBuddyListeningEnabled(id)) return false;
            DateTimeOffset retry;
            if (TryBeijingTime(row.RetryAt, out retry) && retry > WorkStore.Now) return false;
            string problem;
            var original = CurrentWorkBuddyDispatchSource(id, row, out problem);
            if (original == null)
            {
                if (problem == null) return false;
                row.Stage = WorkBuddyReviewBlocked;
                row.Reason = problem;
                return true;
            }
            string body = row.Task;
            try
            {
                SidecarTransmissionReview.ValidateWorkBuddyDelegationText(row.Task);
                if (body.Length > WorkBuddyDelivery.BodyLimit)
                    throw new InvalidDataException("WorkBuddy 委派超过正文限制。");
            }
            catch (InvalidDataException)
            {
                row.Stage = WorkBuddyReviewBlocked;
                row.Reason = "拟发正文未通过本机范围核验，请另发最小任务摘要。";
                return true;
            }
            WorkBuddyAttachmentHandoff handoff;
            try
            {
                bool waiting;
                handoff = ResolveWorkBuddyAttachment(id, row, original, out waiting);
                if (waiting)
                {
                    row.Reason = "等待原请求的 Gemini 收件回执，再交接本轮截图。";
                    row.RetryAt = WorkStore.Now.AddSeconds(10).ToString("o");
                    return true;
                }
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)) throw;
                row.Stage = WorkBuddyReviewBlocked;
                row.Reason = ex is InvalidDataException ? ex.Message : "无法读取本轮截图归档，未发送委派。";
                return true;
            }
            RequestItem request;
            try
            {
                request = dispatch.Publish(WorkBuddyHistory.Provider, row.Target, WorkBuddyFlagTitle, body, id,
                    sharedWorkContext: BodyOnlyContext(row.ThreadRoot, row.SourceId), assignmentKey: WorkBuddyDispatchKey(id, row.SourceId),
                    workBuddyAttachmentHandoff: handoff);
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)) throw;
                row.Reason = "暂时无法登记到本机 WorkBuddy 队列，等待重试。";
                row.RetryAt = WorkStore.Now.AddSeconds(30).ToString("o");
                return true;
            }
            if (request.WorkId != id || request.Target != row.Target ||
                (handoff != null && (request.Attachments == null || request.Attachments.Count != 1)))
            {
                row.Stage = WorkBuddyReviewBlocked;
                row.Reason = "原消息已有不同绑定的委派记录，请核对原记录。";
                return true;
            }
            row.RequestId = request.Id;
            row.Stage = WorkBuddyQueued;
            row.Reason = null;
            row.RetryAt = null;
            return true;
        }

        private void PublishFastWorkBuddyDispatch(string id, List<WorkBuddyDispatchReview> rows)
        {
            if (rows == null) return;
            bool changed = false;
            foreach (var row in rows.Where(r => r.FastPath && r.Stage == WorkBuddyPendingDelivery))
                changed |= QueueReviewedWorkBuddyDispatch(id, row);
            if (changed) Write(WorkBuddyDispatchFile(id), rows);
        }

        internal WorkBuddyDispatchStatus ReadWorkBuddyDispatchStatus(string id)
        {
            Work(id);
            bool enabled = WorkBuddyListeningEnabled(id);
            var target = WorkBindings.WorkBuddyContact(coordination.Route(), id);
            var reviews = WorkBuddyDispatchRows(id);
            var requests = dispatch.Read().Where(r => r.Destination == WorkBuddyHistory.Provider && r.WorkId == id)
                .ToDictionary(r => r.Id, StringComparer.Ordinal);
            var projected = reviews.Select(row => {
                RequestItem request = null;
                if (row.RequestId != null) requests.TryGetValue(row.RequestId, out request);
                return WorkBuddyDispatchPresentation(row, request, enabled);
            }).ToArray();
            return new WorkBuddyDispatchStatus { Enabled = enabled, Bound = target.Dedicated && target.Target != null,
                PendingReview = projected.Count(row => row.Stage == WorkBuddyReviewPending || row.Stage == WorkBuddyReviewing),
                PendingDelivery = projected.Count(row => row.DisplayStage == "等待送达" || row.DisplayStage == "等待原生回执"),
                RequiresReview = projected.Count(row => row.DisplayStage == "需要核对"),
                Reviews = projected.Skip(Math.Max(0, projected.Length - 20)).Reverse().ToArray() };
        }

        private static WorkBuddyDispatchRowStatus WorkBuddyDispatchPresentation(WorkBuddyDispatchReview row, RequestItem request, bool enabled)
        {
            var view = new WorkBuddyDispatchRowStatus { SourceId = row.SourceId, SourceAuthor = row.SourceAuthor,
                SourceProvider = row.SourceProvider, RecordedAt = row.RecordedAt, Flag = row.Flag, FastPath = row.FastPath,
                Task = row.Task, Stage = row.Stage, Reason = row.Reason, Attempts = row.Attempts, RetryAt = row.RetryAt, RequestId = row.RequestId,
                DeliveryState = request == null ? null : request.State,
                AttachmentCount = request == null ? (int?)null : (request.Attachments == null ? 0 : request.Attachments.Count),
                DeliveryReceipt = request == null ? null : request.Receipt,
                NativeQuestionId = request == null ? null : request.WorkBuddyNativeQuestionId,
                CanRetryReview = enabled && CanRetryWorkBuddyReview(row) };
            view.HasNativeQuestionId = view.NativeQuestionId != null;
            if (row.Flag != true)
            {
                view.DisplayStage = row.Flag == false ? "仅归入共享时间轴" :
                    row.Stage == WorkBuddyReviewBlocked ? "需要核对" : row.Stage;
                return view;
            }

            bool waiting = request == null ? row.Stage == WorkBuddyPendingDelivery :
                request.State == "待转交" || request.State == "处理中";
            if (request != null && WorkBuddyDelivery.ReadCliSendCheckpoint(view.DeliveryReceipt, request.WorkBuddyClaim).HasValue)
                view.DeliveryReceipt = null;
            view.SendAttempted = request == null ? (waiting ? (bool?)false : null) : request.WorkBuddySendAttempted;
            if (view.HasNativeQuestionId)
            {
                view.SendAttempted = true;
                view.DisplayStage = "原生已送达";
                view.SendEvidence = "原生编号：有 · 已发起发送";
            }
            else if (view.SendAttempted == false || (request != null && request.WorkBuddyClaim == null &&
                request.WorkBuddyDesktopVerifiedAt == null && !WorkBuddyDelivery.NeedsReview(request) &&
                (request.State == "待转交" || request.State == "受阻" || request.State == "已取消")))
            {
                view.SendAttempted = false;
                view.DisplayStage = waiting ? "等待送达" : view.DeliveryState == "已取消" ? "已取消" : "投递受阻";
                view.SendEvidence = "原生编号：无 · 未发起发送";
                if (request != null && WorkBuddyDelivery.NeedsReview(request))
                    view.DeliveryReceipt = "领取后投递中断，正文尚未发起发送。";
            }
            else
            {
                view.DisplayStage = view.SendAttempted == true && waiting ? "等待原生回执" : "需要核对";
                view.SendEvidence = view.SendAttempted == true ? "原生编号：待确认 · 已发起发送" : "原生编号：待确认 · 发送动作待核对";
            }
            return view;
        }

        private static bool CanRetryWorkBuddyReview(WorkBuddyDispatchReview row)
        {
            return row.Flag == null && row.RequestId == null && row.Attempts > 0 &&
                (row.Stage == WorkBuddyReviewPending || (row.Stage == WorkBuddyReviewBlocked && row.Attempts >= WorkBuddyReviewMaxAttempts));
        }

        internal bool RetryWorkBuddyDispatch(string id, string sourceId)
        {
            Work(id);
            bool recorded = false;
            WithLock(id, () => {
                if (!WorkBuddyListeningEnabled(id)) throw new InvalidDataException("本工作已暂停 WorkBuddy 监听。");
                var rows = WorkBuddyDispatchRows(id);
                var row = rows.SingleOrDefault(item => item.SourceId == sourceId && CanRetryWorkBuddyReview(item));
                if (row == null) return;
                string problem;
                if (CurrentWorkBuddyDispatchSource(id, row, out problem) == null)
                    throw new InvalidDataException(problem ?? "尚未核对到本轮原消息。");
                row.Stage = WorkBuddyReviewPending;
                row.Claim = null;
                row.Attempts = 0;
                row.RetryAt = null;
                row.Reason = null;
                Write(WorkBuddyDispatchFile(id), rows);
                recorded = true;
            });
            return recorded;
        }

        internal bool ProcessWorkBuddyDispatch(string id)
        {
            if ((store.IsDemo && ReviewWorkBuddyDispatch == null) || !File.Exists(WorkBuddyDispatchFile(id))) return false;
            var now = WorkStore.Now;
            WorkBuddyDispatchReview claimed = null;
            string material = null;
            var didWork = false;
            WithLock(id, () => {
                if (!WorkBuddyListeningEnabled(id)) return;
                var rows = WorkBuddyDispatchRows(id);
                foreach (var row in rows)
                {
                    if (row.Stage == WorkBuddyPendingDelivery && QueueReviewedWorkBuddyDispatch(id, row))
                    {
                        Write(WorkBuddyDispatchFile(id), rows);
                        didWork = true;
                        return;
                    }
                    if (!CanReviewWorkBuddyDispatch(row, now)) continue;
                    string problem;
                    var original = CurrentWorkBuddyDispatchSource(id, row, out problem);
                    if (original == null && problem == null) continue;
                    if (problem != null || row.Attempts >= WorkBuddyReviewMaxAttempts)
                    {
                        row.Stage = WorkBuddyReviewBlocked;
                        row.Reason = problem ?? "已达自动审核重试上限，请核对 GPT 设置后重试。";
                        row.Claim = null;
                    }
                    else
                    {
                        row.Stage = WorkBuddyReviewing;
                        row.Claim = Guid.NewGuid().ToString("N");
                        row.ReviewAt = now.ToString("o");
                        row.Attempts++;
                        claimed = row;
                        material = WorkBuddySourceText(original);
                    }
                    Write(WorkBuddyDispatchFile(id), rows);
                    didWork = true;
                    break;
                }
            });
            if (claimed == null) return didWork;
            SidecarTransmissionReview.DispatchDecision result = null;
            string failure = null;
            try
            {
                if (WorkBuddyListeningEnabled(id))
                {
                    result = ReviewWorkBuddyDispatch != null ? ReviewWorkBuddyDispatch(claimed.SourceAuthor, material) :
                        SidecarTransmissionReview.JudgeWorkBuddyAssignment(claimed.SourceAuthor, material,
                            ModelSettings.Read(store.DirectoryPath).Gpt);
                    if (result == null || !result.flag.HasValue || (result.flag == false && result.task != null) || (result.flag == true &&
                        (String.IsNullOrWhiteSpace(result.task) || result.task.Length > 350 || result.task.IndexOfAny(new[] { '\r', '\n' }) >= 0)))
                        throw new InvalidDataException("GPT 未返回可用的 WorkBuddy 审核格式。");
                    if (result.flag == true) SidecarTransmissionReview.ValidateWorkBuddyDelegationText(result.task);
                }
            }
            catch (IOException) { failure = "GPT 审核连接异常，等待重试。"; }
            catch (UnauthorizedAccessException) { failure = "暂时无法读取 GPT 审核配置，等待重试。"; }
            catch (ArgumentException) { failure = "GPT 审核结果暂不能辨认，等待重试。"; }
            catch (InvalidDataException) { failure = "GPT 审核结果未通过核验，等待重试。"; }
            catch (InvalidOperationException) { failure = "GPT 审核暂不可用，请核对可用密钥，等待重试。"; }
            WithLock(id, () => {
                var rows = WorkBuddyDispatchRows(id);
                var row = rows.SingleOrDefault(x => x.SourceId == claimed.SourceId && x.Claim == claimed.Claim &&
                    x.Stage == WorkBuddyReviewing);
                if (row == null) return;
                row.Claim = null;
                string problem;
                var source = CurrentWorkBuddyDispatchSource(id, row, out problem);
                if (problem != null)
                {
                    row.Stage = WorkBuddyReviewBlocked;
                    row.Reason = problem;
                }
                else if (!WorkBuddyListeningEnabled(id) || source == null || (result == null && failure == null))
                {
                    row.Attempts--;
                    row.Stage = WorkBuddyReviewPending;
                    row.Reason = "等待核对当前监听状态和原消息。";
                }
                else if (failure != null)
                {
                    row.Stage = row.Attempts < WorkBuddyReviewMaxAttempts ? WorkBuddyReviewPending : WorkBuddyReviewBlocked;
                    row.Reason = row.Attempts < WorkBuddyReviewMaxAttempts ? failure : "已达自动审核重试上限。 " + failure;
                    row.RetryAt = WorkStore.Now.AddSeconds(Math.Min(300, 15 * (1 << Math.Min(5, row.Attempts - 1)))).ToString("o");
                }
                else
                {
                    row.Flag = result.flag;
                    row.Task = row.Flag == true ? result.task.Trim() : null;
                    row.Stage = row.Flag == true ? WorkBuddyPendingDelivery : "已归入共享时间轴";
                    row.Reason = null;
                    row.RetryAt = null;
                }
                Write(WorkBuddyDispatchFile(id), rows);
                if (row.Stage == WorkBuddyPendingDelivery && QueueReviewedWorkBuddyDispatch(id, row))
                    Write(WorkBuddyDispatchFile(id), rows);
            });
            return true;
        }

        private static bool CanReviewWorkBuddyDispatch(WorkBuddyDispatchReview row, DateTimeOffset now)
        {
            DateTimeOffset at;
            return (row.Stage == WorkBuddyReviewPending &&
                (!TryBeijingTime(row.RetryAt, out at) || at <= now)) ||
                (row.Stage == WorkBuddyReviewing && TryBeijingTime(row.ReviewAt, out at) && now - at >= WorkBuddyReviewLease);
        }
    }
}
