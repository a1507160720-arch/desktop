using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DailyWorkDesk
{
    internal sealed partial class ConversationWorker
    {
        internal const string DeepSeekQueue = "DeepSeek 直投：等待日常 Chrome 绑定原页";
        private const string DeepSeekStage = "DeepSeek 直投：";
        private const string DeepSeekDelivered = "DeepSeek 原页已收到 ";
        private const string DeepSeekClickPending = DeepSeekStage + "已点击，待原页确认送达";
        private const string DeepSeekClickRecheck = DeepSeekStage + "已点击，正在有界只读复查原页配对";
        private const string DeepSeekClickTimedOut = DeepSeekStage + "已点击但原页未确认送达；保留原单，不自动重发";
        private const string DeepSeekClickUnknown = DeepSeekStage + "点击结果未知，仅核对原页，不自动重发";
        private const string DeepSeekUnknownTimedOut = DeepSeekStage + "未能确认是否发出；保留原单，不自动重发";
        private const string DeepSeekUnknownDisconnected = DeepSeekStage + "连接中断，未能确认是否发出；保留原单，不自动重发";

        private static bool IsDeepSeekUnknownReceipt(RequestItem item)
        {
            return item.Receipt == DeepSeekClickUnknown || item.Receipt == DeepSeekUnknownTimedOut ||
                item.Receipt == DeepSeekUnknownDisconnected || item.Receipt == DeepSeekStage + "已登记尝试，仅核对回执";
        }

        internal static bool CanRetryBeforeDeepSeekClick(string code)
        {
            switch (code)
            {
                case "DWD_NOT_CLICKED":
                case "DWD_COMPOSER_UNAVAILABLE":
                case "DWD_SEND_UNAVAILABLE":
                case "DWD_UPLOAD_UNCONFIRMED":
                case "DWD_UPLOAD_FAILED":
                case "DWD_UPLOAD_DEADLINE":
                    return true;
                default: return false;
            }
        }

        private static FileInfo[] DeepSeekRetryEvidence(string marker)
        {
            var parent = new DirectoryInfo(Path.GetDirectoryName(marker));
            return parent.Exists ? parent.GetFiles(Path.GetFileName(marker) + ".no-click.*")
                .OrderByDescending(file => file.LastWriteTimeUtc).ToArray() : new FileInfo[0];
        }

        private static bool HasConfirmedDeepSeekClick(RequestItem item)
        {
            return item.Receipt == DeepSeekClickPending || item.Receipt == DeepSeekClickRecheck || item.Receipt == DeepSeekClickTimedOut ||
                (item.State == "已转交" && (item.Receipt ?? "").StartsWith(DeepSeekDelivered, StringComparison.Ordinal));
        }

        private static bool CanObserveDeepSeekReceipt(RequestItem item)
        {
            DateTimeOffset last;
            // An already-clicked ticket is reconciled read-only for a bounded window.
            // This must outlast a release switch; it can never start a second send.
            return item.Destination == "DeepSeek" && item.State == "受阻" &&
                (item.Receipt == DeepSeekClickTimedOut || IsDeepSeekUnknownReceipt(item)) &&
                DateTimeOffset.TryParse(item.UpdatedAt, out last) &&
                DateTimeOffset.UtcNow - last < (item.Receipt == DeepSeekClickTimedOut ? TimeSpan.FromHours(24) : TimeSpan.FromMinutes(10));
        }

        private sealed class DeepSeekAttachRequest
        {
            public DeepSeekAttachRequest() { }
            public string WorkId { get; set; }
            public string Target { get; set; }
            public string Nonce { get; set; }
            public DateTime ExpiresUtc { get; set; }
        }

        private string DeepSeekAttachFolder
        {
            get { return Path.Combine(work.DirectoryPath, "deepseek-tab-attach"); }
        }

        private static bool IsDeepSeekWorkKey(string workId)
        {
            return !String.IsNullOrWhiteSpace(workId) &&
                System.Text.RegularExpressions.Regex.IsMatch(workId, @"\A[A-Za-z0-9_-]{1,60}\z");
        }

        private DeepSeekAttachRequest ReadDeepSeekAttach(string workId)
        {
            if (!IsDeepSeekWorkKey(workId)) return null;
            string path = Path.Combine(DeepSeekAttachFolder, workId + ".json");
            if (!File.Exists(path)) return null;
            var ticket = json.Deserialize<DeepSeekAttachRequest>(File.ReadAllText(path, Encoding.UTF8));
            var now = DateTime.UtcNow;
            Guid nonce;
            return ticket != null && ticket.WorkId == workId && Guid.TryParseExact(ticket.Nonce, "N", out nonce) &&
                ticket.ExpiresUtc.ToUniversalTime() > now && ticket.ExpiresUtc.ToUniversalTime() <= now.AddMinutes(2)
                ? ticket : null;
        }

        private static string DeepSeekOpenLock(string workId)
        {
            using (var hash = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes("deepseek-open:" + workId)), 0, 16)
                    .Replace("-", "").ToLowerInvariant();
        }

        internal string RequestDeepSeekTabAttach(string workId, string target)
        {
            if (work.IsDemo || !IsDeepSeekWorkKey(workId)) throw new InvalidDataException("找不到 DeepSeek 工作绑定。");
            AuthorizeDeepSeekSession(workId, target, "-", "probe");
            var ticket = new DeepSeekAttachRequest { WorkId = workId, Target = target,
                Nonce = Guid.NewGuid().ToString("N"), ExpiresUtc = DateTime.UtcNow.AddSeconds(95) };
            Directory.CreateDirectory(DeepSeekAttachFolder);
            var path = Path.Combine(DeepSeekAttachFolder, workId + ".json");
            var pending = Path.Combine(DeepSeekAttachFolder, ticket.Nonce + ".tmp");
            Coordination.WithTicketLock("work-" + DeepSeekOpenLock(workId), () => {
                File.WriteAllText(pending, json.Serialize(ticket), Encoding.UTF8);
                if (File.Exists(path)) File.Replace(pending, path, null);
                else File.Move(pending, path);
                return true;
            });
            return ticket.Nonce;
        }

        private void PollDeepSeekTabAttach(CancellationToken stop)
        {
            if (!Directory.Exists(DeepSeekAttachFolder)) return;
            foreach (var path in Directory.GetFiles(DeepSeekAttachFolder, "*.json"))
            {
                if (stop.IsCancellationRequested) return;
                string id = Path.GetFileNameWithoutExtension(path);
                TryCollect(() => {
                    var ticket = ReadDeepSeekAttach(id);
                    if (ticket == null) return;
                    var status = Path.Combine(DeepSeekAttachFolder, ticket.Nonce + ".status");
                    if (File.Exists(status)) return;
                    AuthorizeDeepSeekSession(id, ticket.Target, ticket.Nonce, "attach");
                    var cfg = BrowserConfig("Gemini");
                    // The broker uses Gemini's configured identity; DeepSeek still attaches only to daily Chrome.
                    var profile = BrowserProfile("Gemini");
                    if (!Directory.Exists(profile)) return;
                    var reader = GetBrowserReader(cfg, profile, deepSeekSession: true);
                    reader.StandardInput.WriteLine(json.Serialize(new { target = ticket.Target, workId = id,
                        deepSeekDirect = new { attempt = ticket.Nonce, attach = true } }));
                    reader.StandardInput.Flush();
                    var read = reader.StandardOutput.ReadLineAsync();
                    if (!read.Wait(TimeSpan.FromSeconds(30)) || String.IsNullOrWhiteSpace(read.Result))
                    {
                        StopBrowserReader();
                        return;
                    }
                    var response = json.Deserialize<DeepSeekObservation>(read.Result);
                    if (response == null || response.Thread != ticket.Target) return;
                    if (response.Code == "已确认日常 Chrome 进程未运行")
                    {
                        var starting = Path.Combine(DeepSeekAttachFolder, ticket.Nonce + ".launch");
                        if (!File.Exists(starting))
                        {
                            StartDailyChrome(); // Same bounded launch as Gemini, without navigating an unmanaged tab.
                            File.WriteAllText(starting, "", Encoding.UTF8);
                        }
                        return;
                    }
                    if (response.Code != "extension-connecting")
                        File.WriteAllText(status, response.Code ?? "connection-unverified", Encoding.UTF8);
                });
            }
        }

        internal string ReadDeepSeekTabAttachStatus(string workId, string target, string nonce)
        {
            AuthorizeDeepSeekSession(workId, target, nonce, "attach");
            var path = Path.Combine(DeepSeekAttachFolder, nonce + ".status");
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8).Trim() : "extension-connecting";
        }

        private sealed class DeepSeekObservation
        {
            public DeepSeekObservation() { }
            public string Thread { get; set; }
            public string Code { get; set; }
            public string Detail { get; set; }
            public string[] UserIds { get; set; }
            public ConversationSource History { get; set; }
            public long HistoryCursor { get; set; }
            public string HistoryCursorKind { get; set; }
            public bool HistoryBaselineSafe { get; set; }
            public string HistoryBinding { get; set; }
            public string Question { get; set; }
            public string AnswerId { get; set; }
            public string Answer { get; set; }
        }

        private static bool IsDirectDeepSeek(RequestItem item)
        {
            return item.Destination == "DeepSeek" &&
                ((item.State == "处理中" && (item.Receipt ?? "").StartsWith(DeepSeekStage, StringComparison.Ordinal)) ||
                 (item.State == "已转交" && (item.Receipt ?? "").StartsWith(DeepSeekDelivered, StringComparison.Ordinal)));
        }

        internal static bool IsExpiredUnstartedDeepSeek(RequestItem item, bool hasAttempt)
        {
            return !hasAttempt && item != null && item.State == "处理中" &&
                IsDirectDeepSeek(item) && WebRelay.DirectDeadlinePassed(item);
        }

        private string DeepSeekAttemptMarker(string requestId)
        {
            return DeepSeekAttemptMarker(work.DirectoryPath,requestId);
        }

        internal static string DeepSeekAttemptMarker(string directory, string requestId)
        {
            return Path.Combine(directory, "deepseek-direct-attempts", requestId + ".json");
        }

        private bool ExpireUnstartedDeepSeek(DispatchQueue queue, RequestItem snapshot)
        {
            if (!IsExpiredUnstartedDeepSeek(snapshot, File.Exists(DeepSeekAttemptMarker(snapshot.Id)))) return false;
            return Coordination.WithTicketLock(snapshot.Id, () => {
                var current = queue.Read().FirstOrDefault(x => x.Id == snapshot.Id);
                if (!IsExpiredUnstartedDeepSeek(current, File.Exists(DeepSeekAttemptMarker(snapshot.Id)))) return false;
                queue.Update(current.Id, "已取消", DeepSeekStage + "投递已过期，未发送；保留原请求");
                RecordDeepSeekStage(current, "prepare", new DeepSeekObservation { Code = "expired-without-attempt" });
                return true;
            });
        }

        private void PollDeepSeekDirect(CancellationToken stop)
        {
            var queue = new DispatchQueue(work);
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    TryCollect(() => PollDeepSeekTabAttach(stop));
                    TryCollect(() => {
                        var rows = queue.Read();
                        var direct = rows.Where(IsDirectDeepSeek).Where(x => !ExpireUnstartedDeepSeek(queue, x)).OrderBy(x => x.CreatedAt)
                            .ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
                        var receiptOnly = rows.Where(CanObserveDeepSeekReceipt)
                            .OrderByDescending(x => x.CreatedAt).GroupBy(x => x.Target).Select(group => group.First());
                        // Confirm already-clicked delivery before advancing the send cursor.
                        // Once delivery is known, a stalled reply must not freeze subsequent sends.
                        var nextSend = direct.Where(x => x.State == "处理中").GroupBy(x => x.Target).Select(group => group.First());
                        var replies = direct.Where(x => x.State == "已转交").GroupBy(x => x.Target)
                            .SelectMany(group => group.Take(8));
                        foreach (var row in receiptOnly.Concat(replies).Concat(nextSend))
                        {
                            if (stop.IsCancellationRequested) break;
                            TryCollect(() => ProcessDeepSeekDirect(queue, row));
                        }
                    });
                    stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(4));
                }
            }
            finally { StopBrowserReader(); }
        }


        // Read-only receipt recovery from the already verified, bound history. A cached
        // answer alone is not proof: require the original click, exact preceding pair
        // fingerprint, the immediately following native pair, and a unique ticket.
        internal static string DeepSeekCachedReceipt(RequestItem item, string[] baseline,
            DateTime attemptUtc, ConversationSource source, out string answer)
        {
            answer = null;
            if (item == null || !HasConfirmedDeepSeekClick(item) || source == null || source.Thread != item.Target ||
                String.IsNullOrWhiteSpace(item.Body) || (item.Attachments != null && item.Attachments.Count != 0) ||
                baseline == null || baseline.Length != 1 || source.Messages == null) return null;
            var anchor = System.Text.RegularExpressions.Regex.Match(baseline[0] ?? "",
                @"\ADeepSeekTail:([1-9][0-9]{0,11}):([1-9][0-9]{0,11}):([a-f0-9]{64})\z");
            if (!anchor.Success || anchor.Groups[1].Value != anchor.Groups[2].Value) return null;
            long edge = Int64.Parse(anchor.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            string next = (edge + 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string nextQuestion = (edge + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var prior = DeepSeekCachedRow(source, item.Target, "DeepSeek:DeepSeekPageRow:" + anchor.Groups[1].Value, "DeepSeek");
            var reply = DeepSeekCachedRow(source, item.Target, "DeepSeek:DeepSeekPageRow:" + next, "DeepSeek");
            if (prior == null || reply == null || String.IsNullOrEmpty(prior.QuestionId) || String.IsNullOrEmpty(reply.QuestionId)) return null;
            var priorPrompt = source.Messages.SingleOrDefault(x => x != null && x.Id == prior.QuestionId);
            var prompt = source.Messages.SingleOrDefault(x => x != null && x.Id == reply.QuestionId);
            if (priorPrompt == null || prompt == null || priorPrompt.Author != "用户" || prompt.Author != "用户" ||
                !priorPrompt.ObservedOnly || !prompt.ObservedOnly || priorPrompt.Thread != item.Target || prompt.Thread != item.Target ||
                (prompt.AttachmentNames ?? new string[0]).Length != 0 || prompt.ImageCount != 0) return null;
            string alias = "DeepSeekTurnPrompt:" + next;
            string permanent = "DeepSeekPageRow:" + nextQuestion;
            if (prompt.Id != SharedConversation.NativeId("DeepSeek", item.Target, "用户:" + alias) &&
                prompt.Id != SharedConversation.NativeId("DeepSeek", item.Target, "用户:" + permanent)) return null;
            DateTimeOffset pAt, aAt, priorAt;
            if (!DateTimeOffset.TryParse(prompt.RecordedAt, out pAt) || !DateTimeOffset.TryParse(reply.RecordedAt, out aAt) ||
                !DateTimeOffset.TryParse(prior.RecordedAt, out priorAt) || priorAt.UtcDateTime > attemptUtc ||
                pAt.UtcDateTime < attemptUtc || aAt < pAt ||
                DeepSeekReceiptText(prompt.Text) != DeepSeekReceiptText(item.Body)) return null;
            string priorBody = String.IsNullOrWhiteSpace(prior.Markdown) ? prior.Text : prior.Markdown;
            string body = String.IsNullOrWhiteSpace(reply.Markdown) ? reply.Text : reply.Markdown;
            if (String.IsNullOrWhiteSpace(priorBody) || String.IsNullOrWhiteSpace(body)) return null;
            string material = "[" + DeepSeekReceiptJson(priorPrompt.Text ?? "") + ", [" +
                String.Join(", ", (priorPrompt.AttachmentNames ?? new string[0]).Select(DeepSeekReceiptJson)) + "], " +
                DeepSeekReceiptJson(priorBody.Trim()) + "]";
            using (var sha = System.Security.Cryptography.SHA256.Create())
                if (BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(material))).Replace("-", "").ToLowerInvariant() != anchor.Groups[3].Value)
                    return null;
            string native = prompt.Id == SharedConversation.NativeId("DeepSeek", item.Target, "用户:" + alias) ? alias : permanent;
            if (item.State == "已转交" && item.Receipt != DeepSeekDelivered + native && item.Receipt != DeepSeekDelivered + alias)
                return null;
            answer = body;
            return item.State == "已转交" ? item.Receipt.Substring(DeepSeekDelivered.Length) : native;
        }

        private static ConversationMessage DeepSeekCachedRow(ConversationSource source, string target, string native, string author)
        {
            string id = SharedConversation.NativeId("DeepSeek", target, native);
            return source.Messages.SingleOrDefault(m => m != null && m.Id == id && m.ObservedOnly &&
                m.Thread == target && m.Author == author);
        }

        private static string DeepSeekReceiptText(string value)
        {
            return (value ?? "").Replace("\r\n", "\n").Replace("\r", "\n").Trim();
        }

        private static string DeepSeekReceiptJson(string value)
        {
            // Match the origin of the saved fingerprint: Python json.dumps(ensure_ascii=False).
            var builder = new StringBuilder("\"");
            foreach (char c in value ?? "")
                switch (c)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\f': builder.Append("\\f"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        if (c < 32) builder.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                        else builder.Append(c);
                        break;
                }
            return builder.Append('"').ToString();
        }

        private bool TryFinishDeepSeekFromBoundHistory(DispatchQueue queue, RequestItem item)
        {
            if (!HasConfirmedDeepSeekClick(item) || (item.Attachments != null && item.Attachments.Count != 0)) return false;
            string marker = DeepSeekAttemptMarker(item.Id);
            if (!File.Exists(marker)) return false;
            var baseline = json.Deserialize<string[]>(File.ReadAllText(marker, Encoding.UTF8));
            string body, native = DeepSeekCachedReceipt(item, baseline, File.GetCreationTimeUtc(marker),
                chat.SourceForTarget(item.WorkId,"DeepSeek",item.Target), out body);
            if (native == null) return false;
            var posts = new WorkGroupLedger(work.DirectoryPath).Read(item.WorkId, null);
            if (posts.Count(p => p.Deliveries != null && p.Deliveries.Any(d => d.Member == "DeepSeek" &&
                d.Ticket == item.Id && d.Target == item.Target) && DeepSeekReceiptText(p.Body) == DeepSeekReceiptText(item.Body)) != 1)
                return false;
            foreach (var rival in queue.Read().Where(r => r.Id != item.Id && r.WorkId == item.WorkId &&
                r.Target == item.Target && r.Destination == "DeepSeek" &&
                DeepSeekReceiptText(r.Body) == DeepSeekReceiptText(item.Body)))
            {
                string rivalMarker = DeepSeekAttemptMarker(rival.Id);
                if (File.Exists(rivalMarker))
                {
                    var value = json.Deserialize<string[]>(File.ReadAllText(rivalMarker, Encoding.UTF8));
                    if (value != null && value.SequenceEqual(baseline, StringComparer.Ordinal)) return false;
                }
            }
            if (!chat.CurrentRequestTarget(item,true)) return false;
            if (item.State != "已转交") queue.Update(item.Id, "已转交", DeepSeekDelivered + native);
            new WebRelay(work, queue, coordination, "DeepSeek").FinishVerifiedDeepSeek(
                item.Id, body, item.Target, DeepSeekDelivered + native);
            RecordDeepSeekStage(item, "writeback", new DeepSeekObservation { Code = "saved-from-verified-history" });
            return true;
        }

        private void ProcessDeepSeekDirect(DispatchQueue queue, RequestItem original)
        {
            Coordination.WithTicketLock(original.Id, () => {
                var item = queue.Read().FirstOrDefault(x => x.Id == original.Id);
                if (item == null || (!IsDirectDeepSeek(item) && !CanObserveDeepSeekReceipt(item))) return false;
                if (!chat.CurrentRequestTarget(item) ||
                    Coordination.NormalizeWebUrl("DeepSeek", item.Target) != item.Target)
                {
                    queue.Update(item.Id, "受阻", "DeepSeek 原对话绑定已变更，暂停并保留原请求。");
                    return false;
                }
                if (TryFinishDeepSeekFromBoundHistory(queue, item)) return true;
                string cfg = BrowserConfig("Gemini"); // Existing daily-Chrome connector configuration only.
                string profile = BrowserProfile("Gemini");
                if (!File.Exists(cfg) || !Directory.Exists(profile) || !Directory.Exists(DailyChromeProfile()))
                {
                    SetDeepSeekWait(queue, item, "日常 Chrome 连接配置不可用");
                    return false;
                }
                string directory = Path.Combine(work.DirectoryPath, "deepseek-direct-attempts");
                string marker = DeepSeekAttemptMarker(item.Id);
                bool hasMarker = File.Exists(marker);
                var settings = ModelSettings.Read(work.DirectoryPath);
                var retries = DeepSeekRetryEvidence(marker);
                if (!hasMarker && retries.Length > 0)
                {
                    if (!settings.AutoReconnectDeepSeek || retries.Length > settings.DeepSeekRecoveryLimit)
                    {
                        queue.Update(item.Id, "受阻", DeepSeekStage + "确认未点击；自动重试已关闭或达到上限");
                        RecordDeepSeekStage(item, "retry", new DeepSeekObservation { Code = "retry-stopped" });
                        return false;
                    }
                    if (DateTime.UtcNow - retries[0].LastWriteTimeUtc < TimeSpan.FromMinutes(settings.DeepSeekRecoveryInterval))
                        return false;
                    if (WebRelay.DirectDeadlinePassed(item))
                    {
                        queue.Update(item.Id, "已取消", DeepSeekStage + "确认未点击；已到投递期限");
                        RecordDeepSeekStage(item, "retry", new DeepSeekObservation { Code = "retry-expired" });
                        return false;
                    }
                }
                string[] baseline = hasMarker ? json.Deserialize<string[]>(File.ReadAllText(marker, Encoding.UTF8)) : null;
                if ((hasMarker || CanObserveDeepSeekReceipt(item)) && baseline == null) return false;
                string native = item.State == "已转交" ? item.Receipt.Substring(DeepSeekDelivered.Length) : null;
                var observed = DeepSeekBrowser(cfg, profile, item, baseline, native, false);
                RecordDeepSeekStage(item, native != null ? "reply" : baseline != null ? "delivery" : "prepare", observed);
                if (observed == null || observed.Thread != item.Target)
                {
                    bool clicked = baseline != null && HasConfirmedDeepSeekClick(item);
                    bool recheckWindow = clicked &&
                        DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < TimeSpan.FromMinutes(8);
                    if (baseline != null && native == null && item.State == "处理中" &&
                        DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) >= TimeSpan.FromMinutes(2) && !recheckWindow)
                        queue.Update(item.Id, "受阻", clicked ? DeepSeekClickTimedOut :
                            DeepSeekStage + "连接中断，未能确认是否发出；保留原单，不自动重发");
                    else if (clicked && item.State == "处理中")
                        SetDeepSeekWait(queue, item, DeepSeekClickRecheck.Substring(DeepSeekStage.Length));
                    else if (baseline == null)
                        SetDeepSeekWait(queue, item, "后台连接未核对");
                    return false;
                }
                if (baseline == null)
                {
                    if (native != null || observed.Code != "ready" || observed.UserIds == null)
                    {
                        SetDeepSeekWait(queue, item, DeepSeekWaitLabel(observed.Code));
                        return false;
                    }
                    if (WebRelay.DirectDeadlinePassed(item))
                    {
                        queue.Update(item.Id, "已取消", DeepSeekStage + "投递已过期，未发送；保留原请求");
                        RecordDeepSeekStage(item, "prepare", new DeepSeekObservation { Code = "expired-without-attempt" });
                        return false;
                    }
                    if (!chat.CurrentRequestTarget(item,true)) return false;
                    Directory.CreateDirectory(directory);
                    using (var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                    {
                        var bytes = Encoding.UTF8.GetBytes(json.Serialize(observed.UserIds));
                        file.Write(bytes, 0, bytes.Length);
                        file.Flush(true);
                    }
                    queue.Update(item.Id, "处理中", DeepSeekStage + "已登记尝试，仅核对回执");
                    var sent = DeepSeekBrowser(cfg, profile, item, observed.UserIds, null, true);
                    string code = sent != null && sent.Thread == item.Target ? sent.Code : null;
                    RecordDeepSeekStage(item, "send-attempt", sent);
                    if (CanRetryBeforeDeepSeekClick(code) && settings.AutoReconnectDeepSeek &&
                        retries.Length < settings.DeepSeekRecoveryLimit && !WebRelay.DirectDeadlinePassed(item))
                    {
                        // Retire only an attempt proven not to have clicked. Keep its previous baseline
                        // for diagnostics and count it across restarts. A new attempt rechecks the live
                        // binding, history, idle composer and attachments before it can click.
                        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow);
                        File.Move(marker, marker + ".no-click." + (retries.Length + 1));
                        SetDeepSeekWait(queue, item, "确认未点击，等待日常 Chrome 恢复后重试");
                        RecordDeepSeekStage(item, "retry", new DeepSeekObservation { Code = "retry-scheduled", Detail = code });
                        return false;
                    }
                    switch (code)
                    {
                        case "DWD_NOT_CLICKED":
                        case "DWD_COMPOSER_UNAVAILABLE":
                        case "DWD_SEND_UNAVAILABLE":
                        case "DWD_DRAFT_CHANGED":
                        case "DWD_DRAFT_CLEAR_UNAVAILABLE":
                        case "DWD_BOUNDARY_CHANGED":
                        case "DWD_UPLOAD_UNAVAILABLE":
                        case "DWD_UPLOAD_UNCONFIRMED":
                        case "DWD_UPLOAD_FAILED":
                        case "DWD_UPLOAD_DEADLINE":
                            queue.Update(item.Id, "受阻", DeepSeekStage + "未点击发送（" + code + "）；保留页面现场，不自动重发");
                            break;
                        case "DWD_CLICKED":
                        case "DWD_EARLIER_CLICK":
                            SetDeepSeekWait(queue, item, "已点击，待原页确认送达");
                            break;
                        default:
                            SetDeepSeekWait(queue, item, "点击结果未知，仅核对原页，不自动重发");
                            break;
                    }
                    return false;
                }
                if (native == null && observed.Code != "reply-verified-pending" &&
                    !String.IsNullOrWhiteSpace(observed.Question))
                {
                    native = observed.Question;
                    item = queue.Update(item.Id, "已转交", DeepSeekDelivered + native);
                }
                if (native != null && observed.Question == native && !String.IsNullOrWhiteSpace(observed.AnswerId) &&
                    !String.IsNullOrWhiteSpace(observed.Answer))
                {
                    try
                    {
                        new WebRelay(work, queue, coordination, "DeepSeek").FinishVerifiedDeepSeek(
                            item.Id, observed.Answer, item.Target, DeepSeekDelivered + native);
                        RecordDeepSeekStage(item, "writeback", new DeepSeekObservation { Code = "saved" });
                    }
                    catch (Exception error)
                    {
                        RecordDeepSeekStage(item, "writeback", new DeepSeekObservation { Code = error.GetType().Name });
                        throw;
                    }
                    return true;
                }
                if (native == null && item.State == "处理中")
                {
                    bool clicked = HasConfirmedDeepSeekClick(item);
                    TimeSpan age = DateTime.UtcNow - File.GetLastWriteTimeUtc(marker);
                    if (age >= TimeSpan.FromMinutes(2) &&
                        !(clicked && age < TimeSpan.FromMinutes(8)))
                        queue.Update(item.Id, "受阻", clicked ? DeepSeekClickTimedOut :
                            DeepSeekStage + "未能确认是否发出；保留原单，不自动重发");
                    else if (clicked)
                        SetDeepSeekWait(queue, item, DeepSeekClickRecheck.Substring(DeepSeekStage.Length));
                }
                return false;
            });
        }

        // Read-only provider port for the shared Web Reply Observer.
        // Only an exact, exclusive and collectable binding can enter the observer.
        private string BoundDeepSeekHistoryTarget(string workId)
        {
            if (!IsDeepSeekWorkKey(workId) || work.IsDemo) return null;
            var contact = chat.Binding(workId).Contacts.SingleOrDefault(c => c.Agent == "DeepSeek");
            if (contact == null || !contact.Dedicated || !chat.CanCollect(workId, contact) ||
                String.IsNullOrWhiteSpace(contact.Target) ||
                contact.Target != Coordination.NormalizeWebUrl("DeepSeek", contact.Target)) return null;
            return contact.Target;
        }

        private bool DeepSeekHistoryBound(string workId,string target)
        {
            return target != null && !work.IsDemo && IsDeepSeekWorkKey(workId) && chat.BoundTo(workId,"DeepSeek",target);
        }

        // Immutable, binding-scoped cursor: the first verified idle snapshot establishes
        // the start without ingesting it. Duplicate handling remains in SharedConversation.
        private string FilterNewDeepSeekHistory(string workId, string target, DeepSeekObservation observation)
        {
            var history = observation.History;
            string kind = observation.HistoryCursorKind;
            long latest = observation.HistoryCursor;
            if ((kind != "virtual" && kind != "native") || latest <= 0 || latest > 999999999999L)
                return "history-cursor-unverified";
            string key = DeepSeekOpenLock(workId + "|" + target + "|web-history-v1");
            string folder = Path.Combine(work.DirectoryPath, "deepseek-history-start");
            string file = Path.Combine(folder, key + ".cursor");
            string status = null;
            Coordination.WithTicketLock("work-" + key, () => {
                if (!DeepSeekHistoryBound(workId,target))
                {
                    status = "history-binding-mismatch";
                    return false;
                }
                if (!File.Exists(file))
                {
                    if (!observation.HistoryBaselineSafe) { status = "history-start-waiting"; return false; }
                    Directory.CreateDirectory(folder);
                    var staging = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
                    File.WriteAllText(staging, kind + ":" + latest.ToString(System.Globalization.CultureInfo.InvariantCulture), Encoding.UTF8);
                    File.Move(staging, file);
                    status = "history-start-ready";
                    return true;
                }
                string[] parts = File.ReadAllText(file, Encoding.UTF8).Split(':');
                long cursor;
                if (parts.Length != 2 || parts[0] != kind || !Int64.TryParse(parts[1],
                    System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out cursor) ||
                    cursor <= 0 || cursor > 999999999999L)
                {
                    status = "history-cursor-unverified";
                    return false;
                }
                var rows = history.Messages ?? new List<ConversationMessage>();
                var users = new HashSet<string>(StringComparer.Ordinal);
                var newer = new List<ConversationMessage>();
                foreach (var row in rows)
                {
                    if (row == null || (row.Author != "用户" && row.Author != "DeepSeek")) continue;
                    string prefix = row.Author + ":" + (kind == "virtual" ? "DeepSeekPageRow:" : "");
                    string id = row.Id ?? "";
                    if (kind == "virtual" && row.Author == "用户" &&
                        id.StartsWith("用户:DeepSeekTurnPrompt:", StringComparison.Ordinal))
                        prefix = "用户:DeepSeekTurnPrompt:";
                    long number;
                    if (!id.StartsWith(prefix, StringComparison.Ordinal) || !Int64.TryParse(id.Substring(prefix.Length),
                        System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number) ||
                        number <= 0 || number > latest)
                    {
                        status = "history-cursor-unverified";
                        return false;
                    }
                    if (number <= cursor) continue;
                    if (row.Author == "用户") { users.Add(id); newer.Add(row); }
                    else if (row.QuestionId != null && users.Contains(row.QuestionId)) newer.Add(row);
                }
                if (newer.Count == 0)
                {
                    status = latest > cursor && observation.Detail == "history-deferred-row-key"
                        ? "history-awaiting-stable-id" : "history-no-new-turns";
                    // DIAG-MARK deepseek-history: distinguish "page read but judged old" from "no page rows".
                    // Records cursor/frontier and the row numbers compared, never message content.
                    ReportDeepSeekDiag(workId, target, "no-new-turns",
                        "kind=" + kind + " cursor=" + cursor + " frontier=" + latest +
                        " rows=" + rows.Count + " detail=" + (observation.Detail ?? "-") +
                        " nums=" + DeepSeekDiagNumbers(rows, kind));
                    return false;
                }
                history.Messages = newer;
                return true;
            });
            return status;
        }

        // A "pending prepare" is an eligible direct send that has not been confirmed
        // clicked yet and has not expired. While one exists, the history observer yields
        // so the single browser lane serves the prepare first. Gemini is untouched.
        private bool HasPendingDeepSeekPrepare()
        {
            try
            {
                foreach (var item in new DispatchQueue(work).Read())
                {
                    if (item.State == "处理中" && IsDirectDeepSeek(item) &&
                        !HasConfirmedDeepSeekClick(item) && !WebRelay.DirectDeadlinePassed(item))
                        return true;
                }
            }
            catch (Exception error) { Program.LogRuntimeFailure(error); }
            return false;
        }

        private void ReadDeepSeekHistory(string workId, string target)
        {
            if (target == null || !DeepSeekHistoryBound(workId,target)) return;
            // Match Gemini: an eligible and unconfirmed direct send gets the first read of the tab.
            if (new DispatchQueue(work).Read().Any(row => row.WorkId == workId && row.Target == target &&
                row.State == "处理中" && IsDirectDeepSeek(row) && !HasConfirmedDeepSeekClick(row) &&
                !WebRelay.DirectDeadlinePassed(row))) return;
            try
            {
                string cfg = BrowserConfig("Gemini");
                string profile = BrowserProfile("Gemini");
                if (!File.Exists(cfg) || !Directory.Exists(profile) || !Directory.Exists(DailyChromeProfile()))
                {
                    ReportDeepSeekHistory(workId, target, "history-config-unavailable");
                    return;
                }
                var reader = GetBrowserReader(cfg, profile, deepSeekSession: true);
                reader.StandardInput.WriteLine(json.Serialize(new { target, workId,
                    deepSeekDirect = new { attempt = "-", history = true } }));
                reader.StandardInput.Flush();
                var read = reader.StandardOutput.ReadLineAsync();
                if (!read.Wait(TimeSpan.FromSeconds(25)) || String.IsNullOrWhiteSpace(read.Result))
                {
                    StopBrowserReader();
                    ReportDeepSeekHistory(workId, target, "history-reader-no-response");
                    return;
                }
                var observation = json.Deserialize<DeepSeekObservation>(read.Result);
                if (observation == null || observation.Thread != target)
                {
                    ReportDeepSeekHistory(workId, target, "history-binding-mismatch");
                    return;
                }
                if (!DeepSeekHistoryBound(workId,target)) return;
                var snapshot = observation.History;
                // DIAG-MARK deepseek-history: page reader replied; record code before any old/new judgement.
                ReportDeepSeekDiag(workId, target, "observation",
                    "code=" + (observation.Code ?? "-") + " detail=" + (observation.Detail ?? "-") +
                    " cursor=" + observation.HistoryCursor + " cursorKind=" + (observation.HistoryCursorKind ?? "-") +
                    " baselineSafe=" + observation.HistoryBaselineSafe +
                    " msgCount=" + (snapshot == null ? -1 : (snapshot.Messages == null ? 0 : snapshot.Messages.Count)) +
                    " state=" + (snapshot == null ? "-" : (snapshot.State ?? "-")));
                if (observation.Code == "history-observed" && snapshot != null && snapshot.Thread == target &&
                    (snapshot.State == "已同步" || snapshot.State == "生成中"))
                {
                    if(monitorRead)
                    {
                        if(observation.HistoryBaselineSafe && observation.Detail!="history-deferred-row-key")
                            monitorProof=GroupMonitorEvidence.Capture("DeepSeek",snapshot);
                        return;
                    }
                    var checkpointStatus = FilterNewDeepSeekHistory(workId, target, observation);
                    if (checkpointStatus != null) { ReportDeepSeekHistory(workId, target, checkpointStatus, observation.HistoryBinding); return; }
                    chat.Ingest(workId, "DeepSeek", snapshot, verifiedDeepSeekPage: true);
                    ReportDeepSeekHistory(workId, target, observation.Detail == "history-deferred-row-key" ?
                        "history-ingested-partial" : snapshot.State == "生成中" ? "history-generating" : "history-ingested",
                        observation.HistoryBinding);
                }
                else if (observation.Code != "browser-session-busy")
                    ReportDeepSeekHistory(workId, target, observation.Code ?? "history-empty-response", observation.HistoryBinding);
            }
            catch (IOException) { StopBrowserReader(); throw; }
        }

        internal sealed class BoundHistoryStatus
        {
            public string Connection { get; set; }
            public string Control { get; set; }
            public string Collection { get; set; }
            public string CheckedAt { get; set; }
            public string SyncedAt { get; set; }
        }

        private static string DeepSeekHistoryStatusPath(WorkStore store, string workId, string target)
        {
            return Path.Combine(store.DirectoryPath, "deepseek-history-status", DeepSeekOpenLock(workId + "|" + target) + ".json");
        }

        internal static BoundHistoryStatus ReadDeepSeekHistoryStatus(WorkStore store, string workId, string target)
        {
            var path = DeepSeekHistoryStatusPath(store, workId, target);
            try
            {
                return File.Exists(path) ? new System.Web.Script.Serialization.JavaScriptSerializer()
                    .Deserialize<BoundHistoryStatus>(File.ReadAllText(path, Encoding.UTF8)) : null;
            }
            catch (IOException) { return null; }
        }

        private void SaveDeepSeekHistoryStatus(string workId, string target, string code, string binding)
        {
            bool managed = binding == "scope-connected";
            bool pageOnly = binding == "observed-existing-page";
            bool synced = code == "history-ingested" || code == "history-ingested-partial" || code == "history-generating";
            var before = ReadDeepSeekHistoryStatus(work, workId, target);
            var at = WorkStore.Now.ToString("o");
            var value = new BoundHistoryStatus {
                Connection = managed ? "已接管独立组内唯一原页" : pageOnly ? "已读到绑定原页，未核实接管" : DeepSeekWaitLabel(code),
                Control = managed ? "后台读取连接已核实" : "未核实",
                Collection = code == "history-ingested" ? "网页消息已写入对话历史" :
                    code == "history-ingested-partial" ? "已归集可确认回合；其余网页消息待确认" :
                    code == "history-generating" ? "生成中；已归集可确认消息" : DeepSeekWaitLabel(code),
                CheckedAt = at, SyncedAt = synced ? at : before == null ? null : before.SyncedAt
            };
            var path = DeepSeekHistoryStatusPath(work, workId, target);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json.Serialize(value), Encoding.UTF8);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        // DIAG-MARK deepseek-history: separate trace so diagnosis never changes collection state.
        // Only numbers and stage codes are written; no message text, URL or patient data.
        private static string DeepSeekDiagNumbers(System.Collections.Generic.List<ConversationMessage> rows, string kind)
        {
            var numbers = new System.Collections.Generic.List<string>();
            foreach (var row in rows)
            {
                if (row == null || (row.Author != "用户" && row.Author != "DeepSeek")) continue;
                string prefix = row.Author + ":" + (kind == "virtual" ? "DeepSeekPageRow:" : "");
                string id = row.Id ?? "";
                if (kind == "virtual" && row.Author == "用户" &&
                    id.StartsWith("用户:DeepSeekTurnPrompt:", StringComparison.Ordinal))
                    prefix = "用户:DeepSeekTurnPrompt:";
                numbers.Add(id.StartsWith(prefix, StringComparison.Ordinal) ? id.Substring(prefix.Length) : "?");
            }
            return String.Join(",", numbers.ToArray());
        }

        private void ReportDeepSeekDiag(string workId, string target, string point, string detail)
        {
            if (!DeepSeekHistoryBound(workId,target)) return;
            try
            {
                File.AppendAllText(Path.Combine(work.DirectoryPath, "deepseek-history-diag.log"),
                    WorkStore.Now.ToString("o") + " " + workId + " DIAG-MARK " + point + " " + detail + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch (IOException) { /* Diagnostic trace must never block collection. */ }
        }

        private void ReportDeepSeekHistory(string workId, string target, string stage, string binding = null)
        {
            // Browser history observation is separate from send/receipt; trace no URL or content.
            string code = stage.Split(new[] { ' ' }, 2)[0];
            if (!System.Text.RegularExpressions.Regex.IsMatch(code, @"\A[a-z0-9-]{1,80}\z")) code = "history-unknown";
            if (!DeepSeekHistoryBound(workId,target)) return;
            try { SaveDeepSeekHistoryStatus(workId, target, code, binding); }
            catch (IOException) { /* Status display must not block the observer. */ }
            string scope = "history:" + workId;
            string previous;
            if (!lastDeepSeekStages.TryGetValue(scope, out previous) || previous != code)
            {
                File.AppendAllText(Path.Combine(work.DirectoryPath, "deepseek-history-stages.log"),
                    WorkStore.Now.ToString("o") + " " + workId + " " + code + Environment.NewLine, Encoding.UTF8);
                lastDeepSeekStages[scope] = code;
            }
            if (code != "history-ingested" && code != "history-generating" && code != "history-ingested-partial")
                PublishBrowserState(workId, "DeepSeek", target, "网页归集 · " + DeepSeekWaitLabel(stage));
        }

        internal object AuthorizeDeepSeekSession(string workId, string target, string requestId, string mode)
        {
            if (work.IsDemo || (mode != "observe" && mode != "send" && mode != "probe" && mode != "attach" && mode != "history") ||
                String.IsNullOrWhiteSpace(workId) || !System.Text.RegularExpressions.Regex.IsMatch(workId, @"\A[A-Za-z0-9_-]{1,60}\z"))
                throw new InvalidDataException("DeepSeek 控制请求格式不正确。");
            var contact = chat.ContactForTarget(workId,"DeepSeek",target);
            if (contact == null || !chat.CanCollect(workId, contact) || contact.Target != target ||
                target == null || Coordination.NormalizeWebUrl("DeepSeek", target) != target)
                throw new InvalidDataException("DeepSeek 原对话绑定未核对。");
            var bot = chat.BotRoutes.Find(workId,"DeepSeek",target);
            string botScope = bot == null ? null : bot.Key;
            var group = "DailyWorkDesk-DeepSeek-" + (botScope ?? workId);
            if (mode == "attach")
            {
                var ticket = ReadDeepSeekAttach(workId);
                if (ticket == null || ticket.Nonce != requestId || ticket.Target != target)
                    throw new InvalidDataException("没有匹配的深度求索原页接管请求。");
                return new { workId, target, group, botScope, body = "", baseline = (string[])null, send = false, openNonce = requestId };
            }
            if (mode == "history" && requestId == "-" && contact.Dedicated)
                return new { workId, target, group, botScope, body = "", send = false, history = true };
            if (mode == "probe" && requestId == "-")
                return new { workId, target, group, botScope, body = "", baseline = (string[])null, send = false };
            var item = new DispatchQueue(work).Read().FirstOrDefault(row => row.Id == requestId &&
                row.WorkId == workId && row.Target == target &&
                (IsDirectDeepSeek(row) || (mode == "observe" && CanObserveDeepSeekReceipt(row))));
            if (item == null || !chat.CurrentRequestTarget(item))
                throw new InvalidDataException("该原页请求不属于本轮直投。");
            var files = WebRelay.DirectAttachmentManifest(item, new DispatchQueue(work));
            var marker = DeepSeekAttemptMarker(item.Id);
            bool send = mode == "send";
            var baseline = File.Exists(marker) ? json.Deserialize<string[]>(File.ReadAllText(marker, Encoding.UTF8)) : null;
            if (send && (baseline == null || item.State != "处理中" || item.Receipt != DeepSeekStage + "已登记尝试，仅核对回执"))
                throw new InvalidDataException("DeepSeek 发送尝试未获核对。");
            string native = item.State == "已转交" ? item.Receipt.Substring(DeepSeekDelivered.Length) : null;
            if (baseline == null && CanObserveDeepSeekReceipt(item))
                throw new InvalidDataException("回执核对缺少发送前基线。");
            bool canRecover = mode == "observe" && baseline == null && item.State == "处理中" &&
                !WebRelay.DirectDeadlinePassed(item) && ModelSettings.Read(work.DirectoryPath).AutoReconnectDeepSeek;
            return new { workId, target, group, botScope, body = item.Body ?? "", baseline, native, attempt = item.Id, send,
                attachments = files.Select(f => new { f.Name, f.Bytes, Path = send ? f.Path : null }).ToArray(),
                attachmentSettleSeconds = ModelSettings.Read(work.DirectoryPath).AttachmentSettleSeconds,
                canRecover, executable = work.CommandExecutable,
                clickConfirmed = baseline != null && HasConfirmedDeepSeekClick(item),
                receiptLookup = !send && baseline != null && IsDeepSeekUnknownReceipt(item) &&
                    new DispatchQueue(work).Read().Count(r => r.Destination == "DeepSeek" &&
                        r.WorkId == item.WorkId && r.Target == item.Target &&
                        DeepSeekReceiptText(r.Body) == DeepSeekReceiptText(item.Body)) == 1 };
        }

        internal bool RecoverDeepSeekBrowserIfAbsent(string workId, string target, string requestId)
        {
            // The dispatch worker owns the ticket mutex while calling this broker helper.
            // Revalidate only; this operation never navigates or sends.
            var auth = AuthorizeDeepSeekSession(workId, target, requestId, "observe");
            var data = json.Deserialize<System.Collections.Generic.Dictionary<string, object>>(json.Serialize(auth));
            object allowed;
            if (!data.TryGetValue("canRecover", out allowed) || !Object.Equals(allowed, true))
                throw new InvalidDataException("此 DeepSeek 请求不能启动日常 Chrome。");
            return StartDailyChrome();
        }

        internal static string DeepSeekDeliveryStatus(RequestItem recent)
        {
            if (recent.State == "完成") return "回复已挂回原请求";
            if ((recent.Receipt ?? "").StartsWith(DeepSeekDelivered, StringComparison.Ordinal)) return "原页已确认送达";
            return recent.Receipt ?? "暂无投递回执";
        }

        internal static string DeepSeekWaitLabel(string code)
        {
            if (!String.IsNullOrEmpty(code) && code.StartsWith("task-tab-scope-mismatch", StringComparison.Ordinal))
                return "工作台未控制唯一绑定原页，未另开或发送";
            switch (code)
            {
                case "history-start-ready": return "已建立同步起点，只归集之后新增消息";
                case "history-start-waiting": return "等待原页稳定后建立同步起点";
                case "history-awaiting-stable-id": return "检测到新增网页消息，正在核对同一轮问答";
                case "receipt-recheck-pending":
                case "reply-verified-pending": return "已点击，正在有界只读复查原页配对";
                case "scope-connected": return "已核实唯一绑定原页并建立后台连接";
                case "history-no-new-turns": return "已监听，暂无新增消息";
                case "history-cursor-unverified": return "未核对消息顺序，未写入历史";
                case "history-config-unavailable": return "缺少可用的日常 Chrome 连接配置";
                case "history-reader-no-response": return "后台网页读取器未返回结果";
                case "history-binding-mismatch": return "读取结果未匹配当前绑定原页";
                case "extension-token-missing": return "日常 Chrome 扩展未配置授权";
                case "bound-tab-selection-required": return "绑定原页已在工作台组外，请通过工作台的受管原页入口打开";
                case "bound-inventory-unavailable": return "工作台会话只有空白页，暂无法确认原页是否已打开，未另开或发送";
                case "extension-connecting":
                case "task-tab-token-connecting":
                case "task-tab-token-retry-wait": return "等待日常 Chrome 扩展连接";
                case "task-tab-token-connection-unconfirmed": return "日常 Chrome 扩展未确认连接，不自动另开原页";
                case "task-tab-approval-required": return "Chrome 扩展需要重新接管绑定原页";
                case "task-tab-browser-starting": return "已请求启动日常 Chrome，等待接管";
                case "task-tab-browser-unverified": return "日常 Chrome 状态未核实，未打开新页";
                case "task-tab-browser-launch-unconfirmed": return "日常 Chrome 启动未确认";
                case "bound-tab-unprepared": return "工作台会话仍是空白页，未发送";
                case "bound-tab-mismatch": return "日常 Chrome 扩展未持有唯一匹配的 DeepSeek 原页";
                case "composer-not-ready": return "原页输入框不可核对、非空或仍在生成";
                case "deepseek-history-unrecognized": return "原页已接管，DeepSeek 历史消息结构未识别";
                case "deepseek-row-identity-unverified": return "原页已接管，DeepSeek 消息行标识缺失或重复";
                case "history-not-ready": return "原页历史或原生消息编号不可核对";
                case "history-multiple-history-lists": return "原页存在多份可见消息列表，不能自动对应";
                case "history-no-history-list": return "原页消息列表未加载";
                case "history-history-not-rendered": return "原页消息行尚未绘制";
                case "history-invalid-row-key": return "原页消息行编号无效或不连续排序";
                case "history-unknown-row-role": return "原页有无法区分用户或回复的消息行";
                case "history-row-text-not-rendered": return "原页消息行正文尚未绘制";
                case "history-no-user-rows": return "原页尚无可定位的用户消息";
                default: return "日常 Chrome 后台连接未就绪";
            }
        }

        private static void SetDeepSeekWait(DispatchQueue queue, RequestItem item, string reason)
        {
            if (item.State != "处理中") return;
            string value = DeepSeekStage + reason;
            if (item.Receipt != value) queue.Update(item.Id, "处理中", value);
        }

        private readonly System.Collections.Generic.Dictionary<string, string> lastDeepSeekStages =
            new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
        private static string DeepSeekBrowserState(string stage, string code)
        {
            if (stage == "writeback") return code == "saved" ? "已同步" : "原页已回复，等待回显";
            if (code == "question-verified" || code == "reply-verified" || code == "reply-verified-pending") return "原页已确认送达，等待回显";
            if (code == "ready" || code == "scope-connected") return "已接管绑定原页";
            if (code == "expired-without-attempt") return null;
            if (stage == "delivery") return "待核对原页送达 · " + DeepSeekWaitLabel(code);
            if (stage == "reply") return "原页已确认送达 · " + DeepSeekWaitLabel(code);
            return DeepSeekWaitLabel(code);
        }

        private void RecordDeepSeekStage(RequestItem item, string stage, DeepSeekObservation value)
        {
            if (value == null || value.Thread == item.Target ||
                (stage == "writeback" && value.Thread == null))
            {
                var state = DeepSeekBrowserState(stage, value == null ? null : value.Code);
                if (state != null)
                    TryCollect(() => PublishBrowserState(item.WorkId, "DeepSeek", item.Target, state));
            }
            string code = value == null ? "no-reader-response" : value.Thread != null && value.Thread != item.Target
                ? "wrong-bound-page" : (value.Code ?? "empty-code");
            string detail = value == null ? "" : (value.Detail ?? "");
            var token = new System.Text.RegularExpressions.Regex(@"\A[A-Za-z0-9_-]{0,100}\z");
            var separator = code.IndexOf(" · ", StringComparison.Ordinal);
            if (separator > 0) code = code.Substring(0, separator);
            if (!token.IsMatch(code)) code = "provider-status";
            if (!token.IsMatch(detail)) detail = "";
            string entry = item.Id + " " + stage + " " + code + " " + detail;
            string key = item.Id + " " + stage;
            string previous;
            if (lastDeepSeekStages.TryGetValue(key, out previous) && previous == entry) return;
            if (lastDeepSeekStages.Count >= 1024) lastDeepSeekStages.Clear();
            try
            {
                File.AppendAllText(Path.Combine(work.DirectoryPath, "deepseek-direct-stages.log"),
                    DateTimeOffset.Now.ToString("o") + " " + entry + Environment.NewLine, Encoding.UTF8);
                lastDeepSeekStages[key] = entry;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private DeepSeekObservation DeepSeekBrowser(string config, string profile,
            RequestItem item, string[] baseline, string native, bool send)
        {
            try
            {
                var reader = GetBrowserReader(config, profile, deepSeekSession: true);
                reader.StandardInput.WriteLine(json.Serialize(new { target = item.Target, workId = item.WorkId,
                    deepSeekDirect = new { attempt = item.Id, baseline, native, send } }));
                reader.StandardInput.Flush();
                var read = reader.StandardOutput.ReadLineAsync();
                if (!read.Wait(TimeSpan.FromSeconds(send ? 55 : 30)) || String.IsNullOrWhiteSpace(read.Result))
                {
                    StopBrowserReader();
                    return null;
                }
                return json.Deserialize<DeepSeekObservation>(read.Result);
            }
            catch (IOException) { StopBrowserReader(); return null; }
            catch (System.ComponentModel.Win32Exception) { StopBrowserReader(); return null; }
        }
    }
}
