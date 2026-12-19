using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace DailyWorkDesk
{
    internal static partial class Regression
    {
        // No session, task, transport, mock service or sample conversation is created.
        private static int WorkBuddyQueueContracts()
        {
            var cfg = new WorkBuddyRuntimeSettings();
            Assert(cfg.QueueMinutes == 15 && cfg.QuotaMinutes == 15 && !cfg.AllowPaidFlashFallback,"migration defaults");
            foreach (var bad in new[] {0,16})
            {
                bool rejected = false;
                try { WorkBuddyQueuePolicy.Validate(bad,15); } catch (InvalidDataException) { rejected = true; }
                Assert(rejected,"queue maximum");
            }
            var now = WorkStore.Now;
            var item = new RequestItem { Destination = WorkBuddyHistory.Provider, CreatedAt = now.AddMinutes(-15).ToString("o"),
                UpdatedAt = now.ToString("o"), State = "待转交" };
            Assert(!WorkBuddyQueuePolicy.Expired(item,now.AddTicks(-1),15) &&
                WorkBuddyQueuePolicy.Expired(item,now,15) && WorkBuddyQueuePolicy.CanExpireUnsent(item),"deadline independent of update");
            item.WorkBuddySendAttempted = true;
            Assert(!WorkBuddyQueuePolicy.CanExpireUnsent(item),"write attempt retained");
            item.WorkBuddySendAttempted = null;
            item.Delivered = true;
            Assert(!WorkBuddyQueuePolicy.CanExpireUnsent(item),"delivered history retained");
            item.Delivered = false;
            item.State = "已取消";
            item.Receipt = WorkBuddyQueuePolicy.ExpiredReceipt;
            Assert(WorkBuddyQueuePolicy.DisplayState(item) == "已过期","expiration presentation");
            item.Receipt = DispatchQueue.GroupCancelled;
            Assert(WorkBuddyQueuePolicy.DisplayState(item) != "已过期","user cancellation remains distinct");
            var issue = WorkBuddyFailure.Diagnostic("429 您的使用量已超出频率限制，将在 2026-12-12 10:17:19 UTC+8 重置",now);
            Assert(issue.Limited && issue.ResetAt == new DateTimeOffset(2026,12,12,2,17,19,TimeSpan.Zero) &&
                issue.CheckAfter(15) == issue.ResetAt,"server reset in UTC+8");
            Assert(WorkBuddyFailure.Diagnostic("是否使用积分继续？",now).CheckAfter(7) == now.AddMinutes(7),"no reset time");
            Assert(WorkBuddyFailure.Diagnostic("connection refused",now) == null,"network failure is not quota");
            var primary = new WorkBuddyOptions("hy4flash-free","fullAccess");
            var route = WorkBuddyQueuePolicy.Route(primary,true,false,false);
            Assert(route.CanSwitch && !route.AutoPaid && route.ModelArguments(true) == "--model hy4flash-free --fallback-model hy4flash" &&
                route.ModelArguments(false) == "--model hy4flash-free","native fallback only for actual task");
            Assert(WorkBuddyQueuePolicy.Route(primary,false,true,false) == null &&
                WorkBuddyQueuePolicy.Route(primary,true,true,true) == null &&
                WorkBuddyQueuePolicy.Route(primary,true,false,true) == primary,"authorization and exhausted routes");
            var paid = WorkBuddyQueuePolicy.Route(primary,true,true,false);
            Assert(paid.AutoPaid && paid.ModelArguments(true) == "--model hy4flash" && !paid.StillAuthorized(primary,cfg),"consent before handoff");
            cfg.AllowPaidFlashFallback = true;
            Assert(paid.StillAuthorized(primary,cfg) && !paid.StillAuthorized(new WorkBuddyOptions("hy4std","fullAccess"),cfg),
                "model selection rechecked at send");
            Assert(!primary.MatchesModel("hy4flash") && !route.MatchesModel("hy4std") &&
                WorkBuddyDelivery.ClaimOptions("id"+route.Stamp,"default").MatchesModel("hy4-flash") &&
                !WorkBuddyDelivery.ClaimOptions("id"+primary.Stamp,"default").MatchesModel("hy4flash"),"scope survives restart");
            var probe = new WorkBuddyDelivery.CliReply(primary);
            using (var input = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes("是否使用积分继续？"))))
                WorkBuddyDelivery.ReadFrames(input,probe.ObserveError,probe.ObservePrompt,8192).GetAwaiter().GetResult();
            Assert(probe.StopForLimit(WorkStore.Now,cfg.FallbackSeconds),"prompt without newline");
            var active = new WorkBuddyDelivery.CliReply(route);
            active.Track(WorkBuddyFailure.Diagnostic("429",now));
            Assert(!active.StopForLimit(now,60) && active.StopForLimit(now.AddSeconds(60),60),"time for provider fallback");
            var firstLimit = active.Failure;
            active.Observe(new Dictionary<string,object> { {"type","assistant"},{"_requestId","other"},{"model","hy4flash"} },null,"id");
            Assert(active.StopForLimit(now.AddMinutes(2),60),"other turn cannot clear quota");
            active.Observe(new Dictionary<string,object> { {"type","assistant"},{"_requestId","id"},
                {"message",new Dictionary<string,object>{{"model","hy4flash"}}} },null,"id");
            active.Track(firstLimit,true);
            Assert(active.Failure == null && active.FreeLimit == firstLimit && active.PaidObserved &&
                !active.StopForLimit(now.AddMinutes(5),60),"free quota does not stop an active paid turn");
            active.Observe(new Dictionary<string,object> { {"type","result"},{"_requestId","id"},{"is_error",false} },null,"id");
            Assert(!active.StopForLimit(now.AddMinutes(10),60),"success does not kill receipt flush");
            var ordinary = new WorkBuddyDelivery.CliReply(primary);
            ordinary.Observe(new Dictionary<string,object> { {"type","result"}, {"_requestId","id"}, {"is_error",false},
                {"result","如何修复429，是否使用积分继续？"} },null,"id");
            Assert(ordinary.Failure == null && !ordinary.RateLimited,"assistant discussion never changes billing");
            Console.WriteLine("WorkBuddy queue, quota, paid routing and receipt contracts OK");
            return 0;
        }

        private static int InspectNativeTurns(string directory, string ticket, int first, int last)
        {
            var work = new WorkStore(directory);
            var item = new DispatchQueue(work).Read().Single(r => r.Id == ticket && r.Destination == WorkBuddyHistory.Provider);
            var owner = work.Read(WorkStore.Now.Date).Work.Single(w => w.WorkId == item.WorkId);
            string path;
            var session = new WorkBuddyHistory(work).OpenDeliverySession(owner,item,out path);
            Assert(session != null && first > 0 && last >= first && last-first <= 100,"native interval");
            string latest;
            using (var slice = new StringReader(String.Join("\n",File.ReadLines(path,Encoding.UTF8).Skip(first-1).Take(last-first+1))))
            {
                var rows = WorkBuddyHistory.ReadNativeTurns(slice,WorkBindings.WorkBuddyId(item.Target),session.Directory,true,out latest);
                Assert(rows != null,"native interval valid");
                var users = rows.Where(r => r.Author == "用户").ToArray();
                var accepted = rows.Where(r => r.Author == WorkBuddyHistory.Provider && r.QuestionId == latest).ToArray();
                Assert(users.Length == 1 && users.Single().Id == latest && users.Single().WorkBuddyFailure == null,"one unambiguous, recovered turn");
                Assert(accepted.All(r => r.WorkBuddyRequestId == users.Single().WorkBuddyRequestId),"same native request");
                Console.WriteLine(Json.Serialize(new { first,last,Users=users.Length,Replies=accepted.Length,LatestMatches=true }));
            }
            return 0;
        }

        // Inspect the actual binding, original journal and native metadata. No polling or transport.
        private static int InspectWorkBuddyQueue(string directory, string ticket)
        {
            var work = new WorkStore(directory);
            var queue = new DispatchQueue(work);
            var cutoff = PendingInbox.Read(directory);
            var requests = queue.Read().Where(r => r.Destination == WorkBuddyHistory.Provider &&
                PendingInbox.CanDispatch(cutoff,r)).ToArray();
            var item = requests.Single(r => r.Id == ticket);
            var owner = work.Read(WorkStore.Now.Date).Work.Single(w => w.WorkId == item.WorkId);
            string path;
            var session = new WorkBuddyHistory(work).OpenDeliverySession(owner,item,out path);
            Assert(session != null,"binding for receipt");
            string latest;
            var rows = WorkBuddyHistory.ReadLog(path,WorkBindings.WorkBuddyId(item.Target),session.Directory,true,out latest);
            var issue = WorkBuddyDelivery.NativeFailure(rows,item.WorkBuddyNativeQuestionId,item.WorkBuddyClaim);
            var cfg = WorkBuddyRuntimeSettings.Read(directory);
            var same = requests.Where(r => r.WorkId == item.WorkId && r.Target == item.Target).ToArray();
            var messages = new SharedConversation(work,new Coordination(work),queue).Timeline(item.WorkId,false);
            var failures = messages.Where(m => m.QuestionId == item.Id + ":request" && m.Author == WorkBuddyHistory.Provider).ToArray();
            var original = messages.Single(m => m.Id == item.Id + ":request");
            if (WorkBuddyQueuePolicy.Failed(item))
                Assert(failures.Length == 0 && original.DeliveryDetail == WorkBuddyQueuePolicy.DisplayState(item),
                    "legacy error is not a reply or a visible diagnostic");
            Console.WriteLine(Json.Serialize(new {
                VisibleAnswers = failures.Length, CompactState = original.DeliveryDetail == WorkBuddyQueuePolicy.DisplayState(item),
                item.State, item.Delivered, session.Status, Latest = latest == item.WorkBuddyNativeQuestionId,
                Paid = cfg.AllowPaidFlashFallback, Minutes = cfg.QueueMinutes,
                Verified = same.Count(r => r.State == "待验收"), Processing = same.Count(r => r.State == "处理中"),
                Pending = same.Count(r => r.State == "待转交"), Expired = same.Count(r => r.Receipt == WorkBuddyQueuePolicy.ExpiredReceipt),
                Due = same.Count(r => r.State == "待转交" && WorkBuddyQueuePolicy.Expired(r,WorkStore.Now,cfg.QueueMinutes) &&
                    WorkBuddyQueuePolicy.CanExpireUnsent(r)),
                NativeError = issue != null, Limited = issue != null && issue.Limited,
                ResetUtc = issue == null || !issue.ResetAt.HasValue ? "" : issue.ResetAt.Value.ToString("o"),
                AcceptedAnswer = WorkBuddyDelivery.HasModelReply(rows,item.WorkBuddyNativeQuestionId,item.WorkBuddyOptions),
                Readiness = WorkBuddyReadinessPolicy.Check(session,path,item.Target,cfg,item.WorkId,requests).ToString()
            }));
            return 0;
        }
    }
}
