using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DailyWorkDesk
{
    internal sealed partial class WorkBuddyDelivery
    {
        private bool ExpirePending(RequestItem item, WorkBuddyRuntimeSettings settings)
        {
            if (item.Destination != WorkBuddyHistory.Provider || (item.State != "待转交" && !CanRecoverWorkflowBlock(item)) ||
                !WorkBuddyQueuePolicy.Expired(item,WorkStore.Now,settings.QueueMinutes)) return false;
            if (WorkBuddyQueuePolicy.CanExpireUnsent(item))
                queue.AdvanceWorkBuddy(item,"已取消",WorkBuddyQueuePolicy.ExpiredReceipt);
            else
                queue.AdvanceWorkBuddy(item,"受阻",WorkBuddyQueuePolicy.Uncertain);
            // A stale snapshot must never fall through to a send even if its compare-and-swap failed.
            return true;
        }

        private WorkBuddyOptions AvailableRoute(WorkBuddyOptions primary, WorkBuddyRuntimeSettings runtime, out string reason)
        {
            string primaryHold = QuotaHold(ProbeStamp(primary));
            string paidHold = null;
            if (primary.Model == WorkBuddyOptions.FreeFlash && runtime.AllowPaidFlashFallback)
                paidHold = QuotaHold(ProbeStamp(new WorkBuddyOptions(WorkBuddyOptions.PaidFlash,primary.Permission)));
            var route = WorkBuddyQueuePolicy.Route(primary,runtime.AllowPaidFlashFallback,primaryHold != null,paidHold != null);
            reason = route == null ? primaryHold : null;
            return route;
        }

        internal static bool MatchesAnswer(ConversationMessage row, string native, WorkBuddyOptions options, string claim)
        {
            return row.Author == WorkBuddyHistory.Provider && row.QuestionId == native &&
                options.MatchesModel(row.WorkBuddyEffectiveModel) && (!options.PaidRouteAuthorized ||
                (!String.IsNullOrEmpty(claim) && row.WorkBuddyRequestId == claim));
        }

        private static string ConfirmedLabel(List<ConversationMessage> rows, string native, WorkBuddyOptions options)
        {
            var user = rows.FirstOrDefault(r => r.Id == native && r.Author == "用户");
            var answer = rows.LastOrDefault(r => MatchesAnswer(r,native,options,user == null ? null : user.WorkBuddyRequestId));
            return options.ReplyLabel(answer == null ? null : answer.WorkBuddyEffectiveModel);
        }

        private readonly Dictionary<string, DateTimeOffset> holds = new Dictionary<string, DateTimeOffset>();

        // The on-disk key contains neither credentials nor the message. A permission change does
        // not replenish the same account's quota. Other models and accounts have separate keys.
        private string HoldFile(string stamp)
        {
            string key = stamp.Replace(" · fullAccess · "," · ").Replace(" · default · "," · ");
            return Path.Combine(work.DirectoryPath,"workbuddy-quota-" + DispatchQueue.DotHash(key) + ".txt");
        }

        private DateTimeOffset HeldUntil(string stamp)
        {
            string file = HoldFile(stamp);
            DateTimeOffset value;
            if (holds.TryGetValue(file,out value)) return value;
            if (File.Exists(file) && !DateTimeOffset.TryParseExact(File.ReadAllText(file).Trim(),"o",
                CultureInfo.InvariantCulture,DateTimeStyles.None,out value))
                throw new InvalidDataException("WorkBuddy 额度复核时间无效，已暂停发送。");
            holds[file] = value;
            return value;
        }

        private string QuotaHold(string stamp)
        {
            lock (probeLock)
            {
                var until = HeldUntil(stamp);
                if (until <= DateTimeOffset.UtcNow) return null;
                return WorkBuddyQueuePolicy.QuotaWait + until.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture) + "（北京时间）";
            }
        }

        private void PauseQuota(string stamp, WorkBuddyFailure failure)
        {
            if (failure == null || !failure.Limited) return;
            var until = failure.CheckAfter(WorkBuddyRuntimeSettings.Read(work.DirectoryPath).QuotaMinutes).ToUniversalTime();
            if (until <= DateTimeOffset.UtcNow) return;
            lock (probeLock)
            {
                if (verifiedOptions == stamp) verifiedUntil = DateTimeOffset.MinValue;
                if (until <= HeldUntil(stamp)) return;
                string file = HoldFile(stamp);
                holds[file] = until;
                string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(tmp,until.ToString("o",CultureInfo.InvariantCulture),new UTF8Encoding(false));
                    if (File.Exists(file)) File.Replace(tmp,file,null);
                    else File.Move(tmp,file);
                    WorkBuddyRuntime.Record(work.DirectoryPath,"quota_hold",failure.Notice + " " + until.ToString("o"));
                }
                catch (IOException e) { Program.LogRuntimeFailure(e); }
                catch (UnauthorizedAccessException e) { Program.LogRuntimeFailure(e); }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            }
        }

        internal static WorkBuddyFailure NativeFailure(List<ConversationMessage> rows, string native, string claim)
        {
            if (String.IsNullOrEmpty(native) || String.IsNullOrEmpty(claim) || NativeForRequest(rows,claim) != native) return null;
            var question = rows.FirstOrDefault(row => row.Author == "用户" && row.Id == native && row.WorkBuddyRequestId == claim);
            return question == null ? null : question.WorkBuddyFailure;
        }

        private void StopWaiting(RequestItem item, string native, WorkBuddyFailure failure, string outcome, string stamp)
        {
            if (WorkBuddyQueuePolicy.Failed(item) && (native == null || item.Delivered)) return;
            string receipt = (native != null ? NativePrefix + native + "，" : "WorkBuddy 原对话接收未确认，") +
                failure.Notice + (outcome ?? "");
            if (queue.AdvanceWorkBuddy(item,"受阻",receipt) && failure.Limited)
                PauseQuota(stamp,failure);
        }

        // Only recover an explicit terminal model error, never infer one from elapsed time,
        // a missing CLI result, an exit code or the fact that another question was asked.
        internal static WorkBuddyFailure RecordedFailure(RequestItem item, string native)
        {
            string receipt = item.Receipt ?? "";
            DateTimeOffset at;
            if (String.IsNullOrEmpty(native) || NativeQuestionId(receipt) != native || !receipt.Contains(CliOutcomeMarker) ||
                !receipt.Contains("result=error，") || !SharedConversation.TryBeijingTime(item.UpdatedAt,out at)) return null;
            if (receipt.Contains("diagnostic=rate_limit")) return WorkBuddyFailure.Diagnostic("rate_limit",at);
            return receipt.Contains("diagnostic=model_error") ? WorkBuddyFailure.Diagnostic("",at,true) : null;
        }
    }
}
