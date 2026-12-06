using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    public sealed class GeminiUploadObservation
    {
        public string WorkId { get; set; }
        public string Target { get; set; }
        public string BatchId { get; set; }
        public string AttemptId { get; set; }
        public string PageEpoch { get; set; }
        public string Source { get; set; }
        public string Code { get; set; }
        public string At { get; set; }
    }

    public sealed class GeminiUploadAttempt
    {
        public string Id { get; set; }
        public string StartedAt { get; set; }
        public string Phase { get; set; }
        public string StopReason { get; set; }
        public string NextCheckAt { get; set; }
        public string Outcome { get; set; }
        public string PageVisibility { get; set; }
        public string PageEpoch { get; set; }
    }

    public sealed class GeminiUploadResume
    {
        public string Id { get; set; }
        public string FromAttemptId { get; set; }
        public string PageEpoch { get; set; }
        public string AuthorizedAt { get; set; }
        public string Reason { get; set; }
        public string StartedAttemptId { get; set; }
    }

    public sealed class GeminiUploadDelivery
    {
        public string State { get; set; }
        public string Reason { get; set; }
        public string CheckedAt { get; set; }
        public List<GeminiUploadAttempt> Attempts { get; set; }
        public GeminiUploadObservation LastObservation { get; set; }
        public string LastProvenNotClickedAttemptId { get; set; }
        public List<GeminiUploadResume> Resumes { get; set; }

        public GeminiUploadDelivery() { Attempts = new List<GeminiUploadAttempt>(); Resumes = new List<GeminiUploadResume>(); }
    }

    internal sealed partial class SharedConversation
    {
        private static readonly int[] GeminiUploadRetrySeconds = { 10, 30, 60 };

        internal static GeminiUploadResume LatestGeminiUploadResume(GeminiSidecarReply reply)
        {
            return reply.Delivery == null || reply.Delivery.Resumes == null ? null : reply.Delivery.Resumes.LastOrDefault();
        }

        internal object ResumeRegisteredGeminiUpload(string id, string batch, string lastAttempt,
            string pageEpoch, string authorization, string reason)
        {
            batch = GeminiUploadKey(batch);
            if (!Regex.IsMatch(authorization ?? "", @"\A[0-9a-f]{32}\z") || String.IsNullOrWhiteSpace(reason) || reason.Length > 500)
                throw new InvalidDataException("恢复须提供唯一授权编号和具体原因。");
            object result = null;
            WithLock(id, () => {
                var state = GeminiFirstState(id);
                var reply = state.SidecarReplies.SingleOrDefault(r => r.BatchId == batch && r.RegisteredUpload);
                if (reply == null || !state.Enabled || !state.Sidecar || !GeminiFirstMatches(id, state.GeminiUrl) ||
                    !RegisteredGeminiUploadBindingMatches(id, reply, state.GeminiUrl))
                    throw new InvalidDataException("原批次或绑定已变化。");
                var delivery = reply.Delivery;
                var existing = delivery == null || delivery.Resumes == null ? null : delivery.Resumes.SingleOrDefault(r => r.Id == authorization);
                if (existing != null)
                {
                    if (existing.FromAttemptId != lastAttempt || existing.PageEpoch != pageEpoch || existing.Reason != reason)
                        throw new InvalidDataException("同一恢复授权的内容已变化。");
                    result = existing;
                    return;
                }
                var latest = delivery == null ? null : delivery.Attempts.LastOrDefault();
                if (latest == null || latest.Id != lastAttempt || latest.PageEpoch != pageEpoch ||
                    String.IsNullOrEmpty(pageEpoch) || (delivery.State != "blocked" && delivery.State != "expired") ||
                    reply.Claimed || reply.NativeId != null || reply.ClickNativeId != null || reply.ClaimedAt != null ||
                    reply.UploadAttempt != null || delivery.Attempts.Any(a => a.Phase == "claim" || a.Phase == "click" || a.Phase == "receipt"))
                    throw new InvalidDataException("仅能恢复核实未领取发送权的原批次；已发送或状态不明时只核对回执。");
                VerifyRegisteredGeminiUploadStaging(reply);
                if (reply.Files == null || reply.Files.Count != 1 ||
                    !Regex.IsMatch(Path.GetExtension(reply.Files[0]), @"\A\.(png|jpe?g|gif|webp|bmp)\z", RegexOptions.IgnoreCase))
                    throw new InvalidDataException("原草稿接续目前用于单张图片；其它附件保持原记录待核对。");
                var resume = new GeminiUploadResume { Id = authorization, FromAttemptId = lastAttempt,
                    PageEpoch = pageEpoch, AuthorizedAt = WorkStore.Now.ToString("o"), Reason = reason };
                if (delivery.Resumes == null) delivery.Resumes = new List<GeminiUploadResume>();
                delivery.Resumes.Add(resume);
                delivery.State = "waiting";
                delivery.Reason = "已明确授权接续原附件，等待原页归属核验";
                delivery.CheckedAt = resume.AuthorizedAt;
                Write(GeminiFirstFile(id), state);
                result = resume;
            });
            return result;
        }

        internal object QueueCodexGeminiUpload(string id, string questionId, string key, string content, string[] paths)
        {
            return QueueRegisteredGeminiUpload(id, questionId, key, content, paths, false);
        }

        internal object QueueWorkBuddyGeminiUpload(string id, string key, string content, string[] paths, string sourceId = null, string expectedGemini = null)
        {
            return QueueRegisteredGeminiUpload(id, null, key, content, paths, true, sourceId, expectedGemini);
        }

        internal const string WorkBuddyGeminiUploadUsage =
            "--workbuddy-gemini-upload <工作ID> <GUID> <UTF-8发送说明> <附件绝对路径...> [--source <工作台请求ID>]；" +
            "--workbuddy-gemini-upload-check <工作ID> <GUID>。" +
            "说明首行写「用户要求原文」，下一行逐字粘贴本工作原生用户的外发要求，空一行后以「审阅需求」开头写审阅项。" +
            "工作台投递过来的请求应带 --source <请求ID>，把 Gemini 回复挂回该请求；不带时仍按已授权原文绑定。" +
            "本轮新准备的截图和文件可直接提交。按工作范围选择用户允许发给 Gemini 的资料，校验值留在本机。";

        private object QueueRegisteredGeminiUpload(string id, string questionId, string key, string content, string[] paths, bool workBuddy, string workBuddySourceId = null, string expectedGemini = null)
        {
            if (paths.Length == 0 || paths.Length > 10)
                throw new InvalidDataException("请提供本次发送的 GUID 和 1 至 10 个文件。");
            key = GeminiUploadKey(key);
            string text = SidecarPublicText(FirstText(content, 12000, "发送说明"));
            if (text.Length == 0 || text != content.Trim())
                throw new InvalidDataException("发送说明中含有本机核验哈希，请在本机留档。");
            foreach (string path in paths)
            {
                ValidateSidecarFile(path);
                if (new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Network || new FileInfo(path).Length == 0)
                    throw new InvalidDataException("请选择有内容的本机文件。");
            }
            string[] names = paths.Select(Path.GetFileName).ToArray();
            if (workBuddy)
            {
                SidecarTransmissionReview.ValidateWorkBuddyDelegationText(text);
                if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length ||
                    names.Any(name => SidecarPublicText(name) != name) || names.Count(WorkBuddyUploadImage) > 3)
                    throw new InvalidDataException("请选择不同文件名的本轮附件，每条消息最多含 3 张图片，文件名不得含核验哈希。");
                foreach (string name in names)
                {
                    SidecarTransmissionReview.ValidateWorkBuddyDelegationText(name);
                    if (Regex.IsMatch(name, @"\A(?:\.env(?:\.(?!example\z|sample\z|template\z).+)?|id_(?:rsa|dsa|ecdsa|ed25519)|credentials(?:\..*)?)\z|\.(?:pfx|p12|ppk|kdbx)\z|(?:\A|[._-])private[-_]?key(?:\z|[._-])",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        throw new InvalidDataException("密钥或凭据文件须留在本机。");
                    if (Regex.IsMatch(name, @"\A(?:patient[-_ ]?keys?|患者键)(?:[._-]|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        throw new InvalidDataException("患者键文件须留在本机。");
                }
            }

            string[] hashes = GeminiUploadHashes(paths);

            string parent = null;
            string root = null;
            WithLock(id, () => {
                var state = GeminiFirstState(id);
                if (!state.Enabled || !state.Sidecar || !GeminiFirstMatches(id, state.GeminiUrl))
                    throw new InvalidDataException("当前工作缺少可投递的 Gemini 原对话旁听。请核对专属绑定和监听状态。");
                if (expectedGemini != null && state.GeminiUrl != expectedGemini)
                    throw new InvalidDataException("Gemini 绑定已变化；未登记或发送截图。");
                var route = coordination.Route();
                var contact = workBuddy ? WorkBindings.WorkBuddyContact(route, id) : Binding(id).Contacts.Single(c => c.Agent == "Codex");
                var target = contact.Target;
                if (String.IsNullOrEmpty(target) || (workBuddy && !contact.Dedicated))
                    throw new InvalidDataException(workBuddy ? "当前工作未绑定专属 WorkBuddy 原对话。" : "找不到绑定的 Codex 原对话。");
                var originals = TimelineRows(id).Where(m => m.Author == "用户").GroupBy(m => m.Id)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
                ApplyThreadContinuations(id, originals);
                ConversationMessage question;
                if (workBuddy && !String.IsNullOrEmpty(workBuddySourceId))
                {
                    string sourceKey = workBuddySourceId.EndsWith(":request", StringComparison.Ordinal) ? workBuddySourceId : workBuddySourceId + ":request";
                    question = null;
                    if (!originals.TryGetValue(workBuddySourceId, out question) || question.Author != "用户")
                        originals.TryGetValue(sourceKey, out question);
                    if (question == null || question.Author != "用户" || question.Thread != target ||
                        !(workBuddySourceId.EndsWith(":request", StringComparison.Ordinal) || question.Id.EndsWith(":request", StringComparison.Ordinal)))
                        throw new InvalidDataException("指定的工作台请求不在本工作中。");
                }
                else if (workBuddy)
                    question = WorkBuddyGeminiUploadSource(text, originals.Values, target, state.GeminiUrl);
                else if (!(originals.TryGetValue(questionId, out question) || originals.TryGetValue(questionId + ":request", out question)) ||
                    question.Thread != target)
                    throw new InvalidDataException("找不到本工作已绑定的 Codex 原问题。");
                parent = question.Id;
                root = ResolveThreadRoot(question, originals);
                var previous = state.SidecarReplies.SingleOrDefault(r => r.BatchId == key);
                if (previous != null)
                {
                    if ((workBuddy ? previous.WorkBuddyUploadSourceId != parent || previous.WorkBuddyUploadThread != target ||
                        previous.WorkBuddyUploadTarget != state.GeminiUrl :
                        previous.CodexQuestionId != parent || previous.CodexThread != target) ||
                        previous.RegisteredUploadTarget != null && previous.RegisteredUploadTarget != state.GeminiUrl ||
                        previous.Text != text || previous.UploadHashes == null || previous.UploadNames == null ||
                        !previous.UploadHashes.SequenceEqual(hashes) || !previous.UploadNames.SequenceEqual(names))
                        throw new InvalidDataException("同一发送批次的原问题、说明或附件版本已变化。");
                    return;
                }
                var files = StageSidecarFiles(id, key, paths.Select(path => new GeminiSidecarLookup { Result = path }).ToList());
                if (!GeminiUploadHashes(files).SequenceEqual(hashes))
                    throw new InvalidDataException("归档期间附件版本发生变化，请重新登记。");
                state.SidecarReplies.Add(new GeminiSidecarReply {
                    BatchId = key, Text = text, Files = files,
                    CodexQuestionId = workBuddy ? null : parent, CodexThread = workBuddy ? null : target,
                    WorkBuddyUploadSourceId = workBuddy ? parent : null, WorkBuddyUploadThread = workBuddy ? target : null,
                    WorkBuddyUploadTarget = workBuddy ? state.GeminiUrl : null,
                    RegisteredUploadTarget = state.GeminiUrl,
                    // Older senders require Gemini source IDs for this bit and cannot claim a WorkBuddy upload.
                    FromGeminiDelegation = workBuddy,
                    QueuedAt = WorkStore.Now.ToString("o"),
                    UploadNames = names, UploadHashes = hashes
                });
                Write(GeminiFirstFile(id), state);
            });
            var audit = dispatch.PublishDotExecution(id, "gemini-upload." + key, root,
                "核对 Gemini 附件送达。使用 " + (workBuddy ? "--workbuddy-gemini-upload-check " : "--gemini-sidecar-upload-check ") + id + " " + key +
                "；按返回状态等待或确认已交付。由工作台负责在已绑定原页补发经证实未点击的批次。");
            return new { BatchId = key, SourceId = parent, AuditId = audit.Id };
        }

        private static string GeminiUploadKey(string key)
        {
            Guid uploadId;
            if (!Guid.TryParse(key, out uploadId) || uploadId == Guid.Empty)
                throw new InvalidDataException("请提供本次发送的 GUID。");
            return uploadId.ToString("N");
        }

        private static string[] GeminiUploadHashes(System.Collections.Generic.IEnumerable<string> paths)
        {
            using (var sha = SHA256.Create())
                return paths.Select(path => {
                    using (var input = File.OpenRead(path)) return Convert.ToBase64String(sha.ComputeHash(input));
                }).ToArray();
        }

        private static bool WorkBuddyUploadImage(string name)
        {
            return Regex.IsMatch(Path.GetExtension(name), @"\A\.(png|jpe?g|gif|webp|bmp|tiff?|heic|heif|avif|svg)\z", RegexOptions.IgnoreCase);
        }

        private static ConversationMessage WorkBuddyGeminiUploadSource(string text,
            System.Collections.Generic.IEnumerable<ConversationMessage> rows, string buddy, string gemini)
        {
            const string header = "用户要求原文\n";
            var content = text.Replace("\r\n", "\n");
            int end = content.IndexOf("\n\n审阅需求\n", StringComparison.Ordinal);
            if (!content.StartsWith(header, StringComparison.Ordinal) || end < header.Length)
                throw new InvalidDataException("说明须分列「用户要求原文」和「审阅需求」，以便核对外发授权。");
            string original = content.Substring(header.Length, end - header.Length);
            var matching = rows.Where(row => row.VerifiedUploadUser && !row.ListenerNotice && !row.SidecarTurn &&
                row.DelegatedBy == null && row.WorkBuddyRequestId == null && row.WorkBuddyAssignmentAuthor == null &&
                (row.Thread == buddy || row.Thread == gemini) && row.Text != null &&
                row.Text.Replace("\r\n", "\n").Trim() == original).ToArray();
            const string action = @"(?:发送|发给|发到|上传|投递|转交|送审)";
            string requestedAction = Regex.Replace(original,
                @"(?:已经|已|曾经|刚刚|有没有|是否(?:已经|已)?)(?:\s*把[^，。！？；,!?;\r\n]*?)?\s*" + action, "");
            if (matching.Length != 1 || !Regex.IsMatch(original, @"(?<![A-Za-z0-9_])Gemini(?![A-Za-z0-9_])", RegexOptions.IgnoreCase) ||
                !Regex.IsMatch(requestedAction, action) ||
                SidecarTransmissionReview.WorkBuddyDelegationOnHold(original) ||
                Regex.IsMatch(original, @"(?:不要|不得|不能|暂[且时]?不|先[别不]|禁止|请勿|切勿|仅作|仅供|尚未授权|未获授权)"))
                throw new InvalidDataException("找不到当前工作中唯一、明确授权发给 Gemini 的原生用户要求。");
            return matching[0];
        }

        internal static void VerifyRegisteredGeminiUploadStaging(GeminiSidecarReply reply)
        {
            if (!reply.RegisteredUpload) return;
            if (reply.Files == null || reply.UploadHashes == null || !GeminiUploadHashes(reply.Files).SequenceEqual(reply.UploadHashes))
                throw new InvalidDataException("附件留存版本与本轮授权版本不一致。");
        }

        private bool CodexGeminiUploadBindingMatches(string id, GeminiSidecarReply reply)
        {
            return Binding(id).Contacts.Single(c => c.Agent == "Codex").Target == reply.CodexThread;
        }

        private bool WorkBuddyGeminiUploadBindingMatches(string id, GeminiSidecarReply reply, string gemini)
        {
            if (reply.WorkBuddyUploadTarget != gemini) return false;
            var buddy = WorkBindings.WorkBuddyContact(coordination.Route(), id);
            return buddy.Dedicated && buddy.Target == reply.WorkBuddyUploadThread;
        }

        private bool RegisteredGeminiUploadBindingMatches(string id, GeminiSidecarReply reply, string gemini)
        {
            if (reply.RegisteredUploadTarget != null && reply.RegisteredUploadTarget != gemini) return false;
            if (reply.WorkBuddyUploadSourceId != null) return WorkBuddyGeminiUploadBindingMatches(id, reply, gemini);
            return reply.CodexQuestionId == null || CodexGeminiUploadBindingMatches(id, reply);
        }

        internal static bool GeminiUploadRetryReady(GeminiSidecarReply reply, DateTimeOffset now)
        {
            var delivery = reply.Delivery;
            if (delivery == null) return true;
            if (delivery.State == "retry")
            {
                DateTimeOffset next;
                var attempt = delivery.Attempts.LastOrDefault();
                return attempt != null && TryBeijingTime(attempt.NextCheckAt, out next) && next <= now;
            }
            return delivery.State == "preparing" || delivery.State == "waiting";
        }

        private static bool GeminiUploadOriginalUnavailable(string code)
        {
            return code == "binding-page-absent" || code == "binding-page-unmanaged" ||
                code == "binding-page-duplicate" || code == "binding-inventory-unavailable";
        }

        internal static bool GeminiUploadWaitingForOriginal(GeminiUploadDelivery delivery)
        {
            return delivery != null && delivery.Reason != null && delivery.LastObservation != null &&
                GeminiUploadOriginalUnavailable(delivery.LastObservation.Code);
        }

        private static bool ValidGeminiUploadPageEpoch(string epoch)
        {
            return epoch == null || epoch.Length > 0 && epoch.Length <= 300 && !epoch.Any(Char.IsControl);
        }

        private bool BeginRegisteredGeminiUploadAttempt(string id, GeminiFirstState state, GeminiSidecarReply reply, string attempt,
            string pageEpoch)
        {
            if (!reply.RegisteredUpload || !Regex.IsMatch(attempt, @"\A[0-9a-f]{32}\z") ||
                !ValidGeminiUploadPageEpoch(pageEpoch)) return false;
            var now = WorkStore.Now;
            var delivery = reply.Delivery ?? (reply.Delivery = new GeminiUploadDelivery());
            var last = delivery.Attempts.LastOrDefault();
            if (last != null && last.Id == attempt) return last.Outcome == null && last.PageEpoch == pageEpoch;
            if (delivery.LastProvenNotClickedAttemptId == attempt || delivery.Attempts.Any(row => row.Id == attempt)) return false;
            if (last != null && last.Outcome == null)
            {
                ScheduleRegisteredGeminiUploadRetry(reply, last, "上次准备中断，尚未领取发送权", now);
                Write(GeminiFirstFile(id), state);
                return false;
            }
            var resume = LatestGeminiUploadResume(reply);
            bool resuming = resume != null && resume.StartedAttemptId == null && last != null &&
                resume.FromAttemptId == last.Id && resume.PageEpoch == pageEpoch;
            if (!resuming && delivery.Attempts.Count(row => row.Phase != "preflight") > GeminiUploadRetrySeconds.Length) return false;
            if (resuming) resume.StartedAttemptId = attempt;
            delivery.Attempts.Add(new GeminiUploadAttempt { Id = attempt, StartedAt = now.ToString("o"), Phase = "prepare", PageEpoch = pageEpoch });
            delivery.State = "preparing";
            delivery.Reason = null;
            delivery.CheckedAt = now.ToString("o");
            Write(GeminiFirstFile(id), state);
            return true;
        }

        private bool RecordRegisteredGeminiUploadProgress(string id, string batch, string attempt, string phase, string pageVisibility,
            string pageEpoch)
        {
            var state = GeminiFirstState(id);
            var reply = state.SidecarReplies.SingleOrDefault(r => r.BatchId == batch);
            var latest = reply == null || reply.Delivery == null ? null : reply.Delivery.Attempts.LastOrDefault();
            if (latest == null || latest.Id != attempt || latest.PageEpoch != pageEpoch ||
                (latest.Outcome != null && !(latest.Outcome == "expired_receipt" && phase == "receipt")) ||
                !RegisteredGeminiUploadBindingMatches(id, reply, state.GeminiUrl) ||
                (phase == "click" || phase == "receipt") &&
                    (!reply.Claimed || reply.UploadNotClicked || reply.UploadAttempt != attempt))
                return false;
            if (latest.Phase != phase || pageVisibility != null && latest.PageVisibility != pageVisibility)
            {
                latest.Phase = phase;
                if (pageVisibility != null) latest.PageVisibility = pageVisibility;
                reply.Delivery.CheckedAt = WorkStore.Now.ToString("o");
                Write(GeminiFirstFile(id), state);
            }
            return true;
        }

        private static void ScheduleRegisteredGeminiUploadRetry(GeminiSidecarReply reply, GeminiUploadAttempt attempt,
            string reason, DateTimeOffset now)
        {
            var delivery = reply.Delivery;
            delivery.CheckedAt = now.ToString("o");
            delivery.Reason = attempt.StopReason = reason;
            var index = delivery.Attempts.Count(row => row.Phase != "preflight") - 1;
            DateTimeOffset deadline;
            if (!TryGeminiSidecarDeadline(reply, out deadline) || deadline <= now)
            {
                delivery.State = attempt.Outcome = "expired";
                attempt.NextCheckAt = null;
            }
            else if (index >= GeminiUploadRetrySeconds.Length ||
                LatestGeminiUploadResume(reply) != null && LatestGeminiUploadResume(reply).StartedAttemptId == attempt.Id)
            {
                delivery.State = attempt.Outcome = "blocked";
                delivery.Reason = "已达本轮重试上限 · " + reason;
                attempt.NextCheckAt = null;
            }
            else
            {
                var next = now.AddSeconds(GeminiUploadRetrySeconds[index]);
                if (next >= deadline)
                {
                    delivery.State = attempt.Outcome = "blocked";
                    delivery.Reason = "投递窗口内已无下一次重试 · " + reason;
                    attempt.NextCheckAt = null;
                    return;
                }
                delivery.State = attempt.Outcome = "retry";
                attempt.NextCheckAt = next.ToString("o");
            }
        }

        private bool RecordRegisteredGeminiUploadOutcome(string id, GeminiFirstState state, string batch, string status,
            DateTimeOffset now, DateTimeOffset? requestStartedAt, GeminiUploadObservation observation)
        {
            var reply = state.SidecarReplies.SingleOrDefault(r => r.BatchId == batch && r.RegisteredUpload);
            if (reply == null || reply.NativeId != null || !GeminiFirstMatches(id, state.GeminiUrl) ||
                !RegisteredGeminiUploadBindingMatches(id, reply, state.GeminiUrl)) return false;
            if (ReconcileRegisteredGeminiUploadSchedule(id, state, reply, now)) return true;
            if (observation == null || observation.WorkId != id || observation.Target != state.GeminiUrl ||
                observation.BatchId != batch || !ValidGeminiUploadPageEpoch(observation.PageEpoch) ||
                (observation.Source != "browser" && (observation.Source != "worker" || observation.AttemptId != null ||
                    (observation.Code != "lease-unavailable" && observation.Code != "connection-unavailable")))) return false;

            bool originalUnavailable = GeminiUploadOriginalUnavailable(observation.Code);
            if (originalUnavailable && observation.AttemptId != null) return false;
            if (observation.Code == "lease-unavailable" && GeminiUploadWaitingForOriginal(reply.Delivery)) return false;
            bool retry;
            bool blocked;
            switch (observation.Code)
            {
                case "attachment-preview-pending":
                case "composer-not-ready":
                case "attachment-input-unavailable":
                case "send-control-not-ready":
                case "page-changed":
                case "connection-unavailable":
                    retry = true;
                    blocked = false;
                    break;
                case "draft-conflict":
                case "attachment-selection-unconfirmed":
                case "unsupported-attachment":
                case "staged-attachment-invalid":
                    retry = false;
                    blocked = true;
                    break;
                case "attachment-preview-wait":
                case "binding-unavailable":
                case "attachment-viewer-open":
                case "bound-history-unreadable":
                case "prior-receipt-pending":
                case "lease-unavailable":
                case "not-clicked":
                case "receipt-pending":
                case "observed":
                    retry = blocked = false;
                    break;
                default:
                    if (!originalUnavailable) return false;
                    retry = blocked = false;
                    break;
            }

            var delivery = reply.Delivery;
            var latest = delivery == null ? null : delivery.Attempts.LastOrDefault();
            var attempt = observation.AttemptId == null ? null : latest;
            if (observation.AttemptId != null && (attempt == null || attempt.Id != observation.AttemptId ||
                attempt.PageEpoch != observation.PageEpoch || reply.Claimed && reply.UploadAttempt != observation.AttemptId ||
                attempt.Outcome != null && attempt.Outcome != "expired_receipt")) return false;
            DateTimeOffset lastActivity;
            if (attempt == null && requestStartedAt.HasValue && delivery != null &&
                TryBeijingTime(delivery.CheckedAt, out lastActivity) && lastActivity >= requestStartedAt.Value &&
                (latest != null || delivery.State == "blocked")) return false;

            if (delivery == null) delivery = reply.Delivery = new GeminiUploadDelivery();
            var previous = delivery.LastObservation;
            bool same = previous != null && previous.AttemptId == observation.AttemptId &&
                previous.PageEpoch == observation.PageEpoch && previous.Source == observation.Source && previous.Code == observation.Code;
            if (same && delivery.Reason == status) return false;
            observation.At = now.ToString("o");
            delivery.LastObservation = observation;
            if (reply.Claimed)
            {
                if (!reply.UploadNotClicked && delivery.State != "expired_receipt") delivery.State = "checking_receipt";
            }
            else if (attempt != null && attempt.Outcome == null && retry)
            {
                ScheduleRegisteredGeminiUploadRetry(reply, attempt, status, now);
                return true;
            }
            else if (blocked && (attempt != null && attempt.Outcome == null || latest == null ||
                attempt == null && delivery.State == "retry" && GeminiUploadRetryReady(reply, now)))
            {
                delivery.State = "blocked";
                if (attempt != null)
                {
                    attempt.Outcome = "blocked";
                    attempt.StopReason = status;
                }
            }
            else if (delivery.State == null) delivery.State = "waiting";
            if (delivery.State != "expired" && delivery.State != "expired_receipt" &&
                (delivery.State != "retry" || attempt != null || originalUnavailable) &&
                (delivery.State != "blocked" || blocked))
                delivery.Reason = status;
            delivery.CheckedAt = now.ToString("o");
            return true;
        }

        private bool ReconcileRegisteredGeminiUploadSchedule(string id, GeminiFirstState state, GeminiSidecarReply reply, DateTimeOffset now)
        {
            if (reply.NativeId != null || !RegisteredGeminiUploadBindingMatches(id, reply, state.GeminiUrl)) return false;
            DateTimeOffset deadline;
            if (!TryGeminiSidecarDeadline(reply, out deadline)) return false;
            var delivery = reply.Delivery;
            var attempt = delivery == null ? null : delivery.Attempts.LastOrDefault();
            if (deadline <= now)
            {
                string outcome = reply.Claimed && !reply.UploadNotClicked ? "expired_receipt" : "expired";
                if (delivery == null || delivery.State == outcome) return false;
                delivery.State = outcome;
                delivery.CheckedAt = now.ToString("o");
                delivery.Reason = outcome == "expired_receipt" ? "投递窗口已过，仅核对原页回执" : WebRelay.DirectExpired;
                if (attempt != null && (attempt.Outcome == null || outcome == "expired_receipt"))
                {
                    attempt.Outcome = outcome;
                    attempt.StopReason = delivery.Reason;
                    attempt.NextCheckAt = null;
                }
                return true;
            }
            if (!reply.Claimed || !reply.UploadNotClicked || reply.ClickNativeId != null ||
                !Regex.IsMatch(reply.UploadAttempt ?? "", @"\A[0-9a-f]{32}\z") ||
                (attempt != null && attempt.Id != reply.UploadAttempt)) return false;
            if (delivery == null) delivery = reply.Delivery = new GeminiUploadDelivery();
            delivery.LastProvenNotClickedAttemptId = reply.UploadAttempt;
            reply.Claimed = false;
            reply.UploadNotClicked = false;
            reply.UploadAttempt = reply.AnchorId = reply.ClaimedAt = reply.PreviewImageFlags = null;
            if (attempt != null)
                ScheduleRegisteredGeminiUploadRetry(reply, attempt, "已核实本次未点击发送", now);
            else
            {
                delivery.State = "waiting";
                delivery.Reason = "已核实上次未点击发送，补发已排队";
                delivery.CheckedAt = now.ToString("o");
            }
            return true;
        }

        internal void RefreshRegisteredGeminiUploads(string id, string target)
        {
            var verified = new HashSet<string>(StringComparer.Ordinal);
            WithLock(id, () => {
                var state = GeminiFirstState(id);
                if (!GeminiFirstMatches(id, target) || !state.Sidecar || state.GeminiUrl != target) return;
                var now = WorkStore.Now;
                bool changed = false;
                foreach (var reply in state.SidecarReplies.Where(row => row.RegisteredUpload))
                {
                    if (IsGeminiUserNativeId(reply.NativeId)) verified.Add(reply.BatchId);
                    else if (reply.NativeId == null && (reply.Delivery != null || reply.UploadNotClicked))
                        changed |= ReconcileRegisteredGeminiUploadSchedule(id, state, reply, now);
                }
                if (changed) Write(GeminiFirstFile(id), state);
            });
            if (verified.Count == 0) return;
            foreach (string batch in dispatch.IncompleteGeminiUploadAuditBatches(id).Where(verified.Contains))
                CompleteRegisteredGeminiUploadAudit(id, target, batch);
        }

        internal void ReportRegisteredGeminiUploadWait(string id, string target, string code, string status)
        {
            var state = GeminiFirstState(id);
            if (!state.Enabled || !state.Sidecar || state.GeminiUrl != target || !GeminiFirstMatches(id, target)) return;
            var active = ActiveGeminiPreparation(id, target, state);
            var pending = state.SidecarReplies.LastOrDefault(reply => (active == null || active.Matches("reply", reply.BatchId)) &&
                CanSendGeminiSidecarReply(id, state, reply));
            if (pending == null || !pending.RegisteredUpload) return;
            ReportGeminiCommand(id, target, status, pending.BatchId, registeredUpload: true, uploadObservation: new GeminiUploadObservation {
                WorkId = id, Target = target, BatchId = pending.BatchId, Source = "worker", Code = code
            });
        }

        internal bool CompleteRegisteredGeminiUploadAudit(string id, string target, string batch)
        {
            batch = GeminiUploadKey(batch);
            var state = GeminiFirstState(id);
            if (state.GeminiUrl != target || !GeminiFirstMatches(id, target)) return false;
            if (!state.SidecarReplies.Any(row => row.BatchId == batch && row.RegisteredUpload && IsGeminiUserNativeId(row.NativeId) &&
                RegisteredGeminiUploadBindingMatches(id, row, target))) return false;
            try { dispatch.CompleteGeminiUploadAudit(id, batch); return true; }
            catch (IOException ex) { Program.LogRuntimeFailure(ex); }
            catch (UnauthorizedAccessException ex) { Program.LogRuntimeFailure(ex); }
            catch (InvalidDataException ex) { Program.LogRuntimeFailure(ex); }
            return false;
        }

        private static void CompleteRegisteredGeminiUpload(GeminiSidecarReply reply, DateTimeOffset now)
        {
            if (!reply.RegisteredUpload) return;
            var delivery = reply.Delivery ?? (reply.Delivery = new GeminiUploadDelivery());
            delivery.State = "delivered";
            delivery.Reason = null;
            delivery.CheckedAt = now.ToString("o");
            var attempt = delivery.Attempts.LastOrDefault();
            if (attempt == null) return;
            attempt.Phase = "receipt";
            attempt.Outcome = "delivered";
            attempt.StopReason = attempt.NextCheckAt = null;
        }

        internal void MarkRegisteredGeminiUploadNotClicked(string id, string batch, string attempt)
        {
            WithLock(id, () => {
                var state = GeminiFirstState(id);
                var reply = state.SidecarReplies.SingleOrDefault(r => r.BatchId == batch);
                if (reply == null || !reply.RegisteredUpload || !reply.Claimed ||
                    reply.NativeId != null || reply.ClickNativeId != null ||
                    String.IsNullOrEmpty(attempt) || reply.UploadAttempt != attempt || !GeminiFirstMatches(id, state.GeminiUrl) ||
                    !RegisteredGeminiUploadBindingMatches(id, reply, state.GeminiUrl))
                    throw new InvalidDataException("本轮发送尝试已变化。");
                if (reply.UploadNotClicked) return;
                reply.UploadNotClicked = true;
                Write(GeminiFirstFile(id), state);
            });
        }

        internal object CheckCodexGeminiUpload(string id, string batch)
        {
            return CheckRegisteredGeminiUpload(id, batch, false);
        }

        internal object CheckWorkBuddyGeminiUpload(string id, string batch)
        {
            return CheckRegisteredGeminiUpload(id, GeminiUploadKey(batch), true);
        }

        private object CheckRegisteredGeminiUpload(string id, string batch, bool workBuddy)
        {
            string status = null;
            string nativeId = null;
            string[] files = null;
            string imageFlags = null;
            bool fromSnapshot = false;
            GeminiUploadDelivery delivery = null;
            bool definitivelyExpired = false;
            WithLock(id, () => {
                var state = GeminiFirstState(id);
                var reply = state.SidecarReplies.SingleOrDefault(r => r.BatchId == batch &&
                    (workBuddy ? r.WorkBuddyUploadSourceId != null : r.RegisteredUpload));
                if (reply == null) throw new InvalidDataException("当前工作找不到该附件发送记录。");
                var now = WorkStore.Now;
                delivery = reply.Delivery;
                files = reply.Files == null ? reply.UploadNames : reply.Files.Select(Path.GetFileName).ToArray();
                imageFlags = reply.PreviewImageFlags;
                fromSnapshot = reply.WorkBuddyReceiptFromSnapshot;
                nativeId = IsGeminiUserNativeId(reply.NativeId) ? reply.NativeId : null;
                // A terminal no-send status belongs to this immutable work/batch, even if the live binding changed.
                DateTimeOffset expires;
                if (reply.NativeId == null && reply.ClickNativeId == null && (!reply.Claimed || reply.UploadNotClicked) &&
                    delivery != null && delivery.State == "expired" && TryGeminiSidecarDeadline(reply, out expires) && expires <= now)
                {
                    definitivelyExpired = true;
                    status = WebRelay.DirectExpired;
                    return;
                }
                if (!GeminiFirstMatches(id, state.GeminiUrl) || !RegisteredGeminiUploadBindingMatches(id, reply, state.GeminiUrl))
                    throw new InvalidDataException("原对话绑定发生变化。");
                if (nativeId != null) { status = "已核实送达并关联原问题"; return; }
                DateTimeOffset deadline;
                if (!TryGeminiSidecarDeadline(reply, out deadline))
                {
                    status = "入队时间缺失，保留发送记录供核对";
                    return;
                }
                if (deadline <= now)
                {
                    status = reply.Claimed && !reply.UploadNotClicked ? "已过期，仅核对原页回执" : WebRelay.DirectExpired;
                    return;
                }
                status = reply.UploadNotClicked ? "已核实上次未点击发送，等待工作台排入补发" :
                    reply.Claimed ? "等待核实原页回执，暂不补发" :
                    delivery != null && delivery.State == "blocked" ? "附件未送达 · " + delivery.Reason :
                    GeminiUploadWaitingForOriginal(delivery) ? "等待接入绑定原页 · " + delivery.Reason :
                    delivery != null && delivery.State == "retry" ? "等待下次投递检查 · " + delivery.Reason :
                    delivery != null && delivery.State == "waiting" && delivery.LastProvenNotClickedAttemptId != null ?
                        "已核实上次未点击发送，补发已排队" :
                    "等待工作台投递";
            });
            if (definitivelyExpired) dispatch.ExpireUnsentGeminiUploadAudit(id, batch);
            return new { Status = status, NativeId = nativeId, AttachmentNames = files,
                PreviewVerified = imageFlags != null, NativeAttachmentsVerified = nativeId != null,
                NativeAttachmentEvidence = nativeId == null ? null : "native-message-attachment-association",
                ImagePreviews = imageFlags == null ? 0 : imageFlags.Count(flag => flag == '1'),
                ReceiptSource = nativeId == null ? null : fromSnapshot ? "点击完成后原页快照" : "原页点击回执",
                Delivery = delivery };
        }
    }
}
