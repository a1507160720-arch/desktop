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
        internal static void CheckUiCoordinationPilotRestart(string built)
        {
            string directory = Path.Combine(Path.GetDirectoryName(built), "pilot-restart-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string executable = Path.Combine(directory, "DailyWorkDesk.exe");
            File.Copy(built, executable);
            string data = Path.Combine(directory, "data");
            const string workId = CodexDotWake.WorkId;
            string boundReviewer = Guid.NewGuid().ToString("D");
            string target = "workbuddy://chat/" + boundReviewer;
            var store = new WorkStore(data, executable: executable);
            var json = new JavaScriptSerializer();
            store.ImportEvent(new WorkEvent {
                WorkId = workId, EventId = "pilot-restart-fixture", Project = "隔离验收", Title = "文件记录",
                Source = "合成", Status = "进行中", Note = "隔离试跑测试数据", RecordedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture),
                Milestones = new List<string>()
            }, null);
            var coord = new Coordination(store);
            File.WriteAllText(Path.Combine(data, "coordination-route.json"), json.Serialize(new CoordinationRoute {
                ThreadId = CodexDotWake.ThreadId, ThreadTitle = "隔离 Codex", CodexExe = Path.Combine(directory, "codex.exe")
            }));
            coord.SetWorkContact(workId, WorkBuddyHistory.Provider, boundReviewer);
            var ledger = new WorkGroupLedger(data);
            var root = WorkGroupLedger.Create(workId, "只做文件记录一页的隔离验证", new[] { "Codex", "Dot", "WorkBuddy" },
                member => member == "Codex" ? "codex://threads/" + CodexDotWake.ThreadId :
                    member == "Dot" ? "task-dot:" + workId : target);
            root.DotWakeMode = CodexDotWake.Mode;
            var queue = new DispatchQueue(store);
            var lead = coord.RegisterSharedAssistant(workId, "隔离验收", root.Body, null, null);
            Invoke(coord, "Add", lead, Coordination.Queued, "隔离原生回执", null, null);
            coord.Acknowledge(lead.Id, Coordination.Accepted, "隔离接手");
            var dot = root.Deliveries.Single(row => row.Member == "Dot");
            dot.Ticket = WorkGroupLedger.QueueKey(root, dot);
            queue.PublishTaskGroupDot(root, dot, "隔离执行", null);
            dot.State = "已登记";
            var wb = root.Deliveries.Single(row => row.Member == "WorkBuddy");
            wb.Ticket = WorkGroupLedger.QueueKey(root, wb);
            queue.Publish("WorkBuddy", target, "隔离验收准备", root.Body, workId, groupKey: wb.Ticket);
            wb.State = "已登记";
            root.Deliveries.Single(row => row.Member == "Codex").Ticket = lead.Id;
            ledger.Save(root);

            RunExecutable(executable, 0, "--ui-coordination-pilot-start", workId, root.Id, lead.Id, "文件记录", "30", "10", "2");
            queue.ClaimGroupDotTask(workId, root.Id);
            queue.FinishGroupDotTask(workId, root.Id, "已交付合成正文，故意遗漏验收证据。", new string[0]);
            var first = json.Deserialize<UiPilotRun>(RunExecutable(executable, 0, "--ui-coordination-pilot-tick", root.Id));
            var again = json.Deserialize<UiPilotRun>(RunExecutable(executable, 0, "--ui-coordination-pilot-tick", root.Id));
            Assert(first.Phase == "supplement" && first.Active.Published && first.Active.Id == again.Active.Id &&
                first.Active.Ticket == again.Active.Ticket && first.Active.SourceReplyId == "result-" + dot.Ticket,
                "new processes recover exact original source and the same persisted evidence-only supplement");
            var children = ledger.Read(workId).Where(post => post.LoopRootPostId == root.Id).ToArray();
            Assert(children.Length == 1 && children[0].DotWakeMode == CodexDotWake.PilotMode &&
                queue.Read().Count(item => item.Id == first.Active.Ticket) == 1,
                "restart did not recreate the root or its supplement");
            RunExecutable(executable, 0, "--ui-coordination-pilot-pause", root.Id);
            bool rejected = false;
            try { queue.ClaimDotTask(workId, first.Active.Ticket, Guid.NewGuid().ToString("D")); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected, "direct pending pilot claim revalidates paused authorization");
            Console.WriteLine("PASS: separate native processes, exact original Dot result, one proof-only supplement, revoked direct claim.");
        }
        internal static void CheckUiCoordinationPilot()
        {
            const string rootPost = "11111111111111111111111111111111";
            const string rootReply = "dot-file-records-ui";
            const string supplementReply = "dot-file-records-evidence";
            var run = new UiPilotRun {
                WorkId = "work-ui-pilot",
                RootPostId = rootPost,
                CoordinatorTicket = "work-" + new string('2',32),
                DotTicket = "work-" + new string('3',32),
                Phase = "execute",
                ProgressIntervalMinutes = 10,
                CycleMinutes = 30,
                MaxRepairs = 2
            };
            var completedWithoutEvidence = new UiPilotObservation {
                State = "returned", ReplyId = rootReply, Text = "文件记录已调整，尚未提供更新后的截图。",
                EvidenceReady = false, Missing = "修改后截图"
            };
            var waiting = new UiPilotObservation { State = "waiting" };

            var parallelCopy = ReloadUiPilot(run);
            UiCoordinationPilotState.Advance(run, completedWithoutEvidence, waiting);
            UiCoordinationPilotState.Advance(parallelCopy, completedWithoutEvidence, waiting);
            Assert(run.Active != null && run.Active.Member == "Dot" && run.Active.SourcePostId == rootPost &&
                run.Active.SourceReplyId == rootReply && !run.Active.Published && run.RepairCount == 1,
                "missing execution evidence schedules one Dot supplement attached to its exact source reply");
            var supplementId = run.Active.Id;
            Assert(!String.IsNullOrWhiteSpace(supplementId) && parallelCopy.Active != null &&
                parallelCopy.Active.Id == supplementId, "the same source observation yields one stable supplement identifier");
            Assert(run.Active.Text.Contains("修改后截图"), "a supplement carries the exact missing evidence");

            run = ReloadUiPilot(run);
            UiCoordinationPilotState.Advance(run, completedWithoutEvidence, completedWithoutEvidence);
            Assert(run.Active != null && run.Active.Id == supplementId && !run.Active.Published && run.RepairCount == 1,
                "restart before publishing reuses the persisted supplement without scheduling another");
            run.Active.Published = true;
            run.Active.Ticket = "work-" + new string('4',32);
            run = ReloadUiPilot(run);
            UiCoordinationPilotState.Advance(run, completedWithoutEvidence, completedWithoutEvidence);
            Assert(run.Active != null && run.Active.Id == supplementId && run.Active.Published &&
                run.Active.Ticket == "work-" + new string('4',32) && run.RepairCount == 1,
                "restart after publishing preserves the exact ticket and ignores the already consumed root receipt");

            var completedSupplement = new UiPilotObservation {
                State = "returned", ReplyId = supplementReply, Text = "已补齐截图及 Gemini 示意图。", EvidenceReady = true
            };
            UiCoordinationPilotState.Advance(run, completedWithoutEvidence, completedSupplement);
            Assert(run.Active != null && run.Active.Member == "WorkBuddy" && !run.Active.Published &&
                run.Active.SourcePostId == supplementId && run.Active.SourceReplyId == supplementReply &&
                run.Active.Id != supplementId,
                "the completed supplement advances to one independent WorkBuddy review of that exact evidence");
            var reviewId = run.Active.Id;
            UiCoordinationPilotState.Advance(run, completedWithoutEvidence, waiting);
            Assert(run.Active != null && run.Active.Id == reviewId && run.RepairCount == 1,
                "waiting for WorkBuddy keeps the review identifier and the repair count stable");
            run.Active.Published = true;
            run.Active.Ticket = "work-" + new string('5',32);
            run = ReloadUiPilot(run);

            var malformed = ReloadUiPilot(run);
            UiCoordinationPilotState.Advance(malformed, completedWithoutEvidence, new UiPilotObservation {
                State = "returned", ReplyId = "malformed-review", Text = "验收通过，缺少验收编号。"
            });
            Assert(String.IsNullOrEmpty(malformed.FinalReply), "unstructured review text cannot close the pilot");
            var wrongPost = ReloadUiPilot(run);
            UiCoordinationPilotState.Advance(wrongPost, completedWithoutEvidence, new UiPilotObservation {
                State = "returned", ReplyId = "review-on-wrong-post", Text = "DWD-REVIEW " + rootPost + " PASS\n已核对截图。"
            });
            Assert(String.IsNullOrEmpty(wrongPost.FinalReply), "a valid decision for a different post cannot close the pilot");
            var deliveryUnknown = ReloadUiPilot(run);
            UiCoordinationPilotState.Advance(deliveryUnknown, completedWithoutEvidence, new UiPilotObservation {
                State = "unknown", ReplyId = "unconfirmed-review", Text = "DWD-REVIEW " + reviewId + " PASS\n已核对截图。"
            });
            Assert(String.IsNullOrEmpty(deliveryUnknown.FinalReply) && deliveryUnknown.Active != null &&
                deliveryUnknown.Active.Id == reviewId, "unconfirmed review delivery cannot advance or replace its order");

            var missingReviewEvidence = ReloadUiPilot(run);
            var waitForScreenshot = new UiPilotObservation {
                State = "returned", ReplyId = "workbuddy-review-wait",
                Text = "DWD-REVIEW " + reviewId + " WAIT\n缺少窄窗口截图。"
            };
            UiCoordinationPilotState.Advance(missingReviewEvidence, completedWithoutEvidence, waitForScreenshot);
            Assert(missingReviewEvidence.Phase == "supplement" && missingReviewEvidence.Active != null &&
                missingReviewEvidence.Active.Member == "Dot" && missingReviewEvidence.Active.SourcePostId == reviewId &&
                missingReviewEvidence.Active.SourceReplyId == waitForScreenshot.ReplyId && missingReviewEvidence.RepairCount == 2 &&
                missingReviewEvidence.Active.Text.Contains("缺少窄窗口截图"),
                "a verified WorkBuddy WAIT routes its exact missing evidence to Dot without closing the pilot");
            var reviewSupplementId = missingReviewEvidence.Active.Id;
            missingReviewEvidence.Active.Published = true;
            missingReviewEvidence = ReloadUiPilot(missingReviewEvidence);
            UiCoordinationPilotState.Advance(missingReviewEvidence, completedWithoutEvidence, waitForScreenshot);
            Assert(missingReviewEvidence.Active.Id == reviewSupplementId && missingReviewEvidence.RepairCount == 2,
                "replaying the original WAIT after restart cannot schedule a second supplement");

            var accepted = new UiPilotObservation {
                State = "returned", ReplyId = "workbuddy-verified-pass",
                Text = "DWD-REVIEW " + reviewId + " PASS\n已核对改版截图及 Gemini 原始示意图。"
            };
            UiCoordinationPilotState.Advance(run, completedWithoutEvidence, accepted);
            Assert(run.Phase == "done" && run.FinalReply == accepted.ReplyId,
                "only an exact returned WorkBuddy PASS closes the pilot and retains its receipt");
            var completedState = new JavaScriptSerializer().Serialize(run);
            run = ReloadUiPilot(run);
            UiCoordinationPilotState.Advance(run, completedWithoutEvidence, accepted);
            Assert(new JavaScriptSerializer().Serialize(run) == completedState,
                "restart and repeated verified PASS do not reopen a completed pilot");

            var start = new DateTimeOffset(2026, 12, 11, 12, 47, 0, TimeSpan.FromHours(8));
            var checking = new UiPilotRun { Phase = "execute", CycleMinutes = 30, ProgressIntervalMinutes = 10 };
            UiCoordinationPilotState.ScheduleProgress(checking, start);
            checking = ReloadUiPilot(checking);
            Assert(checking.CycleMinutes == 30 && !UiCoordinationPilotState.DueProgress(checking, start.AddMinutes(9)) &&
                UiCoordinationPilotState.DueProgress(checking, start.AddMinutes(10)),
                "a restarted progress check is due after ten minutes while the cycle remains thirty minutes");
            UiCoordinationPilotState.ScheduleProgress(checking, start.AddMinutes(10));
            Assert(!UiCoordinationPilotState.DueProgress(checking, start.AddMinutes(10)) &&
                UiCoordinationPilotState.DueProgress(checking, start.AddMinutes(20)),
                "scheduling an observed progress check cannot make the same ten-minute check fire twice");
            Assert(!UiCoordinationPilotState.DueProgress(run, start.AddMinutes(30)),
                "the ten-minute progress scheduler stops after final acceptance");
        }

        private static UiPilotRun ReloadUiPilot(UiPilotRun run)
        {
            var serializer = new JavaScriptSerializer();
            return serializer.Deserialize<UiPilotRun>(serializer.Serialize(run));
        }
    }
}
