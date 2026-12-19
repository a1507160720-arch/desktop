using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    public sealed class GroupDelivery
    {
        public string Member { get; set; }
        public string BotId { get; set; }
        public string BotRole { get; set; }
        internal string Key { get { return BotId == null ? Member : "bot-" + BotId; } }
        public string BotName { get; set; }
        internal string DisplayName { get { return String.IsNullOrWhiteSpace(BotName) || BotName == Member ? Member : BotName + " · " + Member; } }
        public string Target { get; set; }
        public string Ticket { get; set; }
        public string State { get; set; }
        public string Detail { get; set; }
    }
    public sealed class GroupReviewSource
    {
        public string Ticket { get; set; }
        public string ReplyId { get; set; }
    }

    public sealed class GroupPost
    {
        public string Id { get; set; }
        public string WorkId { get; set; }
        public string Body { get; set; }
        public string CreatedAt { get; set; }
        public GroupDelivery[] Deliveries { get; set; }
        public string[] AttachmentNames { get; set; }
        public string KnowledgeFileId { get; set; }
        public int KnowledgeVersion { get; set; }
        public string SourcePostId { get; set; }
        public string SourceReplyId { get; set; }
        public string SourceTicket { get; set; }
        public GroupReviewSource[] ReviewSources { get; set; }
        internal bool IsReview { get { return ReviewSources != null && ReviewSources.Length > 1; } }
        public string LoopRootPostId { get; set; }
        public string LoopEnabledAt { get; set; }
        public string LoopDotGrantId { get; set; }
        public string DotWakeMode { get; set; }
        public string MonitorRoot { get; set; }
        public string MonitorLabel { get; set; }
        public string UserSentAt { get; set; }
    }

    internal sealed class GroupHandoffPreview
    {
        public string WorkId { get; set; }
        public string PostId { get; set; }
        public string SourceTicket { get; set; }
        public string SourceReplyId { get; set; }
        public string SourceText { get; set; }
        internal string SourceMember, SourceKey, SourceName, SourceTarget, Excerpt;
        internal bool AdminReview;
        internal GroupHandoffPreview[] OtherReplies = new GroupHandoffPreview[0];
        internal GroupHandoffPreview[] Sources { get { return new[] { this }.Concat(OtherReplies).ToArray(); } }
        public string Status { get; set; }
    }

    internal sealed class WorkGroupLedger
    {
        internal const int MessageLimit = 6000;
        internal static readonly string[] Members = { "Codex", "WorkBuddy", "Gemini", "DeepSeek", "Dot" };
        private readonly string root;
        internal WorkGroupLedger(string data) { root = Path.Combine(data, "task-group-chats-v1"); }
        private string Folder(string workId)
        {
            if (!Regex.IsMatch(workId ?? "", @"\A[a-z0-9][a-z0-9._-]{0,119}\z"))
                throw new InvalidDataException("工作编号无效。");
            return Path.Combine(root, workId);
        }
        internal static GroupPost Create(string workId, string body, IEnumerable<string> recipients, Func<string,string> resolve, WorkBotRoster roster = null)
        {
            var members = recipients.Distinct(StringComparer.Ordinal).ToArray();
            if (String.IsNullOrWhiteSpace(body) || body.Length > MessageLimit || members.Length == 0 ||
                members.Any(m => !Members.Contains(m, StringComparer.Ordinal) && (roster == null || roster.WorkId != workId || !roster.Individuals.Any(b => b.Joined && b.Key == m))))
                throw new InvalidDataException("请填写正文并明确指定成员。正文上限 6000 字。");
            var post = new GroupPost { Id = Guid.NewGuid().ToString("N"), WorkId = workId, Body = body, CreatedAt = WorkStore.Now.ToString("o") };
            post.Deliveries = members.Select(m => {
                var role = roster == null ? null : roster.Individuals.SingleOrDefault(b => b.Key == m);
                if (role != null) return new GroupDelivery { Member = role.Member, BotId = role.Id, Target = role.Target, State = "待登记" };
                var target = resolve(m);
                if (String.IsNullOrEmpty(target)) throw new InvalidDataException(m + " 未绑定本任务的专属会话。");
                return new GroupDelivery { Member = m, Target = target, State = "待登记" };
            }).ToArray();
            var targets = post.Deliveries.Select(d => d.Target).ToArray();
            if (targets.Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Length)
                throw new InvalidDataException("多位成员指向同一对话，未发送。");
            return post;
        }
        internal void Save(GroupPost post)
        {
            Store(post, false);
        }

        internal bool TryCreate(GroupPost post)
        {
            return Store(post, true);
        }

        private bool Store(GroupPost post, bool createOnly)
        {
            if (!Regex.IsMatch(post.Id ?? "", @"\A[0-9a-f]{32}\z")) throw new InvalidDataException("群聊编号无效。");
            var folder = Folder(post.WorkId);
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, post.Id + ".json");
            var temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temp, new JavaScriptSerializer().Serialize(post), new UTF8Encoding(false));
                if (createOnly)
                {
                    try { File.Move(temp, path); }
                    catch (IOException)
                    {
                        if (!File.Exists(path)) throw;
                        return false;
                    }
                }
                else if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                return true;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        internal List<GroupPost> Read(string workId, int? limit = 100)
        {
            var folder = Folder(workId);
            if (!Directory.Exists(folder)) return new List<GroupPost>();
            var js = new JavaScriptSerializer();
            var posts = Directory.EnumerateFiles(folder, "*.json").Select(f => js.Deserialize<GroupPost>(File.ReadAllText(f, Encoding.UTF8)))
                .Where(p => p != null && p.WorkId == workId).OrderByDescending(p => p.CreatedAt, StringComparer.Ordinal);
            return (limit.HasValue ? posts.Take(limit.Value) : posts).Reverse().ToList();
        }
        internal static string QueueKey(GroupPost post, GroupDelivery delivery)
        {
            if (post == null || delivery == null || !Regex.IsMatch(post.Id ?? "", @"\A[0-9a-f]{32}\z") ||
                !Members.Contains(delivery.Member, StringComparer.Ordinal) || delivery.Member == "Codex")
                throw new InvalidDataException("无法生成群聊投递编号。");
            return "work-" + DispatchQueue.DotHash("task-group-v1\n" + post.WorkId + "\n" + post.Id + "\n" + delivery.Key)
                .Substring(0, 32);
        }


        // A handoff source is a preview, not a dispatch. A member reply never supplies authority.
        internal GroupHandoffPreview PreviewWorkBuddyHandoff(string workId, string postId, string replyId,
            Func<string, IEnumerable<ConversationMessage>> timeline, Func<string, RequestItem> receipt)
        {
            var result = PreviewReplyHandoff(workId,postId,replyId,timeline,receipt);
            if (result.SourceMember != "WorkBuddy") throw new InvalidDataException("原帖没有唯一的 WorkBuddy 投递。");
            return result;
        }

        internal GroupHandoffPreview PreviewReplyHandoff(string workId, string postId, string replyId,
            Func<string, IEnumerable<ConversationMessage>> timeline, Func<string, RequestItem> receipt)
        {
            return GroupReplyExchange.Preview(ReadPost(workId,postId),replyId,timeline(workId),receipt);
        }

        internal GroupPost CreateHandoff(string workId, string body, IEnumerable<string> recipients,
            Func<string,string> resolve, GroupHandoffPreview reviewed,
            Func<string, IEnumerable<ConversationMessage>> timeline, Func<string, RequestItem> receipt, WorkBotRoster roster = null)
        {
            if (reviewed == null || reviewed.WorkId != workId || String.IsNullOrWhiteSpace(body))
                throw new InvalidDataException("请在原任务填写接力指令。没有发送。");
            var origin = ReadPost(workId,reviewed.PostId);
            var turns = timeline(workId).ToArray();
            var sources = reviewed.Sources;
            var verified = sources.Select(s=>GroupReplyExchange.Preview(origin,s.SourceReplyId,turns,receipt)).ToArray();
            var post = Create(workId, GroupReplyExchange.FormatRound(body,sources,verified), recipients, resolve, roster);
            post.SourceTicket = verified[0].SourceTicket;
            post.SourcePostId = verified[0].PostId;
            post.SourceReplyId = verified[0].SourceReplyId;
            if (verified.Length>1)
                post.ReviewSources = verified.Select(s=>new GroupReviewSource { Ticket=s.SourceTicket, ReplyId=s.SourceReplyId }).ToArray();
            return post;
        }

        internal GroupPost ReadPost(string workId, string postId)
        {
            var post = FindPost(workId, postId);
            if (post == null) throw new InvalidDataException("本任务没有这条群聊消息。");
            return post;
        }

        internal GroupPost FindPost(string workId, string postId)
        {
            if (!Regex.IsMatch(postId ?? "", @"\A[0-9a-f]{32}\z"))
                throw new InvalidDataException("群聊编号无效。");
            var path = Path.Combine(Folder(workId), postId + ".json");
            if (!File.Exists(path)) return null;
            var post = new JavaScriptSerializer().Deserialize<GroupPost>(File.ReadAllText(path, Encoding.UTF8));
            if (post == null || post.WorkId != workId || post.Id != postId || post.Deliveries == null)
                throw new InvalidDataException("群聊消息归属无效。");
            return post;
        }

        // Returns the requested post, its matching replies and steps that name it
        // as their loop root. Observations and replies from another task are excluded.
        internal object Snapshot(string workId, string postId, Func<string, IEnumerable<ConversationMessage>> timeline, Func<string, RequestItem> findTicket)
        {
            var post = ReadPost(workId, postId);
            var steps = post.LoopRootPostId == null ? Read(workId, null).Where(step => step.LoopRootPostId == post.Id).ToArray()
                : new GroupPost[0];
            var turns = steps.Concat(new[] { post }).SelectMany(step => step.Deliveries).Any(d => !String.IsNullOrEmpty(d.Ticket))
                ? timeline(workId).ToList() : new List<ConversationMessage>();
            return new {
                post.Id, post.WorkId, post.Body, post.CreatedAt, post.AttachmentNames, post.SourcePostId, post.SourceReplyId, post.SourceTicket, post.ReviewSources,
                post.DotWakeMode, post.MonitorRoot, post.MonitorLabel,
                MonitorSteps=post.MonitorRoot==post.Id ? Read(workId,null).Where(p=>p.MonitorRoot==post.Id && p.Id!=post.Id)
                    .Select(p=>new { p.Id,p.MonitorLabel,Deliveries=SnapshotDeliveries(p,timeline(workId).ToList(),findTicket) }).ToArray() : null,
                post.LoopRootPostId, post.LoopEnabledAt, post.LoopDotGrantId, Deliveries = SnapshotDeliveries(post, turns, findTicket),
                LoopSteps = steps.Select(step => new {
                    step.Id, step.Body, step.CreatedAt, step.SourcePostId, step.SourceReplyId, step.LoopEnabledAt, step.LoopDotGrantId,
                    Deliveries = SnapshotDeliveries(step, turns, findTicket)
                }).ToArray()
            };
        }

        private object[] SnapshotDeliveries(GroupPost post, IEnumerable<ConversationMessage> turns, Func<string, RequestItem> findTicket)
        {
            return post.Deliveries.Select(d => {
                var request = String.IsNullOrEmpty(d.Ticket) ? null : findTicket(d.Ticket);
                return new { d.Member, d.BotId, d.BotName, d.Ticket, State = DeliveryState(post,d,request),
                    Detail = d.Member == WorkBuddyHistory.Provider && MatchesTicket(post,d,request)
                        ? request.Receipt : CodexDesktopRelay.DotWakeDetail(Path.GetDirectoryName(root), post, d),
                    Replies = turns.Where(r => MayDisplayReply(post,d,request,r))
                        .Select(r => new {r.Id, r.QuestionId, r.Text,
                            DeliveryNames = (r.Files ?? new string[0]).Where(f => r.Author == "Codex" &&
                                !String.IsNullOrEmpty(f) && f.IndexOf(@"\assistant-deliveries\" + d.Ticket + @"\", StringComparison.OrdinalIgnoreCase) >= 0)
                                .Select(Path.GetFileName).ToArray() }).ToArray() };
            }).ToArray();
        }
        // Group deliveries can use separate durable queues. Read their receipts without
        // re-dispatching or resolving anything on behalf of the originating provider.
        internal static List<RequestItem> ReadScopedTickets(string workId, IEnumerable<string> ticketIds,
            DispatchQueue dispatch, Coordination coordination)
        {
            var ids = new HashSet<string>(ticketIds.Where(id => !String.IsNullOrEmpty(id)), StringComparer.Ordinal);
            if (ids.Count == 0) return new List<RequestItem>();
            var ordinary = dispatch.Read().Where(q => ids.Contains(q.Id) && q.WorkId == workId && q.Destination != "Codex");
            var codex = coordination.ReadAssistant(workId)
                .Where(t => ids.Contains(t.Id) && t.OriginWorkId == workId && t.OwnerWorkId == workId &&
                    t.Request != null && t.Events != null && t.Events.Count > 0 && t.Request.Id == t.Id && t.Request.WorkId == workId && t.Request.Destination == "Codex" &&
                    CodexTicketTargetMatches(t.Request.Target, "codex://threads/" + t.ThreadId))
                .Select(t => {
                    var request = t.Request;
                    request.State = t.Latest.Status;
                    request.UpdatedAt = t.Latest.RecordedAt;
                    if (t.Latest.Status == Coordination.AssistantBlocked || t.Latest.Status == Coordination.DeliveryUnavailable ||
                        (t.Latest.Status == Coordination.Queued &&
                        (t.Latest.Note ?? "").StartsWith(CodexDirectDelivery.Steered, StringComparison.Ordinal)))
                        request.Receipt = t.Latest.Note;
                    request.Delivered = t.Events.Any(e => e.Status == Coordination.Accepted || e.Status == Coordination.Resolved);
                    return request;
                });
            return ordinary.Concat(codex).GroupBy(q => q.Id, StringComparer.Ordinal)
                .Where(g => g.Count() == 1).Select(g => g.Single()).ToList();
        }

        internal static bool MatchesTicket(GroupPost post, GroupDelivery row, RequestItem request)
        {
            return post != null && row != null && request != null && !String.IsNullOrEmpty(row.Ticket) &&
                request.Id == row.Ticket && request.WorkId == post.WorkId && request.Destination == row.Member &&
                (row.Member == "Dot" || (row.Member == "Codex" ? CodexTicketTargetMatches(request.Target, row.Target) : String.Equals(request.Target, row.Target, StringComparison.Ordinal)));
        }

        private static bool CodexTicketTargetMatches(string ticketTarget, string boundTarget)
        {
            const string prefix = "codex://threads/";
            const string delimiter = " · ";
            Guid expected, actual;
            if (String.IsNullOrEmpty(ticketTarget) || String.IsNullOrEmpty(boundTarget) ||
                !boundTarget.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            int split = ticketTarget.LastIndexOf(delimiter, StringComparison.Ordinal);
            return split > 0 && Guid.TryParseExact(boundTarget.Substring(prefix.Length), "D", out expected) &&
                Guid.TryParseExact(ticketTarget.Substring(split + delimiter.Length), "D", out actual) && expected == actual;
        }

        internal static string DeliveryState(GroupPost post, GroupDelivery row, RequestItem request)
        {
            if (!MatchesTicket(post,row,request))
                return request != null ? "回执身份不符，待核对" :
                    row.State == "登记中" || (row.State ?? "").StartsWith("已登记", StringComparison.Ordinal)
                    ? "未找到原始票据，待核对" : row.State;
            if (request.State=="已取消" && request.Receipt==DispatchQueue.GroupCancelled) return "已撤回";
            if (row.Member=="WorkBuddy") return WorkBuddyQueuePolicy.DisplayState(request);
            if (row.Member == "Codex" && request.State == Coordination.Queued &&
                (request.Receipt ?? "").StartsWith(CodexDirectDelivery.Steered, StringComparison.Ordinal))
                return "已引导";
            if (row.Member == "Gemini" && request.State == "已取消" && request.Receipt == WebRelay.DirectExpired)
                return "已过期";
            return String.IsNullOrWhiteSpace(request.State) ? row.State : request.State;
        }

        internal static bool MayDisplayReply(GroupPost post, GroupDelivery row, RequestItem request, ConversationMessage reply)
        {
            return MatchesTicket(post,row,request) && !WorkBuddyQueuePolicy.Failed(request) && Belongs(row,reply);
        }

        internal static bool Belongs(GroupDelivery row, ConversationMessage reply)
        {
            if (String.IsNullOrEmpty(row.Ticket) || reply.ObservedOnly || reply.Author != row.Member) return false;
            return reply.QuestionId == row.Ticket + ":request" &&
                (row.Member == "Dot" || String.Equals(row.Member == "Codex" ? reply.Thread : reply.Source, row.Target, StringComparison.Ordinal));
        }
    }
}
