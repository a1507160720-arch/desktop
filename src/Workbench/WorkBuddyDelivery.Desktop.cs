using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal sealed partial class WorkBuddyDelivery
    {
        private const string DesktopOffer = "等待绑定的 Codex 用桌面投递";
        internal const string ContactingCodex = "WorkBuddy 已空闲，正在联系绑定 Codex。";
        internal const string CodexStarted = "Codex 已接到投递通知，等待接手。";
        internal const string CodexOpened = "已提交 Codex 自动引导，等待接手。";
        internal const string CodexOpenFailed = "通知已进入 Codex 队列，但绑定对话未能打开。";
        internal const string CodexUnconfirmed = "Codex 通知回执待核对。";
        internal const string CodexUnavailable = "无法联系绑定 Codex，消息尚未送达 WorkBuddy。";
        private const string DesktopClaimPrefix = "WorkBuddy 桌面领取 ";
        private const string DesignReviewDesktopClaimPrefix = "WorkBuddy 设计复核桌面领取 ";
        private const string DesktopBodyHashPrefix = " · body-sha256=";
        internal const string DesktopVerifiedReceipt = "发送前已核对原对话，等待原生接收回执。";
        private const string NoBaseline = "-";
        private static readonly Regex NativeReceiptPattern = new Regex(Regex.Escape(NativePrefix) +
            @"(?<id>[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})(?:，|\z)");

        private static string CodexNotification(string threadId) { return ContactingCodex + " · " + threadId; }

        internal static string NotifiedCodex(string receipt)
        {
            string prefix = ContactingCodex + " · ";
            Guid thread;
            return receipt != null && receipt.StartsWith(prefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(receipt.Substring(prefix.Length), "D", out thread) ? thread.ToString("D") : null;
        }

        private static bool IsDesktopOffer(RequestItem item)
        {
            return item.State == "待转交" && (item.Receipt == DesktopOffer || NotifiedCodex(item.Receipt) != null ||
                item.Receipt == CodexStarted || item.Receipt == CodexOpened || item.Receipt == CodexOpenFailed ||
                item.Receipt == "已请求打开绑定 Codex，等待接手。" ||
                item.Receipt == CodexUnconfirmed);
        }

        private void OfferDesktop(RequestItem item, WorkEvent owner, string directory)
        {
            var coordination = new Coordination(work);
            var selected = WorkBindings.Describe(coordination.Route(), owner).Contacts.Single(contact => contact.Agent == "Codex");
            var route = coordination.CodexRouteFor(item.WorkId);
            if (!selected.Dedicated || route == null || selected.Target != "codex://threads/" + route.ThreadId ||
                String.IsNullOrWhiteSpace(route.CodexExe) || !File.Exists(route.CodexExe))
            {
                queue.AdvanceWorkBuddy(item, "受阻", "无法唤醒这项工作的绑定 Codex。正文尚未发出。");
                return;
            }
            string notification = CodexNotification(route.ThreadId);
            if (!queue.AdvanceWorkBuddy(item, "待转交", notification)) return;
            var offered = queue.Read().Single(entry => entry.Id == item.Id);
            if (offered.State != "待转交" || offered.Receipt != notification) return;
            string executable = Assembly.GetExecutingAssembly().Location.Replace("'", "''");
            string command = "$result = & '" + executable + "' --workbuddy-desktop-claim " + item.WorkId + " " + item.Id +
                " " + route.ThreadId + " | Out-String; $result.Trim()";
            var authorization = IsDesignReview(item) ? "用户已授权本工作的 WorkBuddy 设计复核。" :
                "用户已明确将一条消息发给本工作的 WorkBuddy。";
            var notice = "每日工作台：" + authorization + "请通过 /computer use（computer-use 技能）代为投递。" +
                "先运行以下本机命令领取这一个编号，领取失败则停止。\n" + command +
                "\n按返回的 Original 原生链接打开已登录 WorkBuddy。核对聊天标题 Title，若返回 AnchorSha256，也要在当前聊天的可见历史核对。" +
                "锚点按可见用户消息第一条非空行的首 100 字符计算 UTF-8 SHA-256，比较十六进制值。锚点和窗口内容仅作定位。" +
                "按领取回执的 Model 和 Permission 核对原生模型与权限。" +
                "按应用现有权限规则操作，窗口被占用、权限不符、正文发送未确认时停止，留给工作台核对。" +
                "保持其他桌面草稿，确认目标编辑器为空后，使用正常文本输入，并重新核对正文、目标和发送按钮。" +
                "点击发送前再运行 " + command.Replace("--workbuddy-desktop-claim", "--workbuddy-desktop-verify") +
                " 核对绑定仍一致。只发送领取结果的 Body 一次，不补发，也不传输其他聊天内容、附件或凭据。" +
                "成功后工作台会从同一原对话读取原生回执。遇工作台以外的任何安全或敏感数据限制，按相应授权处理。";
            string receipt;
            var direct = CodexDirectDelivery.TrySend(route, directory, notice, out receipt);
            string outcome = NotifyDesktop(direct,
                () => Coordination.QueueToCodex(route, directory, notice, out receipt),
                () => {
                    if (!queue.Read().Any(entry => entry.Id == item.Id && IsDesktopOffer(entry))) return;
                    var current = coordination.CodexRouteFor(item.WorkId);
                    if (current == null || current.ThreadId != route.ThreadId)
                        throw new InvalidDataException("绑定的 Codex 已变化。");
                    coordination.GuideQueuedCodex(current, notice, receipt, openThread: true, followWorkId: item.WorkId);
                });
            queue.AdvanceWorkBuddy(offered, outcome == CodexUnavailable ? "受阻" : "待转交", outcome);
        }

        internal static string NotifyDesktop(DirectDeliveryResult direct, Func<bool> enqueue, Action open)
        {
            if (direct == DirectDeliveryResult.Confirmed) return CodexStarted;
            if (direct == DirectDeliveryResult.Unconfirmed) return CodexUnconfirmed;
            try
            {
                if (!enqueue()) return CodexUnavailable;
            }
            catch (IOException) { return CodexUnconfirmed; }
            catch (System.ComponentModel.Win32Exception) { return CodexUnavailable; }
            try { open(); }
            catch (IOException) { return CodexOpenFailed; }
            catch (InvalidDataException) { return CodexOpenFailed; }
            catch (System.ComponentModel.Win32Exception) { return CodexOpenFailed; }
            catch (UnauthorizedAccessException) { return CodexOpenFailed; }
            return CodexOpened;
        }

        internal static string ComposerReceipt(RequestItem request)
        {
            if (request == null) return null;
            switch (request.State)
            {
                case "待转交":
                    if (request.Receipt == DesktopOffer) return "等待绑定 Codex 接手。";
                    if (NotifiedCodex(request.Receipt) != null) return ContactingCodex;
                    return WorkBuddyQueuePolicy.DisplayState(request) == "额度受限" ?
                        "WorkBuddy 额度受限，等待复核。" : "WorkBuddy 等待转交。";
                case "处理中":
                    return request.Delivered ? "WorkBuddy 已收到，等待回复。" : (request.WorkBuddyClaim != null ? "WorkBuddy 已领取，正在处理。" : "Codex 已领取，正在投递。");
                case "待验收":
                case "完成": return "WorkBuddy 已回复。";
                default: return NeedsReview(request) ? "请核对 WorkBuddy 原对话。" :
                    "WorkBuddy " + WorkBuddyQueuePolicy.DisplayState(request) + "。";
            }
        }

        internal static object ClaimDesktop(WorkStore work, string workId, string itemId, string codexThread)
        {
            if (work.IsDemo) throw new InvalidDataException("演示数据未连接 WorkBuddy 桌面。");
            using (var gate = OpenDesktopGate())
            {
                if (!Enter(gate, 10000)) throw new IOException("WorkBuddy 桌面队列正在切换。");
                try { return new WorkBuddyDelivery(work).ClaimDesktop(workId, itemId, codexThread); }
                finally { gate.ReleaseMutex(); }
            }
        }

        private object ClaimDesktop(string workId, string itemId, string codexThread)
        {
            var requests = queue.Read().Where(entry => entry.Destination == WorkBuddyHistory.Provider).ToList();
            var item = requests.SingleOrDefault(entry => entry.Id == itemId && entry.WorkId == workId && IsDesktopOffer(entry) && !GroupMonitor.LegacyDecision(work,entry));
            if (item == null) throw new InvalidDataException("这条 WorkBuddy 桌面投递无法领取，可能已过期或已被领取。");
            if (ExpirePending(item,WorkBuddyRuntimeSettings.Read(work.DirectoryPath)))
                throw new InvalidDataException("这条 WorkBuddy 消息已过期。");
            if (!ReviewDeliveryAllowed(item)) throw new InvalidDataException(DesignReviewPermissionChanged);
            var earlier = requests.Any(entry => entry.State == "处理中" ||
                (entry.Target == item.Target && NeedsReview(entry) && !entry.Delivered));
            if (earlier) throw new InvalidDataException("原对话还有一条正在投递或待核对的消息。");
            var owner = work.Read(WorkStore.Now.Date).Work.SingleOrDefault(candidate => candidate.WorkId == workId);
            if (owner == null) throw new InvalidDataException("关联工作已找不到。");
            WorkBuddySession session;
            var rows = ReadDesktopRows(owner, item, out session);
            if (rows == null || !IsIdle(session.Status)) throw new InvalidDataException("原对话或项目目录尚未对齐，或正在运行。");
            var desktop = WorkBuddySessions.Inspect(item.Target, Path.Combine(home, "workbuddy.db"), desktopProof: true);
            if (desktop == null || !desktop.UniqueTitle || String.IsNullOrWhiteSpace(desktop.Title) ||
                !WorkBuddyHistory.SameFolder(session.Directory, desktop.Directory) || !IsIdle(desktop.Status))
                throw new InvalidDataException("桌面端原对话没有可唯一核验的标题，或正在运行。");

            var recent = rows.LastOrDefault(row => row.Author == "用户");
            Guid original;
            if (recent != null && !Guid.TryParseExact(recent.Id, "D", out original))
                throw new InvalidDataException("无法核对原生消息编号。");
            RequireNotifiedCodex(owner, item, codexThread);
            string body;
            if (!TryBuildOutbound(item, item.Body, out body))
            {
                queue.AdvanceWorkBuddy(item, "受阻", WorkflowTooLong);
                throw new InvalidDataException(WorkflowTooLong);
            }
            var options = WorkBuddyOptions.Read(work.DirectoryPath);
            string claimPrefix = IsDesignReview(item) ? DesignReviewDesktopClaimPrefix : DesktopClaimPrefix;
            string snapshot = claimPrefix + (recent == null ? NoBaseline : recent.Id) + options.Stamp + DesktopBodyHashPrefix + DesktopBodyHash(body);
            if (!queue.AdvanceWorkBuddy(item, "处理中", snapshot))
                throw new InvalidDataException("WorkBuddy 桌面投递状态已改变。");
            return new { Request = item.Id, Original = item.Target, desktop.Title, Body = body, Model = options.ModelLabel,
                Permission = options.PermissionLabel, AnchorSha256 = recent == null ? null : DesktopAnchor(recent.Text) };
        }

        internal static object VerifyDesktop(WorkStore work, string workId, string itemId, string codexThread)
        {
            var delivery = new WorkBuddyDelivery(work);
            var item = delivery.queue.Read().SingleOrDefault(entry => entry.Id == itemId && entry.WorkId == workId && !GroupMonitor.LegacyDecision(work,entry) &&
                entry.Destination == WorkBuddyHistory.Provider && entry.State == "处理中" && DesktopBaseline(entry.Receipt) != null);
            var owner = work.Read(WorkStore.Now.Date).Work.SingleOrDefault(candidate => candidate.WorkId == workId);
            if (work.IsDemo || item == null || owner == null)
                throw new InvalidDataException("WorkBuddy 桌面领取已失效。");
            if (!delivery.ReviewDeliveryAllowed(item))
            {
                if (item.WorkBuddyDesktopVerifiedAt == null)
                    delivery.queue.AdvanceWorkBuddy(item, "受阻", DesignReviewPermissionChanged);
                throw new InvalidDataException(DesignReviewPermissionChanged);
            }
            WorkBuddySession session;
            var rows = delivery.ReadDesktopRows(owner, item, out session);
            var latest = rows == null ? null : rows.LastOrDefault(row => row.Author == "用户");
            DateTimeOffset claimedAt;
            var options = item.WorkBuddyOptions;
            if (rows == null || !IsIdle(session.Status) || !options.MatchesModel(session.Model) ||
                !options.MatchesPermission(session.Permission) ||
                (latest == null ? NoBaseline : latest.Id) != item.WorkBuddyDesktopBaseline ||
                !SharedConversation.TryBeijingTime(item.WorkBuddyDesktopClaimedAt, out claimedAt) ||
                WorkStore.Now - claimedAt >= TimeSpan.FromMinutes(5))
                throw new InvalidDataException("WorkBuddy 原对话、所选模型、权限、空闲状态或历史基线已变化。");
            if (WorkBuddyQueuePolicy.Expired(item,WorkStore.Now,WorkBuddyRuntimeSettings.Read(work.DirectoryPath).QueueMinutes))
                throw new InvalidDataException("WorkBuddy 消息已过期，不能继续发送。");
            delivery.RequireNotifiedCodex(owner, item, codexThread);
            string body;
            if (item.WorkBuddyDesktopBodyHash != null &&
                (!delivery.TryBuildOutbound(item, item.Body, out body) ||
                DesktopBodyHash(body) != item.WorkBuddyDesktopBodyHash))
            {
                if (item.WorkBuddyDesktopVerifiedAt == null)
                    delivery.queue.AdvanceWorkBuddy(item, "受阻", IsDesignReview(item)
                        ? "WorkBuddy 设计摘要在领取后已更新，本次未发出。"
                        : "全局 WorkBuddy 流程在领取后已更新，本次未授权发送。请按新流程重新投递。");
                throw new InvalidDataException("本次领取的正文已失效，请停止发送。");
            }
            if (!delivery.queue.AdvanceWorkBuddy(item, "处理中", DesktopVerifiedReceipt))
                throw new InvalidDataException("这条 WorkBuddy 发送已被核对或状态发生变化。");
            return new { Verified = true, Original = item.Target };
        }

        private void RequireNotifiedCodex(WorkEvent owner, RequestItem item, string codexThread)
        {
            var route = new Coordination(work).Route();
            var contact = WorkBindings.Describe(route, owner).Contacts.Single(row => row.Agent == "Codex");
            if (!contact.Dedicated || !MatchesNotifiedCodex(item, codexThread, contact.Target))
                throw new InvalidDataException("绑定的 Codex 已改变，通知无法领取或发送。");
        }

        internal static bool MatchesNotifiedCodex(RequestItem item, string codexThread, string currentTarget)
        {
            return item.WorkBuddyNotifiedCodex != null && item.WorkBuddyNotifiedCodex == codexThread &&
                currentTarget == "codex://threads/" + codexThread;
        }

        private List<ConversationMessage> ReadDesktopRows(WorkEvent owner, RequestItem item, out WorkBuddySession session)
        {
            string path;
            session = history.OpenDeliverySession(owner, item, out path);
            return session == null ? null : WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(item.Target), session.Directory);
        }

        internal static string DesktopAnchor(string text)
        {
            var line = (text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(value => value.Trim()).FirstOrDefault(value => value.Length != 0);
            if (line == null) return null;
            int length = Math.Min(line.Length, 100);
            if (Char.IsHighSurrogate(line[length - 1])) --length;
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(line.Substring(0, length)))).Replace("-", "");
        }

        internal static string DesktopBodyHash(string body)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(SharedConversation.NormalizedReviewText(body)))).Replace("-", "");
        }

        internal static string DesktopBodyHashFromClaim(string receipt)
        {
            int start = receipt.IndexOf(DesktopBodyHashPrefix, StringComparison.Ordinal);
            if (start < 0) return null;
            string hash = receipt.Substring(start + DesktopBodyHashPrefix.Length);
            return Regex.IsMatch(hash, @"\A[0-9A-F]{64}\z") ? hash : null;
        }

        private void ObserveDesktop(RequestItem item, WorkBuddySession session, string path)
        {
            if (session == null)
            {
                queue.AdvanceWorkBuddy(item, "受阻", UnknownPrefix + "，工作绑定已变化。");
                return;
            }
            var rows = WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(item.Target), session.Directory);
            var native = item.WorkBuddyNativeQuestionId == null ? DesktopQuestion(item, rows) :
                rows == null ? null : rows.FirstOrDefault(row => row.Author == "用户" && row.Id == item.WorkBuddyNativeQuestionId);
            if (native != null)
            {
                string received = NativePrefix + native.Id;
                var options = item.WorkBuddyOptions;
                bool correctModel = HasModelReply(rows, native.Id, options);
                if (session.Status == "completed" && options.MatchesModel(session.Model) &&
                    options.MatchesPermission(session.Permission) && correctModel)
                {
                    queue.AdvanceWorkBuddy(item, "待验收", received + "，" + options.ModelLabel + " 回复已核对。");
                    return;
                }
                if (session.Status == "failed" || session.Status == "cancelled")
                {
                    queue.AdvanceWorkBuddy(item, "受阻", received + "，桌面本轮未完成。");
                    return;
                }
                if (item.WorkBuddyNativeQuestionId == null)
                {
                    queue.AdvanceWorkBuddy(item, "处理中", received + "，等待所选模型回复。");
                    return;
                }
            }
            if (item.State == "受阻") return;
            DateTimeOffset startedAt;
            if (SharedConversation.TryBeijingTime(item.WorkBuddyDesktopClaimedAt, out startedAt) &&
                WorkStore.Now - startedAt >= TimeSpan.FromMinutes(native == null ? 5 : 30))
                queue.AdvanceWorkBuddy(item, "受阻", UnknownPrefix + (native == null ?
                    "，请核查原对话。" : "。 " + NativePrefix + native.Id));
        }

        internal static ConversationMessage DesktopQuestion(RequestItem item, List<ConversationMessage> rows)
        {
            DateTimeOffset verifiedAt;
            if (rows == null || !SharedConversation.TryBeijingTime(item.WorkBuddyDesktopVerifiedAt, out verifiedAt)) return null;
            int baseline = -1;
            if (item.WorkBuddyDesktopBaseline != NoBaseline)
            {
                baseline = rows.FindLastIndex(row => row.Author == "用户" && row.Id == item.WorkBuddyDesktopBaseline);
                if (baseline < 0) return null;
            }
            var matches = rows.Skip(baseline + 1).Where(row => {
                DateTimeOffset stamp;
                Guid id;
                return row.Author == "用户" && Guid.TryParseExact(row.Id, "D", out id) &&
                    SharedConversation.TryBeijingTime(row.RecordedAt, out stamp) && stamp >= verifiedAt &&
                    (item.WorkBuddyDesktopBodyHash == null
                        ? SharedConversation.NormalizedReviewText(row.Text) == SharedConversation.NormalizedReviewText(item.Body)
                        : DesktopBodyHash(row.Text) == item.WorkBuddyDesktopBodyHash);
            }).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        internal static string DesktopBaseline(string receipt)
        {
            if (receipt == null) return null;
            int prefixLength = receipt.StartsWith(DesktopClaimPrefix, StringComparison.Ordinal) ? DesktopClaimPrefix.Length :
                receipt.StartsWith(DesignReviewDesktopClaimPrefix, StringComparison.Ordinal) ? DesignReviewDesktopClaimPrefix.Length : 0;
            if (prefixLength == 0) return null;
            string baseline = receipt.Substring(prefixLength).Split(new[] { " · " }, StringSplitOptions.None)[0];
            Guid prior;
            return baseline == NoBaseline || Guid.TryParseExact(baseline, "D", out prior) ? baseline : null;
        }

        internal static string NativeQuestionId(string receipt)
        {
            if (receipt == null) return null;
            var match = NativeReceiptPattern.Match(receipt);
            Guid id;
            return match.Success && Guid.TryParseExact(match.Groups["id"].Value, "D", out id) ? id.ToString("D") : null;
        }
    }
}
