using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace DailyWorkDesk
{
    public sealed class GeminiQueueCheck
    {
        public string At { get; set; }
        public string Detail { get; set; }
    }

    public sealed class GeminiSendProgress
    {
        public string Id { get; set; }
        public string AttemptId { get; set; }
        public string PageEpoch { get; set; }
        public string Target { get; set; }
        public string At { get; set; }
        public string Step { get; set; }
        public string Outcome { get; set; }
        public int Attachment { get; set; }
        public int Attachments { get; set; }
    }

    internal sealed class GeminiQueueRow
    {
        public string Id { get; set; }
        public string Origin { get; set; }
        public string Target { get; set; }
        public string Text { get; set; }
        public string State { get; set; }
        public string EnqueuedAt { get; set; }
        public string ExpiresAt { get; set; }
        public string ClaimAt { get; set; }
        public string ReceiptId { get; set; }
        public string Reason { get; set; }
        public GeminiQueueCheck LatestCheck { get; set; }
        public GeminiSendProgress Progress { get; set; }
        public GeminiUploadDelivery Delivery { get; set; }
        public int? Position { get; set; }
        public bool InStack { get; set; }
    }

    internal sealed class GeminiQueueSnapshot
    {
        public string WorkId { get; set; }
        public string GeminiUrl { get; set; }
        public string NextSendId { get; set; }
        public string Order { get; set; }
        public GeminiQueueRow[] Messages { get; set; }
    }

    internal sealed class WebRelay
    {
        private readonly WorkStore work;
        private readonly DispatchQueue dispatch;
        private readonly Coordination coordination;
        private readonly string provider;
        private string Command { get { return "--" + provider.ToLowerInvariant() + "-"; } }
        private static readonly Regex RequestId = new Regex(@"\Awork-[a-f0-9]{32}\z");
        private string VisualDirectory { get { return Path.Combine(work.DirectoryPath, provider.ToLowerInvariant() + "-visuals"); } }

        internal WebRelay(WorkStore work, DispatchQueue dispatch, Coordination coordination, string provider = "Gemini")
        {
            this.work = work;
            this.dispatch = dispatch;
            this.coordination = coordination;
            this.provider = provider;
        }

        private RequestItem Find(string id)
        {
            var item = dispatch.Read().SingleOrDefault(r => r.Id == id && r.Destination == provider);
            if (item == null) throw new InvalidDataException("找不到 " + provider + " 请求。");
            return item;
        }

        internal object Read(string id)
        {
            var item = Find(id);
            var browserGuidance = provider == "Gemini" ? new[] { GeminiTabLease.Guidance, GeminiTabLease.Recovery(work) } : new string[0];
            var waitGuidance = new[] { Coordination.ToolPriority, Coordination.ReplyWaitPolicy,
                "按观察到的情况记下原对话、本轮消息和等待时长。复核原对话后仍卡住或拒答，用 " + Command + "block <ID> <具体原因> 更新同一请求。确认已受阻的原请求收到了晚到回复时，用 --request-status <ID> 已转交 <核验回执> 恢复原投递状态，再回填同一请求。" };
            bool direct = IsDirect(item);
            bool selectedGemini = provider == "Gemini" && ModelSettings.Read(work.DirectoryPath).GeminiSelection() != null;
            bool trackedWebSend = direct || SharedConversation.IsShared(item.SharedWorkContext) || selectedGemini;
            if (trackedWebSend && (item.Target == null || !MatchesBinding(item)))
                throw new InvalidDataException("该请求的原对话绑定已变化，请重新核对。");
            bool shareAttachments = item.Target != null && item.AttachmentShareUrl == item.Target && SendFiles(item).Count > 0;
            item.SharedWorkContext = null;
            var guidance = new System.Collections.Generic.List<string> {
                "沿用 DesignUrl 的已有对话。核对已保存的历史和回执后再处理，请求已回传时结束。",
                "发送 Request.Body 原文。本轮附件按 ShareAttachments 和明确选择处理。历史归集及本地串号只用于本机追踪。"
            };
            if (provider == "Gemini") coordination.AddGeminiWorkflowGuidance(guidance);
            if (trackedWebSend)
            {
                guidance.Add("点击发送前运行 " + Command + "claim <ID>。" +
                    (provider == "Gemini" ? "程序会自动应用已保存的 Gemini 网页模型。" : "") +
                    "只有返回 Allowed=true 时点击一次。领取后送达不确定时，只读核对。");
            }
            guidance.AddRange(waitGuidance);
            guidance.AddRange(browserGuidance);
            if (item.SummaryDraft != null) guidance.Add("先单独请 Gemini 润色 Request.SummaryDraft，核对事实后再附到正文。");
            guidance.Add("ShareAttachments 为 true 时才上传 AttachmentDirectory 中本轮清单的副本。StorageKey 最后一段是本机文件名。");
            guidance.Add("附件有明确授权时，逐项核对网页预览及历史中的实际附件，并请模型确认能读到哪些。");
            guidance.Add("核对原对话中的实际送达和回复。用 " + Command + "sent <ID> <回执>、" + Command + "finish <ID> <实际回复> 或 " +
                Command + "block <ID> <具体原因> 登记。Gemini 回填自动生成要点图。Codex 可用 " + Command +
                "visual <ID> <PNG或图表JSON> 附上源于真实回复的图表。");
            return new { Request = item, DesignUrl = item.Target, Guidance = guidance,
                ShareAttachments = shareAttachments,
                AttachmentDirectory = item.Attachments.Count == 0 ? null : dispatch.AttachmentFolder(item) };
        }

        internal RequestItem Publish(string workId, string title, string rawBody, RequestFileDraft[] files,
            string expectedTarget, string shareTarget, string summaryDraft, bool mention = false)
        {
            var target = RequireTarget(workId);
            if (target != expectedTarget || (shareTarget != null && shareTarget != target))
                throw new InvalidDataException("绑定对话已变化，请重新核对发送目标。");
            var view = work.Read(WorkStore.Now.Date);
            var current = view.Work.SingleOrDefault(item => item.WorkId == workId);
            if (current == null || (mention && current.Status == "完成"))
                throw new InvalidDataException("关联工作不存在或已结束。");
            if (summaryDraft != null)
            {
                if (Coordination.PrepareSummary(current) != summaryDraft)
                    throw new InvalidDataException("工作摘要已变化，请重新核对预览。");
            }
            string context = mention ? Coordination.PrepareMentionContext(current) : null;
            return dispatch.Publish(provider, target, title, rawBody, workId, files, shareTarget, summaryDraft, context);
        }

        internal RequestItem PublishBodyOnly(string workId, string title, string body, IList<RequestFileDraft> files,
            string root, string reference, string expectedTarget, string groupKey = null)
        {
            string target = BoundDiscussionTarget(workId);
            if (target == null || target != expectedTarget)
                throw new InvalidDataException("原对话绑定已变更，请从工作台重新确认。");
            return dispatch.Publish(provider, target, title, body, workId, files, files.Count == 0 ? null : target,
                sharedWorkContext: SharedConversation.BodyOnlyContext(root, reference), groupKey: groupKey);
        }

        private static bool LegacyShared(RequestItem item)
        {
            return SharedConversation.IsShared(item.SharedWorkContext) && !SharedConversation.IsBodyOnly(item.SharedWorkContext);
        }

        private static List<RequestAttachment> SendFiles(RequestItem item)
        {
            return LegacyShared(item) ? new List<RequestAttachment>() : item.Attachments;
        }

        private bool MatchesBinding(RequestItem item)
        {
            return item.Destination == provider && new SharedConversation(work,coordination,dispatch).CurrentRequestTarget(item);
        }

        private string BoundDiscussionTarget(string workId)
        {
            var chat = new SharedConversation(work, coordination, dispatch);
            var contact = chat.Binding(workId).Contacts.Single(row => row.Agent == provider);
            return chat.CanCollect(workId, contact) ? contact.Target : null;
        }

        internal const string DirectQueue = "等待命令行直投绑定的 Gemini 原对话";
        private const string CodexQueuedNotice = "已通知 Codex，等待网页投递。";

        internal static bool HasLegacyCodexQueueNotice(RequestItem item)
        {
            DateTimeOffset updated;
            return (item.Destination == "Gemini" || item.Destination == "DeepSeek") && item.State == "处理中" &&
                item.Receipt == CodexQueuedNotice && SharedConversation.TryBeijingTime(item.UpdatedAt, out updated) &&
                WorkStore.Now - updated < TimeSpan.FromMinutes(30);
        }
        internal const string DirectReceipt = "Gemini 原页已收到 ";
        internal const string DirectExpired = "超过 15 分钟未投递，已过期";
        internal static readonly TimeSpan GeminiQueueLifetime = TimeSpan.FromMinutes(15);

        private static bool IsDirect(RequestItem item)
        {
            return item.Destination == "Gemini" && (item.GeminiDirect || item.GeminiReplyRoot != null);
        }

        internal static bool IsDirectPending(RequestItem item)
        {
            return item.Destination == "Gemini" && (IsDirect(item) || SharedConversation.IsShared(item.SharedWorkContext)) &&
                ((item.State == "处理中" && item.Receipt == DirectQueue) ||
                 (item.State == "已转交" && (item.Receipt ?? "").StartsWith(DirectReceipt, StringComparison.Ordinal)));
        }

        internal bool IsDirectAwaitingSend(RequestItem item)
        {
            return item.State == "处理中" && item.Receipt == DirectQueue && !File.Exists(ClaimPath(item.Id));
        }

        internal bool HasUnconfirmedDirectAttemptSince(RequestItem item, DateTimeOffset cutoff)
        {
            return item.State == "处理中" && IsDirectPending(item) &&
                File.GetLastWriteTimeUtc(ClaimPath(item.Id)) >= cutoff.UtcDateTime;
        }

        private static DateTimeOffset EnqueuedAt(RequestItem item)
        {
            return DateTimeOffset.Parse(item.CreatedAt, System.Globalization.CultureInfo.InvariantCulture);
        }

        internal static bool DirectDeadlinePassed(RequestItem item)
        {
            return WorkStore.Now - EnqueuedAt(item) >= GeminiQueueLifetime;
        }

        internal static bool IsExpiredDirectReceiptOnly(RequestItem item)
        {
            return item != null && item.GeminiQuestionReceipt == null && DirectDeadlinePassed(item);
        }

        internal List<RequestItem> ReadDirectQueue()
        {
            var pending = dispatch.Read().Where(IsDirectPending)
                .Where(item => !ExpireUnsentDirect(item) && !BlockLegacyAttachmentOnly(item)).ToList();
            var chat = new SharedConversation(work, coordination, dispatch);
            var preparing = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in pending.GroupBy(item => new { item.WorkId, item.Target }))
            {
                var active = chat.ActiveGeminiPreparation(group.Key.WorkId, group.Key.Target, requests: group);
                if (active != null && active.Kind == "direct") preparing.Add(active.Id);
            }
            return pending.OrderByDescending(item => preparing.Contains(item.Id)).ThenByDescending(EnqueuedAt).ToList();
        }

        internal bool UserSendHasPriority(string workId, string target)
        {
            return UserSendHasPriority(dispatch.Read().Where(item => item.WorkId == workId && item.Target == target));
        }

        private bool UserSendHasPriority(IEnumerable<RequestItem> rows)
        {
            var settings = ModelSettings.Read(work.DirectoryPath);
            var recentCutoff = WorkStore.Now.AddMinutes(-settings.GeminiRecoveryInterval);
            return rows.Any(item => (IsDirect(item) && item.State == "待转交" && !DirectDeadlinePassed(item)) ||
                 (IsDirectPending(item) && IsDirectAwaitingSend(item) && !DirectDeadlinePassed(item)) ||
                 (!settings.SendCurrentOnly && HasUnconfirmedDirectAttemptSince(item, recentCutoff)));
        }

        internal GeminiQueueSnapshot ReadGeminiQueue(string workId, string selected = null)
        {
            var conversation = new SharedConversation(work, coordination, dispatch);
            conversation.Work(workId);
            var state = conversation.GeminiFirstState(workId);
            var primary = conversation.GeminiFirstBoundUrlForSettings(workId);
            var target = selected ?? primary;
            if (selected != null && !conversation.BoundTo(workId,"Gemini",target))
                throw new InvalidDataException("选定的 Gemini 对话已换绑。");
            var now = WorkStore.Now;
            var requests = dispatch.Read().Where(r => r.WorkId == workId && r.Destination == "Gemini" &&
                (selected != null ? r.Target == selected : r.Target == primary || !conversation.BotRoutes.HasPointer(r.Id)))
                .OrderByDescending(EnqueuedAt).ToList();
            var active = conversation.ActiveGeminiPreparation(workId, target, state, requests);
            var progress = conversation.GeminiSendProgressHistory(workId).Where(row => row.Target == target)
                .GroupBy(row => row.Id, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
            var answered = conversation.AnsweredGeminiReceipts(workId, target,
                requests.Where(r => r.Target == target && r.GeminiQuestionReceipt != null).Select(r => r.GeminiQuestionReceipt)
                    .Concat(state.SidecarReplies.Where(r => state.GeminiUrl == target && r.NativeId != null).Select(r => r.NativeId)));
            var userPriority = UserSendHasPriority(requests.Where(r => r.Target == target));
            var sendable = new List<GeminiQueueRow>();
            var other = new List<GeminiQueueRow>();
            string tabOperation = null;
            Func<string, bool, string, GeminiQueueCheck> check = (id, delivered, rowTarget) => {
                GeminiQueueCheck value;
                if (state.DeliveryChecks == null || !state.DeliveryChecks.TryGetValue(id, out value)) return null;
                if (value.Detail != GeminiTabLease.Waiting) return value;
                if (delivered || target == null || rowTarget != target) return null;
                if (tabOperation == null)
                    tabOperation = GeminiTabLease.Inspect(work, target, conversation.PrefersDailyGemini(workId, target));
                if (tabOperation == GeminiTabLease.Available)
                    return new GeminiQueueCheck { At = value.At, Detail = "操作权已释放，等待工作台核对原页" };
                DateTimeOffset started;
                var overdue = SharedConversation.TryBeijingTime(value.At, out started) &&
                    now - started >= TimeSpan.FromMinutes(ModelSettings.Read(work.DirectoryPath).GeminiRecoveryInterval);
                return new GeminiQueueCheck { At = value.At, Detail = (overdue ? "操作权等待超时，待持有者交回后复核 · " : "") + tabOperation };
            };
            foreach (var request in requests)
            {
                var deadline = EnqueuedAt(request).Add(GeminiQueueLifetime);
                var row = new GeminiQueueRow { Id = request.Id, Origin = "用户", State = request.State, Target = request.Target,
                    Text = SharedConversation.Abbreviate(request.Body, 180), EnqueuedAt = request.CreatedAt,
                    ExpiresAt = deadline.ToString("o"), ReceiptId = request.GeminiQuestionReceipt,
                    LatestCheck = check(request.Id, request.Delivered || request.GeminiQuestionReceipt != null, request.Target) };
                bool expired = deadline <= now;
                if (request.GeminiQuestionReceipt != null && request.Target == target)
                {
                    SetDeliveredQueueState(row, answered);
                }
                else if (IsDirectPending(request) && request.State == "已转交")
                {
                    row.InStack = !expired;
                    row.State = expired ? "已过期，未获回复" : "已送达，等待回复";
                }
                else if (IsDirectPending(request))
                {
                    row.InStack = !expired;
                    var marker = new FileInfo(ClaimPath(request.Id));
                    if (marker.Exists)
                    {
                        row.State = expired ? "已过期，仅核对" : "待核对原页";
                        row.ClaimAt = new DateTimeOffset(marker.LastWriteTimeUtc).ToOffset(TimeSpan.FromHours(8)).ToString("o");
                        row.Reason = "已有发送领取，需读原页核对送达";
                    }
                    else if (expired)
                    {
                        row.State = "已过期";
                        row.Reason = DirectExpired;
                    }
                    else if (target == null || target != request.Target || !MatchesBinding(request) || (LegacyShared(request) && String.IsNullOrWhiteSpace(request.Body)))
                    {
                        row.State = "受阻";
                        row.Reason = target == null || target != request.Target || !MatchesBinding(request) ? "绑定原对话不匹配" : LegacyAttachmentOnly;
                    }
                    else
                    {
                        row.State = "待投递";
                        sendable.Add(row);
                        continue;
                    }
                }
                else if (request.State == "待转交")
                {
                    row.InStack = !expired;
                    row.State = expired ? "已过期" : "待转交";
                    row.Reason = expired ? DirectExpired : "尚未进入发送队列";
                }
                else if (request.State == "处理中" || request.State == "受阻" || request.State == "已转交")
                {
                    row.InStack = !expired;
                    if (expired) row.State = request.Delivered ? "已过期，未获回复" : "已过期";
                }
                else if ((request.State == "待验收" || request.State == "完成") && request.Delivered) row.State = "已回复";
                else if (request.State == "已取消" && request.Receipt == DirectExpired) row.State = "已过期";
                if (row.Reason == null && row.ReceiptId == null && request.Receipt != DirectQueue)
                    row.Reason = request.Receipt;
                other.Add(row);
            }
            foreach (var reply in state.SidecarReplies.Where(r => target == primary).Reverse())
            {
                DateTimeOffset deadline;
                bool hasDeadline = SharedConversation.TryGeminiSidecarDeadline(reply, out deadline);
                bool expired = hasDeadline && deadline <= now;
                var row = new GeminiQueueRow { Id = reply.BatchId,
                    Origin = reply.WorkBuddyUploadSourceId == null ? "Codex 回传" : "WorkBuddy 附件",
                    Target = state.GeminiUrl,
                    Text = SharedConversation.Abbreviate(reply.Text, 180), EnqueuedAt = reply.QueuedAt, ClaimAt = reply.ClaimedAt,
                    ExpiresAt = hasDeadline ? deadline.ToString("o") : null,
                    ReceiptId = reply.NativeId, LatestCheck = check(reply.BatchId, reply.NativeId != null, state.GeminiUrl),
                    InStack = hasDeadline && !expired, Delivery = reply.Delivery };
                if (reply.NativeId != null)
                {
                    if (state.GeminiUrl == target) SetDeliveredQueueState(row, answered);
                    else row.State = expired ? "已过期，未获回复" : "已送达，等待回复";
                }
                else if (expired)
                {
                    bool receiptUncertain = reply.Claimed && !reply.UploadNotClicked;
                    row.State = receiptUncertain ? "已过期，仅核对" : "已过期";
                    row.Reason = receiptUncertain ? "继续核对原页回执" : DirectExpired;
                }
                else if (!hasDeadline)
                {
                    row.State = "入队时间缺失";
                    row.Reason = "旧记录缺少可核对的入队时间";
                }
                else if (reply.Claimed)
                {
                    row.State = reply.UploadNotClicked ? "等待核对补发" : "待核对原页";
                    row.Reason = reply.UploadNotClicked ? "原页已确认未点击发送" : "已有发送领取，需读原页核对送达";
                }
                else if (reply.RegisteredUpload && reply.Delivery != null &&
                    !SharedConversation.GeminiUploadRetryReady(reply, now))
                {
                    row.State = reply.Delivery.State != "retry" ? "受阻" :
                        SharedConversation.GeminiUploadWaitingForOriginal(reply.Delivery) ? "等待接入原页" : "等待重试";
                    row.Reason = reply.Delivery.Reason;
                }
                else if (!state.Enabled || !state.Sidecar || target == null || !conversation.CanSendGeminiSidecarReply(workId, state, reply))
                {
                    row.State = "受阻";
                    row.Reason = "绑定、旁听设置或本轮授权不匹配";
                }
                else
                {
                    row.State = reply.RegisteredUpload && SharedConversation.GeminiUploadWaitingForOriginal(reply.Delivery) && !userPriority
                        ? "等待接入原页" : "待投递";
                    if (userPriority) row.Reason = "等待优先处理用户消息";
                    else if (reply.RegisteredUpload && reply.Delivery != null) row.Reason = reply.Delivery.Reason;
                    sendable.Add(row);
                    continue;
                }
                other.Add(row);
            }
            if (active != null)
            {
                var first = sendable.FirstOrDefault(row => active.Matches(row.Origin == "用户" ? "direct" : "reply", row.Id));
                if (first != null)
                {
                    sendable.Remove(first);
                    sendable.Insert(0, first);
                    first.State = "正在准备发送";
                    first.Reason = null;
                }
            }
            foreach (var row in sendable.Concat(other))
            {
                GeminiSendProgress last;
                if (progress.TryGetValue(row.Id, out last)) row.Progress = last;
            }
            for (int i = 0; i < sendable.Count; i++) sendable[i].Position = i + 1;
            var next = sendable.FirstOrDefault(row => row.State == "正在准备发送" || row.Origin == "用户" || !userPriority);
            return new GeminiQueueSnapshot { WorkId = workId, GeminiUrl = target, NextSendId = next == null ? null : next.Id,
                Order = "正在准备的消息继续投递。等待项用户优先、同类后进先出。待核对项按原页回执处理。",
                Messages = sendable.Concat(other.Where(row => row.InStack).OrderByDescending(row => row.EnqueuedAt ?? row.ClaimAt))
                    .Concat(other.Where(row => !row.InStack)
                    .OrderByDescending(row => row.EnqueuedAt ?? row.ClaimAt).Take(20)).ToArray() };
        }

        private bool HasNewerUserSend(RequestItem request, IEnumerable<RequestItem> rows)
        {
            return rows.Any(item => item.WorkId == request.WorkId && item.Target == request.Target &&
                ((IsDirect(item) && item.State == "待转交") ||
                 (IsDirectPending(item) && IsDirectAwaitingSend(item))) && !DirectDeadlinePassed(item) &&
                EnqueuedAt(item) > EnqueuedAt(request));
        }

        internal bool CanPrepareDirect(RequestItem item)
        {
            return IsDirectPending(item) && IsDirectAwaitingSend(item) && !DirectDeadlinePassed(item) && MatchesBinding(item);
        }

        internal bool CanStartDirect(RequestItem item, IEnumerable<RequestItem> rows)
        {
            return CanPrepareDirect(item) && !HasNewerUserSend(item, rows);
        }

        internal bool CanReplaceDirectDraft(string id)
        {
            var item = Find(id);
            if (!(IsDirect(item) || ModelSettings.Read(work.DirectoryPath).SendCurrentOnly && SharedConversation.IsShared(item.SharedWorkContext)) ||
                !CanPrepareDirect(item) || !MatchesBinding(item))
                return false;
            var rows = dispatch.Read();
            var active = new SharedConversation(work, coordination, dispatch)
                .ActiveGeminiPreparation(item.WorkId, item.Target, requests: rows);
            return active != null ? active.Matches("direct", id) : !HasNewerUserSend(item, rows);
        }

        private bool BlockLegacyAttachmentOnly(RequestItem item)
        {
            if (!IsDirectAwaitingSend(item) || !LegacyShared(item) || !String.IsNullOrWhiteSpace(item.Body)) return false;
            return Coordination.WithTicketLock(item.Id, () => {
                var current = Find(item.Id);
                if (!IsDirectAwaitingSend(current)) return !IsDirectPending(current);
                dispatch.Update(current.Id, "受阻", LegacyAttachmentOnly);
                return true;
            });
        }

        private const string LegacyAttachmentOnly = "旧请求只含附件。请重新选择本轮文件后发送。";

        internal bool ExpireUnsentDirect(RequestItem item)
        {
            if (!IsDirectAwaitingSend(item) || !DirectDeadlinePassed(item)) return false;
            return Coordination.WithTicketLock(item.Id, () => {
                var current = Find(item.Id);
                if (!IsDirectAwaitingSend(current)) return !IsDirectPending(current);
                dispatch.Update(item.Id, "已取消", DirectExpired);
                return true;
            });
        }

        private static void SetDeliveredQueueState(GeminiQueueRow row, HashSet<string> answered)
        {
            row.InStack = !answered.Contains(row.ReceiptId);
            row.State = row.InStack ? "已送达，等待回复归集" : "已归集回复";
            row.ExpiresAt = null;
        }

        private string ClaimPath(string id)
        {
            return ClaimPath(work.DirectoryPath,provider,id);
        }

        internal static string ClaimPath(string directory, string provider, string id)
        {
            return Path.Combine(directory, "shared-conversations", "web-send-claims", provider + "-" + id + ".claimed");
        }

        private string[] ReadClaim(string id)
        {
            var content = SharedConversation.ReadSnapshot(ClaimPath(id));
            return content == null ? new string[0] : content.Replace("\r\n", "\n").Split('\n');
        }

        internal string ClaimedAttachmentTurnId(RequestItem request)
        {
            if (request.GeminiQuestionReceipt != null || !IsDirectPending(request) || request.Attachments.Count == 0 ||
                request.AttachmentShareUrl != request.Target) return null;
            var nativeId = ReadClaim(request.Id).ElementAtOrDefault(5);
            return SharedConversation.IsGeminiUserNativeId(nativeId) ? nativeId : null;
        }

        private const string DailyBackupClaimPage = "daily-backup";

        internal sealed class BoundAttachment
        {
            public string Name { get; set; }
            public string Path { get; set; }
            public long Bytes { get; set; }
        }

        internal static BoundAttachment[] DirectAttachmentManifest(RequestItem item, DispatchQueue dispatch, bool legacyClaim = false)
        {
            var files = legacyClaim ? item.Attachments : SendFiles(item);
            if (files.Count == 0) return new BoundAttachment[0];
            if (item.Target != item.AttachmentShareUrl || files.Any(f => f == null || f.StorageKey == null ||
                !RequestAttachment.KeyPattern.IsMatch(f.StorageKey) || String.IsNullOrWhiteSpace(f.Name) ||
                Path.GetFileName(f.Name) != f.Name || f.Bytes < 0) ||
                files.Select(f => f.StorageKey.Split('/')[0]).Distinct(StringComparer.Ordinal).Count() != 1)
                throw new InvalidDataException("本轮附件未获绑定原页授权。");
            string folder = dispatch.AttachmentFolder(item);
            return files.Select(f => new BoundAttachment { Name = f.Name, Path = Path.Combine(folder,
                Path.GetFileName(f.StorageKey)), Bytes = f.Bytes }).ToArray();
        }

        internal object DirectPayload(RequestItem item)
        {
            string marker = ClaimPath(item.Id);
            var lines = ReadClaim(item.Id);
            bool oldClaim = LegacyShared(item) && lines.Length != 0 && lines.ElementAtOrDefault(2) != "body-only";
            var files = DirectAttachmentManifest(item, dispatch, oldClaim);
            DateTimeOffset receiptTime;
            return new { item.Id, Text = item.Body, ReplaceDraftText = IsDirect(item), Anchor = lines.FirstOrDefault(),
                SendDeadlineMilliseconds = item.GeminiQuestionReceipt == null
                    ? (long?)EnqueuedAt(item).Add(GeminiQueueLifetime).ToUnixTimeMilliseconds() : null,
                PreviewImageFlags = String.IsNullOrEmpty(lines.ElementAtOrDefault(1)) ? null : lines[1],
                ClaimedAt = lines.Length == 0 ? (long?)null :
                    new DateTimeOffset(File.GetLastWriteTimeUtc(marker)).ToUnixTimeSeconds(),
                ReceiptAt = item.GeminiQuestionReceipt == null ||
                    !SharedConversation.TryBeijingTime(item.UpdatedAt, out receiptTime) ? (long?)null : receiptTime.ToUnixTimeSeconds(),
                ClickNativeId = lines.ElementAtOrDefault(5),
                QuestionId = item.GeminiQuestionReceipt,
                Attachments = files };
        }

        internal object ClaimShared(string id, string anchor = null, string previewImageFlags = null, string attempt = null,
            string page = null)
        {
            return Coordination.WithTicketLock(id, () => {
                var request = Find(id);
                if (anchor != null && request.State == "已取消" && request.Receipt == DirectExpired)
                    return new { Allowed = false, Expired = true };
                var files = SendFiles(request);
                bool allowed = request.State == "处理中" && request.Target != null &&
                    MatchesBinding(request) &&
                    (IsDirect(request) || SharedConversation.IsShared(request.SharedWorkContext) ||
                        (provider == "Gemini" && ModelSettings.Read(work.DirectoryPath).GeminiSelection() != null)) &&
                    (!String.IsNullOrWhiteSpace(request.Body) || files.Count > 0);
                bool currentOnly = SharedConversation.IsGeminiAttemptBoundary(anchor, attempt);
                if (anchor != null && (!IsDirectPending(request) ||
                    !(SharedConversation.IsGeminiUserNativeId(anchor) || currentOnly))) allowed = false;
                if (anchor == null && IsDirectPending(request)) allowed = false;
                if (previewImageFlags != null && (anchor == null || previewImageFlags.Length != files.Count ||
                    previewImageFlags.Any(c => c != '0' && c != '1'))) allowed = false;
                if (attempt != null && (anchor == null || !Regex.IsMatch(attempt, @"\A[0-9a-f]{32}\z"))) allowed = false;
                if (page != null && (attempt == null || (page != DailyBackupClaimPage &&
                    !Regex.IsMatch(page, @"\A[0-9]{10,16}(?:\.[0-9]{1,8})?\z")))) allowed = false;
                string claim = ClaimPath(id);
                string folder = Path.GetDirectoryName(claim);
                if (!allowed || File.Exists(claim)) return new { Allowed = false, Expired = false };
                if (anchor != null && DirectDeadlinePassed(request))
                {
                    dispatch.Update(id, "已取消", DirectExpired);
                    return new { Allowed = false, Expired = true };
                }
                if (anchor != null)
                {
                    var rows = dispatch.Read();
                    var active = new SharedConversation(work, coordination, dispatch)
                        .ActiveGeminiPreparation(request.WorkId, request.Target, requests: rows);
                    if (currentOnly && (active == null || !ModelSettings.Read(work.DirectoryPath).SendCurrentOnly))
                        return new { Allowed = false, Expired = false };
                    if (active != null ? !active.Matches("direct", id) : HasNewerUserSend(request, rows))
                        return new { Allowed = false, Expired = false };
                }
                if (anchor == null && provider == "Gemini")
                {
                    try { ConversationWorker.ApplyConfiguredModel(work, request.WorkId, request.Target); }
                    catch (InvalidDataException error)
                    {
                        if (request.Receipt != error.Message) dispatch.Update(id, "处理中", error.Message);
                        throw;
                    }
                }
                Directory.CreateDirectory(folder);
                using (var marker = new FileStream(claim, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                {
                    string recorded = anchor != null && LegacyShared(request) ?
                        anchor + "\n" + (previewImageFlags ?? "") + "\nbody-only" :
                        (anchor ?? "") + (previewImageFlags == null ? "" : "\n" + previewImageFlags);
                    if (attempt != null) recorded = anchor + "\n" + (previewImageFlags ?? "") + "\n" +
                        (LegacyShared(request) ? "body-only" : "") + "\n" + attempt;
                    if (page != null) recorded += "\n" + page;
                    var bytes = System.Text.Encoding.UTF8.GetBytes(recorded);
                    marker.Write(bytes, 0, bytes.Length);
                    marker.Flush(true);
                }
                return new { Allowed = true, Expired = false };
            });
        }

        private string RequireTarget(string workId)
        {
            var target = coordination.WebUrlFor(workId, provider);
            if (target == null) throw new InvalidDataException("请先为该工作绑定已有 " + provider + " 对话。");
            return target;
        }

        internal RequestItem PublishGeminiReply(string workId, string title, string body, IList<RequestFileDraft> files,
            string root, string expectedTarget, string groupKey = null)
        {
            var conversation = new SharedConversation(work, coordination, dispatch);
            if (provider != "Gemini" || expectedTarget == null || expectedTarget != RequireTarget(workId) ||
                expectedTarget != conversation.GeminiDiscussionTarget(workId))
                throw new InvalidDataException("Gemini 原对话绑定已变化。");
            return dispatch.Publish(provider, expectedTarget, title, body, workId, files,
                files.Count == 0 ? null : expectedTarget, geminiReplyRoot: root, geminiDirect: true, groupKey: groupKey);
        }

        internal bool ReleaseDirectUnclicked(string id, string attempt)
        {
            if (!Regex.IsMatch(attempt ?? "", @"\A[0-9a-f]{32}\z")) return false;
            return Coordination.WithTicketLock(id, () => {
                var item = Find(id);
                string marker = ClaimPath(id);
                if (item.State != "处理中" || item.Receipt != DirectQueue ||
                    !MatchesBinding(item) || !File.Exists(marker)) return false;
                var claim = ReadClaim(id);
                if (claim.ElementAtOrDefault(3) != attempt || claim.Length > 5) return false;
                File.Delete(marker);
                return true;
            });
        }

        internal bool RecordDirectClickReceipt(string workId, string id, string attempt, string nativeId)
        {
            if (!SharedConversation.ValidGeminiClickReceipt(attempt, nativeId)) return false;
            return Coordination.WithTicketLock(id, () => {
                var current = Find(id);
                string marker = ClaimPath(id);
                if (provider != "Gemini" || current.WorkId != workId || !IsDirectPending(current) ||
                    !MatchesBinding(current) || !File.Exists(marker)) return false;
                var claim = ReadClaim(id);
                if (claim.ElementAtOrDefault(3) != attempt || claim[0] == nativeId) return false;
                var recorded = claim.ElementAtOrDefault(5);
                if (recorded != null) return recorded == nativeId;
                WriteClaimReceipt(marker, claim, nativeId);
                return true;
            });
        }

        private static void WriteClaimReceipt(string marker, string[] claim, string nativeId)
        {
            var receipt = String.Join("\n", claim.Take(5)
                .Concat(Enumerable.Repeat("", Math.Max(0, 5 - claim.Length))).Concat(new[] { nativeId }));
            var stage = marker + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(stage, receipt, new UTF8Encoding(false));
                SharedConversation.RetrySharingViolation(() => { File.Replace(stage, marker, null); return true; });
            }
            finally { if (File.Exists(stage)) File.Delete(stage); }
        }

        internal string DirectReceiptTarget(string workId, string id)
        {
            var item = Find(id);
            if (provider != "Gemini" || item.WorkId != workId || item.Target == null || !MatchesBinding(item) ||
                (!IsDirectPending(item) && item.GeminiQuestionReceipt == null))
                throw new InvalidDataException("未找到与本工作和本次工单一致的 Gemini 对话。");
            return item.Target;
        }

        internal bool ReconcileDirectClickReceipt(string workId, string id, string nativeId, string leasedTarget)
        {
            if (!SharedConversation.IsGeminiUserNativeId(nativeId)) return false;
            return Coordination.WithTicketLock(id, () => {
                var item = Find(id);
                if (provider != "Gemini" || item.WorkId != workId || item.Target == null ||
                    item.Target != leasedTarget || !MatchesBinding(item)) return false;
                if (item.GeminiQuestionReceipt != null) return item.GeminiQuestionReceipt == nativeId;
                if (!IsDirectPending(item)) return false;
                var claim = ReadClaim(id);
                var anchor = claim.FirstOrDefault();
                bool currentOnly = SharedConversation.IsGeminiAttemptBoundary(anchor, claim.ElementAtOrDefault(3));
                if (currentOnly ? claim.ElementAtOrDefault(5) != nativeId :
                    !SharedConversation.IsGeminiUserNativeId(anchor) || (claim.Length > 5 && claim[5] != nativeId)) return false;
                var chat = new SharedConversation(work, coordination, dispatch);
                var mode = chat.GeminiFirstState(workId);
                if (mode.GeminiUrl == item.Target && mode.SidecarReplies.Any(r => r.NativeId == nativeId || r.ClickNativeId == nativeId))
                    return false;
                var sent = currentOnly ? chat.ReadGeminiAttemptTurn(workId, item.Target, nativeId, item.Body) :
                    chat.ReadGeminiTurnAfterAnchor(workId, item.Target, SharedConversation.NativeId("Gemini", item.Target, anchor), nativeId);
                var files = LegacyShared(item) && claim.ElementAtOrDefault(2) != "body-only" ? item.Attachments : SendFiles(item);
                if (sent == null || (files.Count > 0 && item.AttachmentShareUrl != item.Target) ||
                    !SharedConversation.GeminiReceiptAttachmentsMatch(files.Select(file => file.Name).ToArray(),
                        claim.ElementAtOrDefault(1), sent)) return false;
                if (HasDirectReceipt(item.Target, nativeId, id)) return false;
                if (claim.Length <= 5) WriteClaimReceipt(ClaimPath(id), claim, nativeId);
                dispatch.Update(id, "已转交", DirectReceipt + nativeId);
                return true;
            });
        }

        internal bool HasDirectReceipt(string target, string nativeId, string exceptRequestId = null)
        {
            return dispatch.Read().Any(other => other.Id != exceptRequestId && other.Destination == "Gemini" &&
                other.Target == target && (other.GeminiQuestionReceipt == nativeId ||
                    (IsDirectPending(other) && ReadClaim(other.Id).ElementAtOrDefault(5) == nativeId)));
        }

        internal RequestItem ConfirmDirectReceipt(string id, string nativeId)
        {
            if (!SharedConversation.IsGeminiUserNativeId(nativeId)) return null;
            return Coordination.WithTicketLock(id, () => {
                var item = Find(id);
                if (item.GeminiQuestionReceipt == nativeId) return item;
                if (item.GeminiQuestionReceipt != null || !IsDirectPending(item) ||
                    !MatchesBinding(item)) return null;
                if (ReadClaim(id).ElementAtOrDefault(5) != nativeId) return null;
                if (dispatch.Read().Any(other => other.Id != id && other.Destination == "Gemini" &&
                    other.Target == item.Target && other.GeminiQuestionReceipt == nativeId)) return null;
                return dispatch.Update(id, "已转交", DirectReceipt + nativeId);
            });
        }

        internal RequestItem Notify(string id, bool authorizeExistingFiles = false)
        {
            return Coordination.WithTicketLock(id, () =>
            {
                var item = Find(id);
                bool direct = IsDirect(item);
                bool waitingForRelay = direct && item.State == "处理中" && item.Receipt == CodexQueuedNotice;
                if (item.State != "待转交" && !waitingForRelay) return item;
                string target = item.Target != null && MatchesBinding(item) ? item.Target : RequireTarget(item.WorkId);
                if (item.Target != null && item.Target != target)
                    throw new InvalidDataException("绑定对话已变化，原请求保留供核对。");
                var conversation = new SharedConversation(work, coordination, dispatch);
                bool dedicated = provider == "Gemini" && conversation.BoundTo(item.WorkId,provider,target);
                if (waitingForRelay && (!dedicated || File.Exists(ClaimPath(id)))) return item;
                if (direct && !MatchesBinding(item))
                    throw new InvalidDataException("Gemini 原对话绑定已变化。");
                bool shared = SharedConversation.IsShared(item.SharedWorkContext);
                if (shared && !MatchesBinding(item))
                    throw new InvalidDataException("原对话绑定已变化。");
                if (LegacyShared(item) && String.IsNullOrWhiteSpace(item.Body))
                    return dispatch.Update(id, "受阻", LegacyAttachmentOnly);
                bool deepSeek = provider == "DeepSeek";
                if (deepSeek && !MatchesBinding(item))
                    return dispatch.Update(id, "受阻", "DeepSeek 独立原对话尚未绑定，未发送。");
                bool sharedGemini = dedicated && shared;
                if (deepSeek || (direct && dedicated) || sharedGemini)
                {
                    if (DirectDeadlinePassed(item)) return dispatch.Update(id, "已取消", DirectExpired);
                    var files = DirectAttachmentManifest(item, dispatch);
                    if (String.IsNullOrWhiteSpace(item.Body) && files.Length == 0)
                        return dispatch.Update(id, "受阻", "没有获准发送的正文或附件，未投递。");
                    return dispatch.Update(id, "处理中", deepSeek ? ConversationWorker.DeepSeekQueue : DirectQueue, target);
                }
                var route = coordination.CodexRouteFor(item.WorkId);
                if (route == null || !File.Exists(route.CodexExe))
                    return dispatch.Update(id, "受阻", "本机 Codex 不可用，尚未发送到 " + provider + "。");
                string candidate = Path.GetDirectoryName(work.DirectoryPath);
                string notice = Notice(id, work.CommandExecutable);
                dispatch.Update(id, "处理中", "正在通知本机 Codex。", target, authorizeExistingFiles && item.Attachments.Count > 0);
                try
                {
                    string receipt;
                    bool queued = coordination.GuideBoundCodex(route, candidate, notice, out receipt, followWorkId: item.WorkId);
                    return dispatch.Update(id, "处理中", queued ? CodexQueuedNotice + " " + receipt : "Codex 入队回执未确认，请核对后再处理。");
                }
                catch (IOException) { return dispatch.Update(id, "处理中", "Codex 入队结果未确认，请先核对对话。"); }
                catch (System.ComponentModel.Win32Exception error) { return dispatch.Update(id, "受阻", "无法启动本机 Codex：" + error.Message); }
            });
        }

        private string Notice(string id, string exePath)
        {
            string exe = "'" + exePath.Replace("'", "''") + "'";
            return String.Join(Environment.NewLine, "任务 · 每日工作台 " + provider + " 投递",
                "动作 · 按事项内容投递到绑定的 " + provider + " 对话，回填实际回复。" +
                    (provider == "Gemini" ? "调用前用 --gemini-workflow 读取全局工作规程。" : ""),
                "打开事项 · & " + exe + work.DemoArgument + " " + Command + "read " + id);
        }

        internal RequestItem Sent(string id, string receipt)
        {
            return Coordination.WithTicketLock(id, () =>
            {
                var item = Find(id);
                if (item.State == "已转交" || item.State == "待验收" || item.State == "完成") return item;
                if (provider == "Gemini" && IsDirectPending(item))
                    throw new InvalidDataException("工作台直投须从绑定原页核对本次发送的原生编号和附件。");
                if (item.State != "处理中" || item.Target == null)
                    throw new InvalidDataException("该请求尚未进入网页投递阶段。");
                return dispatch.Update(id, "已转交", receipt);
            });
        }

        internal RequestItem Finish(string id, string reply, string geminiNativeReplyId = null)
        {
            return FinishCore(id, reply, geminiNativeReplyId, null);
        }

        internal RequestItem FinishVerifiedDeepSeek(string id, string reply, string target, string questionReceipt)
        {
            // Only called after the original page verified both adjacent native entries.
            if (provider != "DeepSeek" || String.IsNullOrWhiteSpace(questionReceipt))
                throw new InvalidDataException("DeepSeek 原页问题回执未核实。");
            return FinishCore(id, reply, null, item => item.Destination == provider &&
                item.Target == target && item.State == "已转交" && item.Receipt == questionReceipt);
        }

        private RequestItem FinishCore(string id, string reply, string geminiNativeReplyId,
            Func<RequestItem, bool> verifiedDeepSeek)
        {
            return Coordination.WithTicketLock(id, () =>
            {
                var item = Find(id);
                bool received = item.State == "待验收" || item.State == "完成";
                if (!received && (item.State != "已转交" || item.Target == null))
                    throw new InvalidDataException("请先登记网页投递回执。");
                bool nativeDeepSeek = verifiedDeepSeek != null && verifiedDeepSeek(item);
                if (verifiedDeepSeek != null && !nativeDeepSeek)
                    throw new InvalidDataException("DeepSeek 原请求或问题回执已更新，未写回。");
                var feedback = dispatch.ReadFeedback(item.WorkId).FirstOrDefault(e => e.Project == provider && e.Next == id);
                if (nativeDeepSeek && feedback != null &&
                    (feedback.Link != item.Target || !String.Equals(
                        ReplyMarkdown.FullEventText(work.DirectoryPath, feedback).Trim().Replace("\r\n", "\n"),
                        reply.Trim().Replace("\r\n", "\n"), StringComparison.Ordinal)))
                    throw new InvalidDataException("已有不同的 DeepSeek 回填，保留原记录。");
                if (feedback == null && !received)
                {
                    dispatch.AddFeedback(item.WorkId, provider, reply, provider + " 原对话", item.Target, id, geminiNativeReplyId);
                    feedback = dispatch.ReadFeedback(item.WorkId).First(e => e.Project == provider && e.Next == id);
                }
                if (feedback != null)
                {
                    var chat = new SharedConversation(work, coordination, dispatch);
                    if (provider == "Gemini") chat.EnsureGeminiSummary(item.WorkId, feedback);
                    if (!received && SharedConversation.IsShared(item.SharedWorkContext))
                        chat.RegisterExplicitDisagreement(item.WorkId, item.SharedWorkContext, feedback.EventId, feedback.Note);
                }
                if (!received) item = dispatch.Update(id, "待验收", "已收到 " + provider + " 回复，可在当前工作卡查看。");
                if (item.State == "待验收" && (nativeDeepSeek ||
                    (provider == "Gemini" && dispatch.VerifiedGeminiFeedback(new[] { item }).ContainsKey(item.Id))))
                    return dispatch.Update(id, "完成", provider + " 原页回复已核实并关联原请求。");
                return item;
            });
        }

        internal RequestItem Block(string id, string reason)
        {
            return Coordination.WithTicketLock(id, () =>
            {
                var item = Find(id);
                if (item.State == "待验收" || item.State == "完成") return item;
                return dispatch.Update(id, "受阻", reason);
            });
        }

        internal string VisualFor(WorkEvent feedback)
        {
            if (feedback.Project != provider || feedback.Next == null || !RequestId.IsMatch(feedback.Next)) return null;
            var file = Path.Combine(VisualDirectory, feedback.Next + ".png");
            if (!File.Exists(file)) return null;
            if (provider == "Gemini" && FeedbackDiagram.IsLegacyOutline(file, ReplyMarkdown.FullEventText(work.DirectoryPath, feedback), provider))
                return null;
            return file;
        }

        internal string VisualRevision()
        {
            return Directory.GetLastWriteTimeUtc(VisualDirectory).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        internal string SaveVisual(string id, string source)
        {
            return Coordination.WithTicketLock(id, () =>
            {
                var item = Find(id);
                var feedback = dispatch.ReadFeedback(item.WorkId).FirstOrDefault(entry => entry.Project == provider && entry.Next == item.Id);
                if ((item.State != "待验收" && item.State != "完成") || feedback == null)
                    throw new InvalidDataException("请先回填实际 " + provider + " 回复，再附图或表。");
                if (String.Equals(Path.GetExtension(source), ".json", StringComparison.OrdinalIgnoreCase))
                    return FeedbackDiagram.Save(VisualDirectory, id, feedback.Note, provider, source);
                var image = new FileInfo(source);
                if (!image.Exists || !String.Equals(image.Extension, ".png", StringComparison.OrdinalIgnoreCase) ||
                    image.Length > 8000000)
                    throw new InvalidDataException("请提供不超过 8 MB 的本机 PNG 图表。");
                Directory.CreateDirectory(VisualDirectory);
                var destination = Path.Combine(VisualDirectory, id + ".png");
                if (String.Equals(image.FullName, destination, StringComparison.OrdinalIgnoreCase)) return destination;
                var staged = Path.Combine(VisualDirectory, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.Copy(image.FullName, staged);
                    using (var stream = File.OpenRead(staged))
                    {
                        var bitmap = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                        if (!(bitmap is PngBitmapDecoder))
                            throw new InvalidDataException("图表内容须为 PNG。");
                    }
                    if (File.Exists(destination)) File.Replace(staged, destination, null);
                    else File.Move(staged, destination);
                    return destination;
                }
                finally { if (File.Exists(staged)) File.Delete(staged); }
            });
        }
    }
}
