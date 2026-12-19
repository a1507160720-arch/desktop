using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal sealed class RequestItem
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Destination { get; set; }
        public string Target { get; set; }
        public string Body { get; set; }
        public string WorkId { get; set; }
        public string State { get; set; }
        public string CreatedAt { get; set; }
        public string UpdatedAt { get; set; }
        public string Receipt { get; set; }
        public List<RequestAttachment> Attachments { get; set; }
        public string AttachmentShareUrl { get; set; }
        public string SummaryDraft { get; set; }
        public string MentionContext { get; set; }
        public string SharedWorkContext { get; set; }
        public bool GeminiDirect { get; set; }
        public string GeminiReplyRoot { get; set; }
        public string AssistantAction { get; set; }
        internal bool Delivered;
        internal string GeminiQuestionReceipt;
        internal string WorkBuddyClaim, WorkBuddyDesktopBaseline, WorkBuddyDesktopBodyHash, WorkBuddyDesktopClaimedAt, WorkBuddyDesktopVerifiedAt, WorkBuddyNativeQuestionId, WorkBuddyNotifiedCodex;
        internal bool? WorkBuddySendAttempted;
        internal WorkBuddyOptions WorkBuddyOptions;
    }

    internal sealed class RequestAttachment
    {
        internal static readonly Regex KeyPattern = new Regex(@"\A[a-f0-9]{32}/[1-9][0-9]*(?:\.[A-Za-z0-9]{1,12})?\z");
        public string Name { get; set; }
        public string StorageKey { get; set; }
        public long Bytes { get; set; }
    }

    internal sealed class RequestFileDraft
    {
        internal string Name;
        internal string SourcePath;
        internal byte[] ImageBytes;
        internal FileStream GroupSnapshot;
        internal string PinnedDigest;

        internal void CopyTo(Stream file)
        {
            if (PinnedDigest!=null && GroupSnapshot==null)
                throw new InvalidDataException("知识附件尚未按所选版本核验。");
            if (ImageBytes!=null) { file.Write(ImageBytes,0,ImageBytes.Length); return; }
            if (GroupSnapshot!=null) {
                lock (GroupSnapshot) {
                    GroupSnapshot.Position=0;
                    GroupSnapshot.CopyTo(file);
                }
                return;
            }
            using (var source=OpenSource(SourcePath)) {
                long length=source.Length;
                DateTime modified=File.GetLastWriteTimeUtc(SourcePath);
                source.CopyTo(file);
                if (file.Length!=length || source.Length!=length || File.GetLastWriteTimeUtc(SourcePath)!=modified)
                    throw new IOException("「" + Name + "」在复制时发生变化。请在保存完成后重试。");
            }
        }

        internal static FileStream OpenSource(string path)
        {
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (IOException error)
            {
                if (error.HResult != unchecked((int)0x80070020) && error.HResult != unchecked((int)0x80070021)) throw;
                throw new IOException("「" + Path.GetFileName(path) + "」无法读取，其他程序正在锁定文件。请关闭该文件或另存副本后重试。", error);
            }
        }
    }

    internal sealed partial class DispatchQueue
    {
        internal const int RequestBodyLimit = 4000;
        internal const string DotDestination = "Dot";
        internal static readonly string[] Destinations = { DotDestination, "Gemini", "DeepSeek", "Codex", WorkBuddyHistory.Provider };
        internal static readonly System.Collections.ObjectModel.ReadOnlyCollection<string> States =
            Array.AsReadOnly(new[] { "待转交", "已转交", "处理中", "待验收", "完成", "受阻", "已取消" });
        internal const string Pending = "待转交";
        // Older workers only claim the persisted pending state.
        private const string WorkBuddyVersionHolding = "受阻";
        private const string WorkBuddyDesignReviewHoldingReceipt = "等待支持设计复核的工作台投递。\n";
        private const string WorkBuddyFlagHoldingReceipt = "等待支持委派审核的工作台投递。\n";
        private const string Unlinked = "无关联工作";
        private static readonly Dictionary<string, string[]> Transitions = new Dictionary<string, string[]> {
            { Pending, new[] { "已转交", "处理中", "受阻", "已取消" } },
            { "已转交", new[] { "处理中", "待验收", "受阻", "已取消" } },
            { "处理中", new[] { "已转交", "待验收", "受阻", "已取消" } },
            { "待验收", new[] { "完成", "处理中", "受阻", "已取消" } },
            { "受阻", new[] { Pending, "已转交", "处理中", "已取消" } },
            { "完成", new string[0] },
            { "已取消", new string[0] }
        };
        private readonly WorkStore work;
        private readonly WorkStore requests;
        private readonly WorkStore feedback;

        internal DispatchQueue(WorkStore work, string storageRoot = null, bool preserveBody = false)
        {
            this.work = work;
            string directory = storageRoot ?? work.DirectoryPath;
            requests = new WorkStore(Path.Combine(directory, "requests"), Transitions.Keys.ToArray(),
                preserveBody ? Coordination.AssistantBodyLimit : RequestBodyLimit, true, preserveBody);
            feedback = new WorkStore(Path.Combine(directory, "feedback"), new[] { "反馈" }, 4000);
        }

        internal string Revision() { return requests.Revision() + "|" + feedback.Revision(); }
        internal string RequestRevision() { return requests.Revision(); }
        internal string FeedbackRevision() { return feedback.Revision(); }

        internal List<WorkEvent> ReadFeedback(string workId)
        {
            return feedback.Events().Where(item => workId == null || item.WorkId == workId).Reverse()
                .OrderByDescending(item => item.RecordedAt, StringComparer.Ordinal).ToList();
        }


        // Native receipt identity may only be recorded by the verified Gemini original-page path.
        // Link, request, recipient and work must all agree; text similarity alone cannot close a request.
        internal Dictionary<string,string> VerifiedGeminiFeedback(IEnumerable<RequestItem> requests)
        {
            var eligible = requests.Where(r => r.Destination == "Gemini" && r.Delivered &&
                !String.IsNullOrWhiteSpace(r.Target) && !String.IsNullOrWhiteSpace(r.GeminiQuestionReceipt))
                .ToDictionary(r => r.Id, StringComparer.Ordinal);
            var byId = new Dictionary<string,string>(StringComparer.Ordinal);
            if (eligible.Count == 0) return byId;
            foreach (var entry in ReadFeedback(null))
            {
                RequestItem request;
                if (entry.Project == "Gemini" && entry.Status == "反馈" && entry.Next != null &&
                    eligible.TryGetValue(entry.Next, out request) && request.WorkId == entry.WorkId &&
                    request.Target == entry.Link && !String.IsNullOrWhiteSpace(entry.GeminiNativeReplyId) &&
                    !String.IsNullOrWhiteSpace(entry.Note) && !byId.ContainsKey(request.Id))
                    byId.Add(request.Id, entry.GeminiNativeReplyId);
            }
            return byId;
        }

        internal void ReconcileVerifiedGeminiFeedback()
        {
            var cutoff = PendingInbox.Read(work.DirectoryPath);
            var ids = VerifiedGeminiFeedback(Read().Where(r => r.State == "待验收" && PendingInbox.Includes(cutoff, r.CreatedAt)));
            foreach (var kv in ids)
                Coordination.WithTicketLock(kv.Key, () => {
                    var item = Read().SingleOrDefault(x => x.Id == kv.Key);
                    if (item == null || item.State != "待验收") return false;
                    if (!VerifiedGeminiFeedback(new[] { item }).ContainsKey(kv.Key)) return false;
                    Update(item.Id, "完成", "Gemini 原页回复已核实并关联原请求。");
                    return true;
                });
        }

        internal ImportResult ImportFeedback(string file)
        {
            var incoming = new Dictionary<string, string>(StringComparer.Ordinal);
            return feedback.Import(file, FeedbackValidator(), ReplyMarkdown.BodyLimit, (item, previous) => {
                string body = item.Note;
                bool modelReply = ReplyMarkdown.Supports(item.Project) && !IsViewReceipt(item);
                if (!modelReply && body.Trim().Length > ReplyMarkdown.CardLimit)
                    throw new InvalidDataException("状态回执最多 4000 字符。");
                item.Note = (modelReply ? ReplyMarkdown.CardText(body) : body).Trim();
                if (!modelReply) return null;
                if (previous == null)
                {
                    incoming.Add(item.EventId, body);
                    return () => ReplyMarkdown.ArchiveEvent(work.DirectoryPath, item, item.Project, body);
                }
                string recorded;
                if (!incoming.TryGetValue(item.EventId, out recorded))
                    recorded = ReplyMarkdown.FullEventText(work.DirectoryPath, previous);
                if (body.Trim() != previous.Note && body.Trim() != recorded.Trim())
                    throw new InvalidDataException("反馈 " + item.EventId + " 的原文不同。本批未写入。");
                return null;
            });
        }

        internal const string Viewed = "已查看";

        internal static bool IsViewReceipt(WorkEvent item)
        {
            return item.Project == DotDestination && item.Title == Viewed;
        }

        internal ImportResult RecordDotView(string workId, string receiptId, string viewedAt)
        {
            if (String.IsNullOrWhiteSpace(receiptId)) throw new InvalidDataException("请提供稳定的 Dot 查看回执 ID。");
            return feedback.ImportEvent(new WorkEvent {
                EventId = "dot-view-" + receiptId, WorkId = workId, RecordedAt = viewedAt,
                Project = DotDestination, Title = Viewed, Status = "反馈", Source = "Dot 查看回执",
                Note = "Dot 已查看工作进展。", Milestones = new List<string>()
            }, FeedbackValidator());
        }

        internal ImportResult ImportDotSummary(WorkEvent item)
        {
            return feedback.ImportEvent(item, FeedbackValidator());
        }

        internal void AddFeedback(string workId, string destination, string body, string source, string link, string requestId,
            string geminiNativeReplyId = null)
        {
            var entry = new WorkEvent { EventId = "feedback-" + Guid.NewGuid().ToString("N"), WorkId = workId,
                Project = destination, Title = "反馈", Status = "反馈", Note = body, Source = source,
                RecordedAt = WorkStore.Now.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                Milestones = new List<string>(), Next = requestId, Link = link, GeminiNativeReplyId = geminiNativeReplyId };
            bool modelReply = ReplyMarkdown.Supports(destination);
            if (modelReply) entry.Note = ReplyMarkdown.CardText(body);
            var validate = FeedbackValidator(nativeGeminiReceipt: geminiNativeReplyId != null);
            feedback.ImportEvent(entry, item => {
                validate(item);
                if (modelReply) ReplyMarkdown.ArchiveEvent(work.DirectoryPath, item, destination, body);
            });
        }

        private Action<WorkEvent> FeedbackValidator(bool dotExecutionDelivery = false, bool nativeGeminiReceipt = false)
        {
            var workIds = new HashSet<string>(work.Read(WorkStore.Now.Date).Work.Select(item => item.WorkId));
            var byId = Read().ToDictionary(item => item.Id);
            return item =>
            {
                RequestItem request = null;
                if (item.Next != null) byId.TryGetValue(item.Next, out request);
                if (!dotExecutionDelivery && (item.EventId.StartsWith(DotExternalPrefix, StringComparison.Ordinal) ||
                    (request != null && IsDotTask(request))))
                    throw new InvalidDataException("Dot 执行事项须用领取凭证登记回复。");
                if (item.GeminiNativeReplyId != null && (!nativeGeminiReceipt || request == null ||
                    request.GeminiQuestionReceipt == null || request.Target != item.Link))
                    throw new InvalidDataException("Gemini 原生回复编号须由本轮原页回执登记。");
                bool directDotChat = dotExecutionDelivery && IsDotChatMessage(request) &&
                    request.WorkId == item.WorkId && item.Project == DotDestination;
                if ((!workIds.Contains(item.WorkId) && !directDotChat) || !Destinations.Contains(item.Project))
                    throw new InvalidDataException("反馈必须关联已有工作及一个可选接手方。");
                if (item.Next != null && (request == null || request.WorkId != item.WorkId || request.Destination != item.Project))
                    throw new InvalidDataException("反馈关联请求必须属于同一项工作和接手方。");
            };
        }

        internal List<RequestItem> Read()
        {
            return requests.Events().GroupBy(x => x.WorkId)
                .Select(group => {
                    var item = ToItem(group.First(), group.Last());
                    item.Delivered = group.Any(entry => entry.Status == "已转交" || entry.Status == "待验收" || entry.Status == "完成") ||
                        (item.Destination == DotDestination && group.Any(entry => entry.Status == "处理中" &&
                            entry.EventId.StartsWith("dot-claim-", StringComparison.Ordinal) && entry.Blocker == DotClaimReceipt));
                    if (item.Destination == WorkBuddyHistory.Provider)
                    {
                        var cliClaim = group.LastOrDefault(entry => WorkBuddyDelivery.ClaimId(entry.Blocker) != null);
                        item.WorkBuddyClaim = cliClaim == null ? null : WorkBuddyDelivery.ClaimId(cliClaim.Blocker);
                        if (cliClaim != null)
                            item.WorkBuddySendAttempted = group.SkipWhile(entry => entry != cliClaim)
                                .Where(entry => entry.Status == "处理中")
                                .Select(entry => WorkBuddyDelivery.ReadCliSendCheckpoint(entry.Blocker, item.WorkBuddyClaim))
                                .LastOrDefault(attempted => attempted.HasValue);
                        string holding = WorkBuddyHoldingPrefix(item.Destination, item.Id, item.Title, item.SharedWorkContext);
                        item.WorkBuddyNotifiedCodex = group.Select(entry => WorkBuddyDelivery.NotifiedCodex(
                            IsWorkBuddyVersionHeld(entry, holding) ? entry.Blocker.Substring(holding.Length) : entry.Blocker))
                            .LastOrDefault(thread => thread != null);
                        var desktop = group.LastOrDefault(entry => WorkBuddyDelivery.DesktopBaseline(entry.Blocker) != null);
                        item.WorkBuddyDesktopBaseline = desktop == null ? null : WorkBuddyDelivery.DesktopBaseline(desktop.Blocker);
                        item.WorkBuddyDesktopBodyHash = desktop == null ? null : WorkBuddyDelivery.DesktopBodyHashFromClaim(desktop.Blocker);
                        item.WorkBuddyDesktopClaimedAt = desktop == null ? null : desktop.RecordedAt;
                        item.WorkBuddyOptions = cliClaim != null ? WorkBuddyDelivery.ClaimOptions(cliClaim.Blocker, "default") :
                            desktop == null ? null : WorkBuddyDelivery.ClaimOptions(desktop.Blocker, "fullAccess");
                        var verified = group.LastOrDefault(entry => entry.Blocker == WorkBuddyDelivery.DesktopVerifiedReceipt);
                        item.WorkBuddyDesktopVerifiedAt = verified == null ? null : verified.RecordedAt;
                        item.WorkBuddyNativeQuestionId = group.Select(entry => WorkBuddyDelivery.NativeQuestionId(entry.Blocker))
                            .LastOrDefault(receipt => receipt != null);
                        item.WorkBuddyNativeQuestionId = group.Select(entry => WorkBuddyDelivery.RecoveredNativeQuestion(entry.Blocker))
                            .LastOrDefault(receipt => receipt != null) ?? item.WorkBuddyNativeQuestionId;
                        item.Delivered = item.WorkBuddyNativeQuestionId != null;
                    }
                    if (item.Destination == "Gemini")
                    {
                        var receipts = group.Where(e => e.Status == "已转交" && e.Next == item.Target &&
                            (e.Blocker ?? "").StartsWith(WebRelay.DirectReceipt, StringComparison.Ordinal))
                            .Select(e => e.Blocker.Substring(WebRelay.DirectReceipt.Length)).Distinct().Take(2).ToArray();
                        if (receipts.Length == 1 && Regex.IsMatch(receipts[0], @"\A用户:[0-9a-fA-F]{8,64}\z"))
                            item.GeminiQuestionReceipt = receipts[0];
                    }
                    return item;
                })
                .OrderByDescending(x => x.UpdatedAt, StringComparer.Ordinal).ToList();
        }

        internal static List<RequestItem> Filter(IEnumerable<RequestItem> items, string destination, string state)
        {
            return items.Where(item => (destination == null || item.Destination == destination) &&
                (state == null || item.State == state)).ToList();
        }

        internal RequestItem Publish(string destination, string target, string title, string body, string workId,
            IList<RequestFileDraft> attachments = null, string attachmentShareUrl = null, string summaryDraft = null, string mentionContext = null,
            string sharedWorkContext = null, string assistantAction = null, string geminiReplyRoot = null, bool geminiDirect = false,
            string assignmentKey = null, WorkBuddyAttachmentHandoff workBuddyAttachmentHandoff = null, string groupKey = null)
        {
            if (!Destinations.Contains(destination)) throw new InvalidDataException("请选择接手方。");
            if (workId == DotChatWorkId && (!IsDotChatEnvelope(destination, workId, sharedWorkContext) ||
                target != null || attachmentShareUrl != null))
                throw new InvalidDataException("内置 Dot 对话只接受直接发给 Dot 的消息。");
            if (!String.IsNullOrWhiteSpace(workId) && workId != DotChatWorkId &&
                !work.Read(WorkStore.Now.Date).Work.Any(candidate => candidate.WorkId == workId))
                throw new InvalidDataException("关联工作不存在。");
            if (groupKey != null && assignmentKey != null)
                throw new InvalidDataException("群聊投递不能复用委派编号。");
            bool designReview = destination == WorkBuddyHistory.Provider && WorkBuddyDelivery.IsDesignReviewId(assignmentKey);
            bool flagAssignment = destination == WorkBuddyHistory.Provider &&
                SharedConversation.IsWorkBuddyFlagAssignment(assignmentKey, title, sharedWorkContext);
            if (workBuddyAttachmentHandoff != null)
            {
                if (!flagAssignment || (attachments != null && attachments.Count != 0))
                    throw new InvalidDataException("截图授权仅可用于同一条自动委派。");
                attachments = workBuddyAttachmentHandoff.Drafts();
            }
            if (destination == WorkBuddyHistory.Provider)
            {
                var route = new Coordination(work).Route();
                var binding = WorkBindings.WorkBuddyContact(route, workId);
                var scoped = new RequestItem { Id = groupKey, WorkId = workId, Target = target, Destination = destination };
                if (!new BotTargets(work,new Coordination(work)).Matches(scoped,binding.Dedicated ? binding.Target : null) ||
                    WorkBindings.WorkBuddyId(target) == null)
                    throw new InvalidDataException("WorkBuddy 绑定已更新，请核对原对话后重试。");
                bool withAttachments = attachments != null && attachments.Count > 0;
                if (designReview && (withAttachments || !Coordination.HasWorkBuddyDesignReviewGrant(route, workId, target,
                    SharedConversation.WorkBuddyDesignReviewGrant(sharedWorkContext))))
                    throw new InvalidDataException("WorkBuddy 设计复核须有当前授权，且仅接收本轮摘要。");
                if (flagAssignment && withAttachments && workBuddyAttachmentHandoff == null)
                    throw new InvalidDataException("WorkBuddy 自动委派只接收已核对的文字任务。");
                if ((String.IsNullOrWhiteSpace(body) && !withAttachments) || body.Length > WorkBuddyDelivery.BodyLimit ||
                    attachmentShareUrl != null || mentionContext != null ||
                    (sharedWorkContext != null && !designReview && !SharedConversation.IsBodyOnly(sharedWorkContext)) ||
                    summaryDraft != null || assistantAction != null || geminiReplyRoot != null || geminiDirect)
                    throw new InvalidDataException("WorkBuddy 原对话接收当前工作的文字或附件，其他转交信息不适用。");
            }
            var entry = new WorkEvent {
                Project = destination, Title = title, Status = designReview || flagAssignment ? WorkBuddyVersionHolding : Pending, Note = body,
                Source = String.IsNullOrWhiteSpace(workId) ? Unlinked : workId, Next = target, Link = attachmentShareUrl,
                Blocker = designReview ? WorkBuddyDesignReviewHoldingReceipt + "已登记设计复核，等待 WorkBuddy 投递。" :
                    flagAssignment ? WorkBuddyFlagHoldingReceipt + "已登记委派，等待 WorkBuddy 投递。" : null,
                AssistantSummaryDraft = summaryDraft, MentionContext = mentionContext, SharedWorkContext = sharedWorkContext,
                AssistantAction = assistantAction, GeminiReplyRoot = geminiReplyRoot, GeminiDirect = geminiDirect
            };
            if (attachments == null || attachments.Count == 0)
            {
                var saved = requests.Save(entry, assignmentKey, groupKey);
                return NotifyAfterDirectDotEnqueue(ToItem(saved, saved), assignmentKey ?? groupKey);
            }

            string batch = Guid.NewGuid().ToString("N");
            string folder = Path.Combine(requests.DirectoryPath, "attachments", batch);
            Directory.CreateDirectory(folder);
            try
            {
                entry.RequestAttachments = new List<RequestAttachment>(attachments.Count);
                for (int i = 0; i < attachments.Count; i++)
                {
                    var draft = attachments[i];
                    string extension = Path.GetExtension(draft.Name);
                    if (!Regex.IsMatch(extension, @"\A\.[A-Za-z0-9]{1,12}\z")) extension = "";
                    string storedName = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + extension;
                    using (var file = new FileStream(Path.Combine(folder, storedName), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        draft.CopyTo(file);
                        file.Flush(true);
                        entry.RequestAttachments.Add(new RequestAttachment { Name = draft.Name,
                            StorageKey = batch + "/" + storedName, Bytes = file.Length });
                    }
                }
                var saved = requests.Save(entry, assignmentKey, groupKey);
                if (assignmentKey != null && (saved.RequestAttachments == null || !saved.RequestAttachments.Any(a => a.StorageKey.StartsWith(batch + "/", StringComparison.Ordinal))))
                    Directory.Delete(folder, true);
                return NotifyAfterDirectDotEnqueue(ToItem(saved, saved), assignmentKey ?? groupKey);
            }
            catch
            {
                Directory.Delete(folder, true);
                throw;
            }
        }

        internal string AttachmentFolder(RequestItem item)
        {
            var first = item.Attachments == null ? null : item.Attachments.FirstOrDefault();
            if (first == null || !RequestAttachment.KeyPattern.IsMatch(first.StorageKey))
                throw new InvalidDataException("没有可定位的附件。");
            return Path.Combine(requests.DirectoryPath, "attachments", first.StorageKey.Split('/')[0]);
        }

        internal RequestItem Update(string id, string state, string receipt, string geminiTarget = null, bool authorizeFiles = false)
        {
            if (IsDotExecutionId(id) || (IsDirectDotId(id) &&
                IsDirectDotTask(Read().SingleOrDefault(item => item.Id == id))))
                return WithDotTaskLock(id, () => {
                    if (state != "已取消" || (File.Exists(SummaryPath("Gemini", id, "summary.md")) || File.Exists(SummaryPath("Codex", id, "summary.md"))) || feedback.Events().Any(e => e.Next == id))
                        throw new InvalidDataException("Dot 执行事项通过领取和交付登记状态。");
                    return UpdateCore(id, state, receipt, null, false);
                });
            return UpdateCore(id, state, receipt, geminiTarget, authorizeFiles);
        }

        // The CLI may start well after its claim. Hold both the membership and request locks
        // from the last identity check through the pipe write, never while waiting for a reply.
        internal bool TryWriteClaimedWorkBuddy(RequestItem expected, string claim, Func<RequestItem,bool> write)
        {
            if (expected == null || expected.Destination != WorkBuddyHistory.Provider ||
                String.IsNullOrEmpty(claim) || expected.WorkBuddyClaim != claim || expected.State != "处理中") return false;
            bool accepted = false;
            WorkBots.WithBindingLock(() => {
                accepted = WithDotTaskLock(expected.Id, () => {
                    var live = Read().SingleOrDefault(r => r.Id == expected.Id);
                    if (live == null || live.Destination != expected.Destination || live.WorkId != expected.WorkId ||
                        live.Target != expected.Target || live.WorkBuddyClaim != claim || live.State != expected.State ||
                        live.Receipt != expected.Receipt || live.UpdatedAt != expected.UpdatedAt || live.Body != expected.Body ||
                        live.Delivered || live.WorkBuddyNativeQuestionId != null) return false;
                    var coord = new Coordination(work);
                    var primary = WorkBindings.WorkBuddyContact(coord.Route(),live.WorkId);
                    if (!new BotTargets(work,coord).Matches(live,primary.Dedicated ? primary.Target : null)) return false;
                    return write(live);
                });
            });
            return accepted;
        }

        internal bool AdvanceWorkBuddy(RequestItem expected, string state, string receipt)
        {
            return WithDotTaskLock(expected.Id, () => {
                var current = Read().SingleOrDefault(item => item.Id == expected.Id);
                if (current == null || current.Destination != WorkBuddyHistory.Provider || current.Target != expected.Target ||
                    current.State != expected.State || current.UpdatedAt != expected.UpdatedAt || current.Receipt != expected.Receipt) return false;
                string holding = state == Pending ? WorkBuddyHoldingPrefix(current.Destination, current.Id, current.Title, current.SharedWorkContext) : null;
                if (holding != null)
                {
                    state = WorkBuddyVersionHolding;
                    receipt = holding + receipt;
                }
                UpdateCore(current.Id, state, receipt, workBuddy: true);
                return true;
            });
        }

        private RequestItem UpdateCore(string id, string state, string receipt, string geminiTarget = null, bool authorizeFiles = false, bool workBuddy = false)
        {
            if (String.IsNullOrWhiteSpace(receipt))
                throw new InvalidDataException("登记状态时须填写可核查的回执或原因。");
            var history = requests.Events().Where(x => x.WorkId == id).ToList();
            if (history.Count == 0) throw new InvalidDataException("请求 ID 不存在。");
            var item = history.Last();
            if (item.Project == WorkBuddyHistory.Provider && !workBuddy)
                throw new InvalidDataException("WorkBuddy 投递状态由原对话回执登记。");
            if (state == item.Status && receipt.Trim() == item.Blocker && geminiTarget == null) return ToItem(history[0], item);
            string native = workBuddy && item.Status == "受阻" && state == "待验收" ? WorkBuddyDelivery.NativeQuestionId(receipt) : null;
            var priorNative = native == null ? null : history.Select(entry => WorkBuddyDelivery.NativeQuestionId(entry.Blocker))
                .FirstOrDefault(value => value != null);
            bool recoveredBuddyReply = native != null && (priorNative == null || priorNative == native);
            if (state != item.Status && !Transitions[item.Status].Contains(state) && !recoveredBuddyReply)
                throw new InvalidDataException("不能从「" + item.Status + "」转为「" + state + "」。");
            item.Status = state;
            item.Blocker = receipt.Trim();
            if (geminiTarget != null)
            {
                item.Next = geminiTarget;
                if (authorizeFiles) item.Link = geminiTarget;
            }
            return ToItem(history[0], requests.Save(item));
        }

        private static string WorkBuddyHoldingPrefix(string provider, string id, string title, string context)
        {
            if (provider != WorkBuddyHistory.Provider) return null;
            if (WorkBuddyDelivery.IsDesignReviewId(id) && SharedConversation.WorkBuddyDesignReviewGrant(context) != null)
                return WorkBuddyDesignReviewHoldingReceipt;
            return SharedConversation.IsWorkBuddyFlagAssignment(id, title, context) ? WorkBuddyFlagHoldingReceipt : null;
        }

        private static RequestItem ToItem(WorkEvent first, WorkEvent latest)
        {
            string holding = WorkBuddyHoldingPrefix(first.Project, first.WorkId, first.Title, first.SharedWorkContext);
            bool held = IsWorkBuddyVersionHeld(latest, holding);
            return new RequestItem {
                Id = latest.WorkId, Title = first.Title, Destination = first.Project, Target = latest.Next,
                Body = first.Note, WorkId = first.Source == Unlinked ? null : first.Source, State = held ? Pending : latest.Status,
                CreatedAt = first.RecordedAt, UpdatedAt = latest.RecordedAt,
                Receipt = held ? latest.Blocker.Substring(holding.Length) : latest.Blocker,
                Attachments = first.RequestAttachments ?? new List<RequestAttachment>(), AttachmentShareUrl = latest.Link,
                SummaryDraft = first.AssistantSummaryDraft, MentionContext = first.MentionContext, SharedWorkContext = first.SharedWorkContext,
                AssistantAction = first.AssistantAction, GeminiReplyRoot = first.GeminiReplyRoot, GeminiDirect = first.GeminiDirect
            };
        }

        private static bool IsWorkBuddyVersionHeld(WorkEvent entry, string holding)
        {
            return holding != null && entry.Status == WorkBuddyVersionHolding && entry.Blocker != null &&
                entry.Blocker.StartsWith(holding, StringComparison.Ordinal);
        }
    }
}
