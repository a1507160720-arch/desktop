using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal static partial class Regression
    {
        private static void RunUiReviewLoopAuthorization()
        {
            string directory = Path.Combine(Path.GetTempPath(), "ui-loop-grant-regression-" + Guid.NewGuid().ToString("N"));
            try
            {
                const string workId = "ui-loop-grant-fixture";
                var store = new WorkStore(directory, demo: true);
                store.ImportEvent(new WorkEvent {
                    WorkId = workId, EventId = "ui-loop-grant-fixture-1", Project = "UI 循环测试", Title = "授权回归",
                    RecordedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture), Source = "隔离回归",
                    Status = "进行中", Note = "合成数据", Milestones = new List<string>()
                }, null);
                var coordination = new Coordination(store);
                var dispatch = new DispatchQueue(store);
                var conversation = new SharedConversation(store, coordination, dispatch);
                var json = new JavaScriptSerializer();
                string session = Guid.NewGuid().ToString("D");
                string target = "workbuddy://chat/" + session;
                File.WriteAllText(Path.Combine(directory, "coordination-route.json"), json.Serialize(new CoordinationRoute {
                    ThreadId = Guid.NewGuid().ToString("D"), ThreadTitle = "隔离授权回归",
                    CodexExe = Path.Combine(directory, "codex.exe")
                }));
                coordination.SetWorkContact(workId, WorkBuddyHistory.Provider, session);

                var ledger = new WorkGroupLedger(directory);
                var root = WorkGroupLedger.Create(workId, "原帖：只读两页授权回归", new[] { "Dot" }, _ => "task-dot:" + workId);
                ledger.Save(root);
                var sibling = WorkGroupLedger.Create(workId, "另一条原帖", new[] { "Dot" }, _ => "task-dot:" + workId);
                ledger.Save(sibling);
                var loop = new UiReviewLoop(store);
                var transport = new UiReviewLoopTransport(store);
                var plan = loop.ReadPlan(workId);
                plan.RootPostId = root.Id;
                plan.Pages = new[] { "协作工作流", "文件记录" };
                loop.Save(plan);
                Assert(!loop.ReadStatus(workId).DotAuthorizationActive, "saving a draft confers no Dot authority");
                Assert(RejectedUiLoopGrant(() => loop.VerifyDotAuthorization(store, workId, root.Id)),
                    "even the original cannot be used as an authorized child before enable");

                loop.SaveAndEnableAuthorized(plan, transport, manualOnly: true);
                Assert(loop.ReadStatus(workId).DotAuthorizationActive && loop.ReadStatus(workId).ManualOnly,
                    "one explicit enable opens the scoped Dot grant in the selected mode");
                Assert(loop.Tick(workId, transport).ActivePostId == null,
                    "background tick never publishes a step in manual mode");
                var first = TickUiLoopGrantPost(loop, transport, ledger, workId, "Dot");
                var firstAuth = loop.VerifyDotAuthorization(store, workId, first.Id);
                Assert(firstAuth.Decision == "authorized" && firstAuth.Authority == "WorkbenchEnable" &&
                    firstAuth.GrantId == first.LoopDotGrantId && firstAuth.Page == "协作工作流" &&
                    firstAuth.RootPostId == root.Id && firstAuth.Ticket == first.Deliveries.Single().Ticket &&
                    firstAuth.ClaimCommand == "--dot-group-claim " + workId + " " + first.Id,
                    "verify checks the active first Dot order, exact ticket, root and enable grant");
                loop.SetManualOnly(workId, false, root.Id);
                var resumed = new UiReviewLoop(store);
                var resumedAuth = resumed.VerifyDotAuthorization(store, workId, first.Id);
                Assert(!resumed.ReadStatus(workId).ManualOnly && resumedAuth.GrantId == firstAuth.GrantId &&
                    resumedAuth.Ticket == firstAuth.Ticket && resumed.Tick(workId, transport).ActivePostId == first.Id,
                    "timed mode is durable and resumes the same in-flight child under the same authorization");
                Assert(RejectedUiLoopGrant(() => loop.VerifyDotAuthorization(store, workId, sibling.Id)) &&
                    RejectedUiLoopGrant(() => loop.VerifyDotAuthorization(store, "different-work", first.Id)),
                    "grant does not authorize a sibling post or another work");
                FinishUiLoopGrantDot(dispatch, workId, first);
                Assert(RejectedUiLoopGrant(() => loop.VerifyDotAuthorization(store, workId, first.Id)),
                    "a previously claimed and completed child is not still claimable");

                loop.Tick(workId, transport, manual: true);
                var firstReview = TickUiLoopGrantPost(loop, transport, ledger, workId, "WorkBuddy");
                Assert(String.IsNullOrEmpty(firstReview.LoopDotGrantId) &&
                    RejectedUiLoopGrant(() => loop.VerifyDotAuthorization(store, workId, firstReview.Id)),
                    "the review step cannot be consumed with a Dot grant");
                string reviewReply = ReturnUiLoopGrantReview(directory, conversation, dispatch, workId, target, session, firstReview);
                loop.Tick(workId, transport, manual: true);
                var second = TickUiLoopGrantPost(loop, transport, ledger, workId, "Dot");
                var secondAuth = loop.VerifyDotAuthorization(store, workId, second.Id);
                Assert(secondAuth.GrantId == firstAuth.GrantId && secondAuth.EnabledAt == firstAuth.EnabledAt &&
                    secondAuth.Page == "文件记录" && secondAuth.SourceDecision == "PASS" &&
                    secondAuth.SourcePostId == firstReview.Id && secondAuth.SourceReplyId == reviewReply,
                    "native WorkBuddy pass permits the next Dot page under the same enable grant");

                coordination.SetWorkContact(workId, WorkBuddyHistory.Provider, Guid.NewGuid().ToString("D"));
                Assert(RejectedUiLoopGrant(() => loop.VerifyDotAuthorization(store, workId, second.Id)),
                    "a changed reviewer binding invalidates the old grant");
                coordination.SetWorkContact(workId, WorkBuddyHistory.Provider, session);
                loop.SetEnabled(workId, false);
                Assert(!loop.ReadStatus(workId).DotAuthorizationActive &&
                    RejectedUiLoopGrant(() => loop.VerifyDotAuthorization(store, workId, second.Id)) &&
                    RejectedUiLoopGrant(() => dispatch.ClaimGroupDotTask(workId, second.Id)) &&
                    RejectedUiLoopGrant(() => dispatch.ClaimDotTask(workId, second.Deliveries.Single().Ticket, Guid.NewGuid().ToString("N"))),
                    "pause blocks verification and both pending claim entry points");

                loop.SetEnabled(workId, true, transport);
                Assert(!loop.ReadStatus(workId).DotAuthorizationActive &&
                    RejectedUiLoopGrant(() => loop.VerifyDotAuthorization(store, workId, second.Id)),
                    "ordinary legacy enable time is not an explicit grant");
                loop.SetEnabled(workId, false);
                loop.SaveAndEnableAuthorized(plan, transport);
                Assert(loop.VerifyDotAuthorization(store, workId, second.Id).Ticket == secondAuth.Ticket &&
                    loop.Tick(workId, transport, manual: true).ActivePostId == second.Id,
                    "renewing the unchanged scope keeps the original pending child and ticket");
                FinishUiLoopGrantDot(dispatch, workId, second);

                loop.Tick(workId, transport, manual: true);
                var secondReview = TickUiLoopGrantPost(loop, transport, ledger, workId, "WorkBuddy");
                ReturnUiLoopGrantReview(directory, conversation, dispatch, workId, target, session, secondReview);
                loop.Tick(workId, transport, manual: true);
                loop.Tick(workId, transport, manual: true);
                var steps = ledger.Read(workId, null).Where(p => p.LoopRootPostId == root.Id).ToArray();
                var tickets = steps.Select(p => p.Deliveries.Single().Ticket).ToArray();
                var snapshot = json.Serialize(ledger.Snapshot(workId, root.Id, w => conversation.Timeline(w, false),
                    id => dispatch.Read().SingleOrDefault(item => item.Id == id)));
                Assert(loop.ReadStatus(workId).State == "完成" && steps.Length == 4 && tickets.Distinct().Count() == 4 &&
                    tickets.All(ticket => dispatch.Read().Count(item => item.Id == ticket) == 1) &&
                    snapshot.Split(new[] { "隔离 Dot 回执 " }, StringSplitOptions.None).Length == 3 &&
                    snapshot.Split(new[] { "隔离 WorkBuddy 验收 " }, StringSplitOptions.None).Length == 3,
                    "the two-page run records four unique tickets and every native response once at the root");
                Console.WriteLine("PASS UI loop authorization: exact enable scope, one grant across WorkBuddy pass, pause and rebind denial, same-ticket resume, and four root receipts.");
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        private static GroupPost TickUiLoopGrantPost(UiReviewLoop loop, IUiReviewLoopTransport transport,
            WorkGroupLedger ledger, string workId, string expectedMember)
        {
            var state = loop.Tick(workId, transport, manual: true);
            Assert(!String.IsNullOrEmpty(state.ActivePostId), "authorized loop registered its current child");
            var post = ledger.ReadPost(workId, state.ActivePostId);
            Assert(post.Deliveries.Single().Member == expectedMember, "loop step was assigned to its configured member");
            return post;
        }

        private static void FinishUiLoopGrantDot(DispatchQueue dispatch, string workId, GroupPost post)
        {
            string ticket = post.Deliveries.Single().Ticket;
            Assert(dispatch.ClaimGroupDotTask(workId, post.Id).Id == ticket &&
                dispatch.ClaimGroupDotTask(workId, post.Id).Id == ticket, "same group claim reuses the original Dot ticket");
            string reply = "DWD-UI-RESULT " + post.Id + " READY\n隔离 Dot 回执 " + post.Id;
            dispatch.FinishGroupDotTask(workId, post.Id, reply, new string[0]);
            dispatch.FinishGroupDotTask(workId, post.Id, reply, new string[0]);
        }

        private static string ReturnUiLoopGrantReview(string directory, SharedConversation conversation,
            DispatchQueue dispatch, string workId, string target, string session, GroupPost post)
        {
            var json = new JavaScriptSerializer();
            string question = Guid.NewGuid().ToString("D");
            string nativeLog = Path.Combine(directory, "grant-native-" + post.Id + ".jsonl");
            long time = WorkStore.Now.ToUnixTimeMilliseconds();
            string verdict = "DWD-REVIEW " + post.Id + " PASS\n隔离 WorkBuddy 验收 " + post.Id;
            File.WriteAllLines(nativeLog, new[] {
                json.Serialize(new { type = "message", role = "user", id = question, sessionId = session, cwd = directory,
                    timestamp = time, content = new[] { new { type = "input_text", text = post.Body } } }),
                json.Serialize(new { type = "message", role = "assistant", id = Guid.NewGuid().ToString("D"), parentId = question,
                    sessionId = session, cwd = directory, timestamp = time + 1, content = new[] { new { type = "output_text", text = verdict } } }),
                json.Serialize(new { type = "message", role = "user", id = Guid.NewGuid().ToString("D"), sessionId = session, cwd = directory,
                    timestamp = time + 2, content = new[] { new { type = "input_text", text = "独立结束边界" } } })
            });
            conversation.Ingest(workId, WorkBuddyHistory.Provider, new ConversationSource {
                Thread = target, State = "已同步", WorkBuddyDirectoryAligned = true,
                Messages = WorkBuddyHistory.ReadLog(nativeLog, session, directory, includePending: false)
            }, verifiedWorkBuddyLog: true);
            string ticket = post.Deliveries.Single().Ticket;
            Func<RequestItem> request = () => dispatch.Read().Single(item => item.Id == ticket);
            string checkpoint = "WorkBuddy 原对话已接收 " + question;
            Assert(dispatch.AdvanceWorkBuddy(request(), "处理中", checkpoint) &&
                dispatch.AdvanceWorkBuddy(request(), "待验收", checkpoint + "，测试模型 回复已归集。"),
                "the pinned reviewer returned its native verdict");
            return conversation.Timeline(workId, false).Single(message => message.Native && message.Text == verdict).Id;
        }

        private static bool RejectedUiLoopGrant(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return true; }
            return false;
        }
    }
}
