using System;
using System.IO;

namespace DailyWorkDesk
{
    internal static class WorkBuddyQueuePolicy
    {
        internal const int MaxQueueMinutes = 15;
        internal const int DefaultQuotaMinutes = 15;
        internal const string ExpiredReceipt = "WorkBuddy 排队已过期，未发送，不再补发。";
        internal const string QuotaWait = "WorkBuddy 额度受限，等待额度复核。";
        internal const string Uncertain = "WorkBuddy 投递结果待核对，已停止过期投递，请核对原对话。";

        internal static void Validate(int queueMinutes, int quotaMinutes)
        {
            if (queueMinutes < 1 || queueMinutes > MaxQueueMinutes)
                throw new InvalidDataException("WorkBuddy 排队期限应为 1–15 分钟。");
            if (quotaMinutes < 1 || quotaMinutes > 1440)
                throw new InvalidDataException("WorkBuddy 额度复核间隔应为 1–1440 分钟。");
        }

        // Return null only when both authorised paths are unavailable. Preflight
        // remains on the configured free model and never consumes fallback credits.
        internal static WorkBuddyOptions Route(WorkBuddyOptions primary, bool allowPaid, bool primaryHeld, bool paidHeld)
        {
            if (primary.Model != WorkBuddyOptions.FreeFlash || !allowPaid)
                return primaryHeld ? null : primary;
            if (primaryHeld && paidHeld) return null;
            if (paidHeld) return primary;
            return new WorkBuddyOptions(primaryHeld ? WorkBuddyOptions.PaidFlash : WorkBuddyOptions.FreeFlash,
                primary.Permission,true);
        }

        internal static bool Expired(RequestItem item, DateTimeOffset now, int minutes)
        {
            var end = PendingInbox.Expiration(item.CreatedAt, minutes);
            return !end.HasValue || now >= end.Value;
        }

        // A claim is only safe to cancel before the writer hands off its payload.
        internal static bool CanExpireUnsent(RequestItem item)
        {
            return !item.Delivered && item.WorkBuddyNativeQuestionId == null &&
                item.WorkBuddySendAttempted != true && item.WorkBuddyDesktopClaimedAt == null &&
                item.WorkBuddyDesktopVerifiedAt == null && (item.WorkBuddyClaim == null ||
                item.WorkBuddySendAttempted == false || WorkBuddyDelivery.CanRecoverWorkflowBlock(item));
        }

        internal static bool Failed(RequestItem item)
        {
            return item != null && item.Destination == WorkBuddyHistory.Provider && item.State == "受阻" &&
                WorkBuddyFailure.State(item.Receipt) != null;
        }

        internal static string DisplayState(RequestItem item)
        {
            if (item.State == "已取消" && item.Receipt == ExpiredReceipt) return "已过期";
            if (item.State == "待转交" && (item.Receipt ?? "").StartsWith(QuotaWait, StringComparison.Ordinal))
                return "额度受限";
            if (Failed(item)) return WorkBuddyFailure.State(item.Receipt);
            return item.State;
        }
    }
}
