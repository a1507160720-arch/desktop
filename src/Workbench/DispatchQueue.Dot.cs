using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DailyWorkDesk
{
    internal sealed partial class DispatchQueue
    {
        internal const string TaskGroupDotPreamble = TaskGroupDotNotice.DefaultText;
        private const string TaskGroupDotContext = "dailyworkdesk:t3code:dot-relay:v1";
        private const string TaskGroupDotNoticeContext = "dailyworkdesk:t3code:dot-relay:v2:";
        private const string TaskGroupDotSilentReceipt = "Dot 已阅，无需回复。";

        internal RequestItem PublishTaskGroupDot(GroupPost post, GroupDelivery route, string title, IList<RequestFileDraft> files)
        {
            if (route.Member != DotDestination || route.Target != "task-dot:" + post.WorkId ||
                route.Ticket != WorkGroupLedger.QueueKey(post, route))
                throw new InvalidDataException("Dot 群聊投递不属于当前任务。");
            string notice = TaskGroupDotNotice.Read(work.DirectoryPath);
            if (notice.Length > TaskGroupDotNotice.Limit) throw new InvalidDataException("Dot 须知事项超过长度限制，请先到设置中保存有效文本。");
            return Publish(DotDestination, null, title, post.Body, post.WorkId,
                files, sharedWorkContext: TaskGroupDotNoticeContext + notice, groupKey: route.Ticket);
        }

        internal static bool IsTaskGroupDotRelay(RequestItem item)
        {
            return item != null && item.Destination == DotDestination && IsDirectDotId(item.Id) &&
                (((item.SharedWorkContext ?? "").StartsWith(TaskGroupDotNoticeContext, StringComparison.Ordinal)) ||
                 (item.SharedWorkContext == TaskGroupDotContext &&
                  (item.Body ?? "").StartsWith(TaskGroupDotPreamble + "\n\n", StringComparison.Ordinal)));
        }

        internal RequestItem FinishTaskGroupDotSilently(string workId, string id, string token)
        {
            string claimId = DotClaimId(id, token);
            return WithDotTaskLock(id, () => {
                var task = DotTask(workId, id);
                if (!IsTaskGroupDotRelay(task) ||
                    !requests.Events().Any(r => r.WorkId == id && r.EventId == claimId))
                    throw new InvalidDataException("仅凭当前群聊 Dot 领取凭证，才能静默完成该事项。");
                if (task.State == "完成" && task.Receipt == TaskGroupDotSilentReceipt) return task;
                if (task.State != "处理中" && (task.State != "待验收" || task.Receipt != TaskGroupDotSilentReceipt))
                    throw new InvalidDataException("该事项已经有答复，或不处于可静默完成的状态。");
                if (ReadFeedback(workId).Any(e => e.Next == id && e.Project == DotDestination))
                    throw new InvalidDataException("该事项已有可见回复。");
                if (task.State == "处理中") task = UpdateCore(id, "待验收", TaskGroupDotSilentReceipt);
                return UpdateCore(id, "完成", TaskGroupDotSilentReceipt);
            });
        }

        internal const string DotChatWorkId = "workbench-dot-chat";
        private const string DotChatRoot = "dot-direct-inbox";
        private const string DotChatContext = SharedConversation.Envelope + "\n回复串：" + DotChatRoot;

        private static bool IsDotChatEnvelope(string destination, string workId, string context)
        {
            return destination == DotDestination && workId == DotChatWorkId && context == DotChatContext;
        }

        internal static bool IsDotChatMessage(RequestItem item)
        {
            return item != null && IsDirectDotTask(item) &&
                IsDotChatEnvelope(item.Destination, item.WorkId, item.SharedWorkContext);
        }

        internal RequestItem SendDotChat(string body, IList<RequestFileDraft> attachments)
        {
            if (work.IsDemo) throw new InvalidOperationException("演示版不向 Dot 投递。");
            body = (body ?? "").Trim();
            if ((body.Length == 0 && (attachments == null || attachments.Count == 0)) ||
                body.Length > Coordination.AssistantBodyLimit)
                throw new InvalidDataException("请输入文字或添加附件。");
            return Publish(DotDestination, null, body.Length == 0 ? "发送附件" : SharedConversation.Abbreviate(body, 100),
                body, DotChatWorkId, attachments, sharedWorkContext: DotChatContext);
        }

        internal object ReadDotChatInput(string id)
        {
            var request = DotTask(DotChatWorkId, id);
            if (!IsDotChatMessage(request)) throw new InvalidDataException("该事项不属于内置 Dot 对话。");
            return ReadDirectDotInput(request);
        }

        internal object ReadDotWorkInput(string workId, string id)
        {
            var request = DotTask(workId, id);
            if (!IsWorkDotMessage(request)) throw new InvalidDataException("该事项不是发给此工作的 Dot 留言。");
            return ReadDirectDotInput(request);
        }

        private object ReadDirectDotInput(RequestItem request)
        {
            bool relay = IsTaskGroupDotRelay(request);
            bool legacy = relay && request.SharedWorkContext == TaskGroupDotContext;
            string userBody = !relay ? null : legacy ? request.Body.Substring((TaskGroupDotPreamble + "\n\n").Length) : request.Body;
            string notice = !relay ? null : legacy ? TaskGroupDotPreamble : request.SharedWorkContext.Substring(TaskGroupDotNoticeContext.Length);
            string body = !relay || legacy ? request.Body : TaskGroupDotNotice.Compose(userBody, notice);
            return new { request.Id, request.WorkId, Body = body, request.State, request.CreatedAt, TaskGroupRelay = relay,
                TaskGroupRelayVersion = !relay ? 0 : legacy ? 1 : 2, UserBody = userBody, DotNotice = notice,
                Files = request.Attachments.Select(file => {
                    if (!RequestAttachment.KeyPattern.IsMatch(file.StorageKey))
                        throw new InvalidDataException("Dot 附件索引无效。");
                    var path = Path.Combine(AttachmentFolder(request), Path.GetFileName(file.StorageKey));
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Length != file.Bytes)
                        throw new InvalidDataException("Dot 附件不存在或大小已变更。");
                    return new { file.Name, file.Bytes, Path = path };
                }).ToArray() };
        }

        private RequestItem NotifyAfterDirectDotEnqueue(RequestItem item, string assignmentKey)
        {
            if (!work.IsDemo && assignmentKey == null && IsDirectDotTask(item))
                try { SlackDotWakeNotifier.Current.Notify(item.Id); } catch (Exception) { /* Saved requests never depend on notification. */ }
            return item;
        }

        private const string DotPrefix = "dot-task-";
        internal static string DotHash(string value)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }

        internal static string DotExecutionId(string workId, string requestKey)
        {
            return DotPrefix + DotHash(workId + "\n" + requestKey);
        }

        private static bool IsDotExecutionId(string id)
        {
            return Regex.IsMatch(id ?? "", @"\Adot-task-[0-9a-f]{64}\z");
        }

        private const string DotClaimReceipt = "Dot 已领取执行";

        private static bool IsDirectDotId(string id)
        {
            return Regex.IsMatch(id ?? "", @"\Awork-[0-9a-f]{32}\z");
        }

        internal static bool IsWorkDotMessage(RequestItem item)
        {
            return item != null && item.Destination == DotDestination && IsDirectDotId(item.Id) &&
                !String.IsNullOrWhiteSpace(item.WorkId) && item.WorkId != DotChatWorkId &&
                String.IsNullOrEmpty(item.Target) &&
                (String.IsNullOrEmpty(item.SharedWorkContext) || IsTaskGroupDotRelay(item) ||
                 SharedConversation.RecordedThreadRoot(item.SharedWorkContext) != null);
        }

        private static bool IsDirectDotTask(RequestItem item)
        {
            return IsWorkDotMessage(item) ||
                (item != null && IsDirectDotId(item.Id) &&
                 IsDotChatEnvelope(item.Destination, item.WorkId, item.SharedWorkContext));
        }

        private static bool IsDotTask(RequestItem item)
        {
            return item.Destination == DotDestination && (IsDotExecutionId(item.Id) || IsDirectDotTask(item));
        }

        private T WithDotTaskLock<T>(string id, Func<T> action)
        {
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.DotTask." +
                DotHash(requests.DirectoryPath.ToUpperInvariant() + "|" + id)))
            {
                bool own;
                try { own = gate.WaitOne(TimeSpan.FromSeconds(30)); }
                catch (AbandonedMutexException) { own = true; }
                if (!own) throw new IOException("Dot 执行事项正在写入，请重试。");
                try { return action(); }
                finally { gate.ReleaseMutex(); }
            }
        }

        internal RequestItem PublishDotExecution(string workId, string requestKey, string rootId, string body, string referenceId = null)
        {
            if (!Regex.IsMatch(rootId ?? "", @"\A[A-Za-z0-9+/_:=-]{1,160}\z") ||
                !Regex.IsMatch(requestKey ?? "", @"\A[A-Za-z0-9+/_:.=-]{1,180}\z") ||
                (referenceId != null && !Regex.IsMatch(referenceId, @"\A[A-Za-z0-9+/_:.=-]{1,160}\z")))
                throw new InvalidDataException("Dot 事项需要明确的来源编号和原问题编号。");
            string id = DotExecutionId(workId, requestKey);
            string context = SharedConversation.Envelope + "\n回复串：" + rootId + "\nDot 执行来源：" + requestKey;
            if (referenceId != null) context += "\n引用消息编号：" + referenceId;
            return WithDotTaskLock(id, () => {
                var existing = Read().SingleOrDefault(r => r.Id == id);
                if (existing != null)
                {
                    if (existing.WorkId != workId || existing.SharedWorkContext != context || existing.Body != body)
                        throw new InvalidDataException("同一来源的原问题或任务内容发生变化。");
                    return existing;
                }
                if (!work.Read(WorkStore.Now.Date).Work.Any(w => w.WorkId == workId))
                    throw new InvalidDataException("找不到 Dot 事项关联的工作。");
                var entry = new WorkEvent { WorkId = id, EventId = "new-" + id, RecordedAt = WorkStore.Now.ToString("o"),
                    Project = DotDestination, Title = SharedConversation.Abbreviate(body, 100), Note = body, Status = Pending,
                    Source = workId, SharedWorkContext = context, Milestones = new List<string>() };
                requests.ImportEvent(entry, null);
                return ToItem(entry, entry);
            });
        }

        private static string GeminiUploadAuditBatch(RequestItem task)
        {
            var match = Regex.Match(task.SharedWorkContext ?? "", @"(?m)^Dot 执行来源：gemini-upload\.(?<batch>[0-9a-f]{32})$");
            string batch = match.Groups["batch"].Value;
            return match.Success && task.Id == DotExecutionId(task.WorkId, "gemini-upload." + batch) ? batch : null;
        }

        internal static bool IsGeminiUploadAudit(RequestItem task)
        {
            return GeminiUploadAuditBatch(task) != null;
        }

        internal IEnumerable<string> IncompleteGeminiUploadAuditBatches(string workId)
        {
            return Read().Where(task => task.WorkId == workId &&
                (task.State == Pending || task.State == "处理中" || task.State == "待验收"))
                .Select(GeminiUploadAuditBatch).Where(batch => batch != null);
        }

        internal void CompleteGeminiUploadAudit(string workId, string batch)
        {
            string id = DotExecutionId(workId, "gemini-upload." + batch);
            WithDotTaskLock(id, () => {
                var task = Read().SingleOrDefault(r => r.Id == id && r.WorkId == workId && IsGeminiUploadAudit(r));
                if (task == null) return false;
                if (task.State == Pending) task = UpdateCore(id, "处理中", "Dot 核对绑定原页的附件回执");
                if (task.State == "处理中") task = UpdateCore(id, "待验收", "绑定原页已核实收件");
                if (task.State == "待验收") UpdateCore(id, "完成", "附件卡片已随原生发送记录关联");
                return true;
            });
        }

        internal void ExpireUnsentGeminiUploadAudit(string workId, string batch)
        {
            string id = DotExecutionId(workId, "gemini-upload." + batch);
            WithDotTaskLock(id, () => {
                var task = Read().SingleOrDefault(r => r.Id == id && r.WorkId == workId && IsGeminiUploadAudit(r));
                if (task == null || task.State == "完成" || task.State == "已取消") return false;
                UpdateCore(id, "已取消", "附件投递超时，未获原页收件回执；原附件记录保留。");
                return true;
            });
        }

        internal IEnumerable<object> PendingDotTasks(string workId)
        {
            var cutoff = PendingInbox.Read(work.DirectoryPath);
            return Read().Where(r => IsDotTask(r) && r.State == Pending && PendingInbox.CanDispatch(cutoff, r) &&
                (workId == null || workId == r.WorkId)).OrderBy(r => r.CreatedAt, StringComparer.Ordinal)
                .Select(r => new { r.Id, r.WorkId, r.Title, r.CreatedAt, GeminiUploadBatch = GeminiUploadAuditBatch(r), TaskGroupRelay = IsTaskGroupDotRelay(r) });
        }

        internal RequestItem DotTask(string workId, string id)
        {
            var item = Read().SingleOrDefault(r => r.Id == id && r.WorkId == workId && IsDotTask(r));
            if (item == null) throw new InvalidDataException("此工作没有对应的 Dot 执行事项。");
            return item;
        }

        private string DotClaimId(string id, string token)
        {
            Guid claim;
            if (!Guid.TryParse(token, out claim) || claim == Guid.Empty)
                throw new InvalidDataException("请提供本次 Dot 领取生成的 GUID。");
            return "dot-claim-" + DotHash(id + "|" + claim.ToString("N"));
        }

        internal RequestItem ClaimDotTask(string workId, string id, string token)
        {
            string claimId = DotClaimId(id, token);
            return WithDotTaskLock(id, () => {
                var task = DotTask(workId, id);
                if (IsGeminiUploadAudit(task))
                    throw new InvalidDataException("此核对事项请使用正文指定的附件回执核对命令。");
                if (task.State == "已取消") throw new InvalidDataException("此 Dot 事项已取消。");
                var history = requests.Events().Where(r => r.WorkId == id).ToList();
                if (history.Any(r => r.EventId == claimId)) return task;
                if (task.State != Pending) throw new InvalidDataException("此 Dot 事项已被领取。");
                if (!PendingInbox.CanDispatch(PendingInbox.Read(work.DirectoryPath), task))
                    throw new InvalidDataException("此 Dot 事项早于待处理事项起点，已移出待领队列。");
                var claim = history.Last();
                claim.EventId = claimId;
                claim.RecordedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture);
                claim.Status = "处理中";
                claim.Blocker = DotClaimReceipt;
                requests.ImportEvent(claim, null);
                return DotTask(workId, id);
            });
        }

        private static string DigestFile(string path)
        {
            using (var input = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
        }

        private string ArchiveDotFile(string id, string path)
        {
            var source = new Uri(WorkLink.Normalize(path));
            if (!source.IsFile || new DriveInfo(Path.GetPathRoot(source.LocalPath)).DriveType == DriveType.Network)
                throw new InvalidDataException("Dot 交付文件必须位于本机。");
            var dir = Path.Combine(work.DirectoryPath, "dot-deliveries", id);
            string dest = Path.Combine(dir, Path.GetFileName(source.LocalPath));
            if (!File.Exists(source.LocalPath) || new FileInfo(source.LocalPath).Length == 0)
                throw new InvalidDataException("Dot 交付文件缺失或为空。");
            Directory.CreateDirectory(dir);
            if (File.Exists(dest))
            {
                if (DigestFile(source.LocalPath) != DigestFile(dest)) throw new InvalidDataException("同一 Dot 交付的文件版本不同。");
                return new Uri(dest).AbsoluteUri;
            }
            string tmp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var input = File.Open(source.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                    output.Flush(true);
                }
                File.Move(tmp, dest);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
            return new Uri(dest).AbsoluteUri;
        }

        internal ImportResult RecordDotWorkProgress(string workId, string id, string token, string updateKey, string body)
        {
            if (!Regex.IsMatch(updateKey ?? "", @"\A[a-z0-9-]{1,64}\z") ||
                String.IsNullOrWhiteSpace(body) || body.Length > 4000)
                throw new InvalidDataException("请提供稳定的进度编号和有效的回复正文。");
            var claimId = DotClaimId(id, token);
            return WithDotTaskLock(id, () => {
                var task = DotTask(workId, id);
                if (!IsWorkDotMessage(task) || task.State != "处理中" ||
                    !requests.Events().Any(r => r.WorkId == id && r.EventId == claimId))
                    throw new InvalidDataException("仅当前领取者可以向同一工作原消息追加进度。");
                var entry = new WorkEvent { EventId = "dot-progress-" + DotHash(id + "|" + updateKey),
                    WorkId = workId, Project = DotDestination, Title = "Dot 工作进度", Status = "反馈",
                    Source = "Dot 执行进度", Next = id, Note = body.Trim(),
                    RecordedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture), Milestones = new List<string>() };
                var prior = ReadFeedback(workId).SingleOrDefault(e => e.EventId == entry.EventId);
                if (prior != null)
                {
                    if (prior.Next != id || prior.Note != entry.Note)
                        throw new InvalidDataException("同一进度编号已记录不同内容。");
                    return new ImportResult { Skipped = 1 };
                }
                return feedback.ImportEvent(entry, FeedbackValidator(true));
            });
        }

        private const int DotDeliveryFileLimit = 20;
        private const string DotDeliveryIndex = ".dot-delivery-files.json";

        // The original feedback row is the commit record. A sidecar is only read for that exact row,
        // and its first attachment must also be the existing legacy link (rollback-safe).
        internal static string[] DotDeliveryLinks(string dataDirectory, WorkEvent entry)
        {
            if (entry == null || entry.Project != DotDestination || entry.Source != "Dot 领取交付" ||
                entry.EventId != "result-" + entry.Next || !Regex.IsMatch(entry.Next ?? "", @"\Awork-[a-f0-9]{32}\z") ||
                String.IsNullOrWhiteSpace(entry.Link)) return new string[0];
            try
            {
                string directory = Path.GetFullPath(Path.Combine(dataDirectory, "dot-deliveries", entry.Next));
                string first = new Uri(WorkLink.Normalize(entry.Link)).LocalPath;
                if (!String.Equals(Path.GetDirectoryName(first), directory, StringComparison.OrdinalIgnoreCase)) return new string[0];
                var single = new[] { entry.Link };
                string index = Path.Combine(directory, DotDeliveryIndex);
                if (!File.Exists(index) || new FileInfo(index).Length > 24000) return single;
                try
                {
                    var names = new System.Web.Script.Serialization.JavaScriptSerializer()
                        .Deserialize<string[]>(File.ReadAllText(index, Encoding.UTF8));
                    if (names == null || names.Length < 2 || names.Length > DotDeliveryFileLimit ||
                        names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length ||
                        !String.Equals(Path.GetFileName(first), names[0], StringComparison.OrdinalIgnoreCase) ||
                        names.Any(n => String.IsNullOrWhiteSpace(n) || n != Path.GetFileName(n) ||
                            n.Equals(DotDeliveryIndex, StringComparison.OrdinalIgnoreCase))) return single;
                    return names.Select(n => WorkLink.Normalize(Path.Combine(directory, n))).ToArray();
                }
                catch (ArgumentException) { return single; }
                catch (InvalidOperationException) { return single; }
                catch (IOException) { return single; }
                catch (UnauthorizedAccessException) { return single; }
            }
            catch (ArgumentException) { return new string[0]; }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
        }

        private void SaveDotDeliveryIndex(string id, string[] links, string[] names)
        {
            if (links.Length < 2) return;
            string index = Path.Combine(Path.GetDirectoryName(new Uri(links[0]).LocalPath), DotDeliveryIndex);
            string body = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(names);
            if (File.Exists(index))
            {
                if (File.ReadAllText(index, Encoding.UTF8) != body)
                    throw new InvalidDataException("此原帖已有不同的 Dot 附件清单。");
                return;
            }
            string tmp = index + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(body);
                    output.Write(bytes, 0, bytes.Length);
                    output.Flush(true);
                }
                File.Move(tmp, index);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        internal RequestItem FinishDotTask(string workId, string id, string token, string body, string path)
        {
            return FinishDotTaskFiles(workId, id, token, body, path == null ? new string[0] : new[] { path });
        }

        internal RequestItem FinishDotTaskFiles(string workId, string id, string token, string body, string[] paths)
        {
            if (paths == null || paths.Length > DotDeliveryFileLimit)
                throw new InvalidDataException("Dot 每条回帖最多交付 20 个文件。");
            if (String.IsNullOrWhiteSpace(body) || body.Length > ReplyMarkdown.BodyLimit) throw new InvalidDataException("请输入有效的 Dot 执行结果。");
            string claimId = DotClaimId(id, token);
            return WithDotTaskLock(id, () => {
                var task = DotTask(workId, id);
                if (task.State == "已取消" || !requests.Events().Any(r => r.WorkId == id && r.EventId == claimId))
                    throw new InvalidDataException("Dot 交付须持有此工作的有效领取凭证。");
                if (paths.Length == 0 && !IsDirectDotTask(task))
                    throw new InvalidDataException("此执行事项需要交付文件。");
                if (IsReplySummaryTask(task))
                {
                    if (paths.Length != 1) throw new InvalidDataException("Dot 摘要只接收一个摘要文档。");
                    return FinishReplySummary(task, paths[0]);
                }
                if (paths.Length > 1 && !Regex.IsMatch(id, @"\Awork-[a-f0-9]{32}\z"))
                    throw new InvalidDataException("多附件需要同一条工作台原请求。");
                string[] names = paths.Select(path => {
                    var source = new Uri(WorkLink.Normalize(path));
                    if (!source.IsFile || new DriveInfo(Path.GetPathRoot(source.LocalPath)).DriveType == DriveType.Network ||
                        !File.Exists(source.LocalPath) || new FileInfo(source.LocalPath).Length == 0)
                        throw new InvalidDataException("Dot 交付文件必须是非空本机文档。");
                    return Path.GetFileName(source.LocalPath);
                }).ToArray();
                if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length ||
                    names.Any(n => n.Equals(DotDeliveryIndex, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("同一回帖的附件名称不得重复或占用保留名称。");
                string eventId = "result-" + id;
                var prior = ReadFeedback(workId).SingleOrDefault(e => e.EventId == eventId);
                if (prior != null && (ReplyMarkdown.FullEventText(work.DirectoryPath, prior) != body ||
                    !(prior.Link == null ? new string[0] :
                      prior.Next != null && Regex.IsMatch(prior.Next, @"\Awork-[a-f0-9]{32}\z") ?
                        DotDeliveryLinks(work.DirectoryPath, prior).Select(x => Path.GetFileName(new Uri(x).LocalPath)).ToArray() :
                        new[] { Path.GetFileName(new Uri(prior.Link).LocalPath) })
                    .SequenceEqual(names, StringComparer.OrdinalIgnoreCase)))
                    throw new InvalidDataException("同一 Dot 回执已记录不同结果。");
                string[] links = paths.Select(path => ArchiveDotFile(id, path)).ToArray();
                SaveDotDeliveryIndex(id, links, names);
                string link = links.FirstOrDefault();
                if (prior == null)
                {
                    var entry = new WorkEvent { EventId = eventId, WorkId = workId, Project = DotDestination,
                        RecordedAt = WorkStore.Now.ToString("o"), Title = "Dot 执行结果", Status = "反馈", Next = id,
                        Source = "Dot 领取交付", Link = link, Note = ReplyMarkdown.CardText(body), Milestones = new List<string>() };
                    var validate = FeedbackValidator(true);
                    feedback.ImportEvent(entry, e => {
                        validate(e);
                        ReplyMarkdown.ArchiveEvent(work.DirectoryPath, e, DotDestination, body);
                    });
                }
                // The durable feedback above is the commit point; replay also repairs interrupted status writes.
                if (task.State == "处理中") task = UpdateCore(id, "待验收", "Dot 已回复");
                if (task.State == "待验收") task = UpdateCore(id, "完成",
                    link == null ? "Dot 回复已关联原问题" : "已归档 Dot 交付文件并关联原问题");
                return task;
            });
        }
    }
}
