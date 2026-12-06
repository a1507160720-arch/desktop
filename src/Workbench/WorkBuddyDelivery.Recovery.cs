using System;
using System.Linq;
using System.IO;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal sealed partial class WorkBuddyDelivery
    {
        private const string RecoveryNativeMarker = " · native-retry=";

        internal static bool CanRecoverWorkflowBlock(RequestItem item)
        {
            return item != null && item.Destination == WorkBuddyHistory.Provider && item.State == "受阻" &&
                item.Receipt == LegacyWorkflowTooLong && !item.Delivered && item.WorkBuddyNativeQuestionId == null &&
                item.WorkBuddySendAttempted != true && item.WorkBuddyDesktopClaimedAt == null &&
                (item.Body ?? "").Length <= BodyLimit;
        }

        internal static bool RecoverWorkflowBlock(DispatchQueue queue, RequestItem item, List<ConversationMessage> rows)
        {
            if (!CanRecoverWorkflowBlock(item) || rows == null ||
                (item.WorkBuddyClaim != null && rows.Any(row => row.Author == "用户" &&
                    row.WorkBuddyRequestId == item.WorkBuddyClaim))) return false;
            return queue.AdvanceWorkBuddy(item, "待转交", "已修复全局流程长度限制；原编号恢复排队，已核对此前未发送。");
        }

        internal static string RecoveredNativeQuestion(string receipt)
        {
            var match = Regex.Match(receipt ?? "", Regex.Escape(RecoveryNativeMarker) +
                @"(?<id>[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})(?: · |$)");
            return match.Success ? match.Groups["id"].Value : null;
        }

        // Reconcile an explicitly identified native retry; this command never sends a message.
        internal static object ReconcileNativeRetry(WorkStore work, string workId, string requestId, string retryId)
        {
            var delivery = new WorkBuddyDelivery(work);
            var item = delivery.queue.Read().SingleOrDefault(row => row.Id == requestId && row.WorkId == workId &&
                row.Destination == WorkBuddyHistory.Provider);
            if (work.IsDemo || item == null || !item.Delivered || item.WorkBuddyNativeQuestionId == null ||
                (item.Attachments != null && item.Attachments.Count > 0))
                throw new InvalidDataException("仅核对已送达的同工作纯文本原生重试。");
            if (RecoveredNativeQuestion(item.Receipt) == retryId && item.State == "待验收")
                return new { Reconciled = true, Request = item.Id, Native = retryId };
            if (item.State != "受阻") throw new InvalidDataException("原请求不是回复中断状态。");
            var owner = work.Read(WorkStore.Now.Date).Work.Single(row => row.WorkId == workId);
            string path;
            var session = delivery.history.OpenDeliverySession(owner, item.Target, out path);
            if (session == null || session.Status != "completed")
                throw new InvalidDataException("原对话尚未完成回复。");
            var rows = WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(item.Target), session.Directory);
            var original = rows == null ? null : rows.SingleOrDefault(row => row.Author == "用户" && row.Id == item.WorkBuddyNativeQuestionId);
            var retry = rows == null ? null : rows.SingleOrDefault(row => row.Author == "用户" && row.Id == retryId);
            var reply = rows == null ? null : rows.LastOrDefault(row => row.Author == WorkBuddyHistory.Provider && row.QuestionId == retryId);
            if (original == null || retry == null || reply == null || original.Id == retry.Id ||
                !String.Equals(original.Text, retry.Text, StringComparison.Ordinal) ||
                rows.IndexOf(retry) <= rows.IndexOf(original) || rows.Last(row => row.Author == "用户").Id != retry.Id ||
                rows.Any(row => row.Author == WorkBuddyHistory.Provider && row.QuestionId == original.Id) ||
                (reply.WorkBuddyEffectiveModel != "hy4-flash" && reply.WorkBuddyEffectiveModel != "hy4-flash-free" &&
                 reply.WorkBuddyEffectiveModel != "hy4"))
                throw new InvalidDataException("原消息、重试正文或完成回复不匹配，未更改记录。");
            string receipt = NativePrefix + original.Id + "，原生重试已回复；实际模型 " + reply.WorkBuddyEffectiveModel +
                RecoveryNativeMarker + retry.Id + " · reply=" + reply.Id;
            if (!delivery.queue.AdvanceWorkBuddy(item, "待验收", receipt))
                throw new InvalidDataException("请求已更新，请重新核对。");
            return new { Reconciled = true, Request = item.Id, OriginalNative = original.Id, Native = retry.Id,
                Reply = reply.Id, Model = reply.WorkBuddyEffectiveModel };
        }
    }
}
