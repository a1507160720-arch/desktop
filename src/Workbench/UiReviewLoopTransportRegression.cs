using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal static class UiReviewLoopTransportRegression
    {
        internal static void Check(string fixtureRoot)
        {
            var path = Path.Combine(fixtureRoot, "ui-loop-transport-" + Guid.NewGuid().ToString("N"));
            var store = new WorkStore(path, demo: true);
            const string work = "ui-loop-fixture";
            const string unrelated = "ui-loop-other";
            store.ImportEvent(new WorkEvent {
                WorkId = work, EventId = "ui-loop-fixture-1", Project = "UI 循环测试", Title = "两页试跑",
                RecordedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture), Source = "隔离回归",
                Status = "进行中", Note = "合成数据", Milestones = new List<string>()
            }, null);
            var coordination = new Coordination(store);
            var dispatch = new DispatchQueue(store);
            var conversation = new SharedConversation(store, coordination, dispatch);
            var json = new JavaScriptSerializer();
            var session = Guid.NewGuid().ToString("D");
            var question = Guid.NewGuid().ToString("D");
            var target = "workbuddy://chat/" + session;
            File.WriteAllText(Path.Combine(path, "coordination-route.json"), json.Serialize(new CoordinationRoute {
                ThreadId = Guid.NewGuid().ToString("D"), ThreadTitle = "隔离测试",
                CodexExe = Path.Combine(path, "codex.exe")
            }));
            coordination.SetWorkContact(work, WorkBuddyHistory.Provider, session);

            var ledger = new WorkGroupLedger(path);
            var root = WorkGroupLedger.Create(work, "开始两页验收", new[] { "Dot" }, member => "task-dot:" + work);
            ledger.Save(root);
            var otherRoot = WorkGroupLedger.Create(work, "另一个原帖", new[] { "Dot" }, member => "task-dot:" + work);
            ledger.Save(otherRoot);
            var transport = new UiReviewLoopTransport(store);
            transport.Validate(work, root.Id, "WorkBuddy", "Dot");
            transport.Validate(work, root.Id, "Dot", "WorkBuddy");
            Assert(Rejects(() => transport.Validate(unrelated, root.Id, "WorkBuddy", "Dot")), "root is scoped to its work");
            Assert(Rejects(() => transport.Validate(work, root.Id, "Dot", "Dot")), "reviewer and implementer are distinct");

            var first = new UiReviewLoopOrder {
                WorkId = work, RootPostId = root.Id, PostId = Guid.NewGuid().ToString("N"),
                Member = "Dot", Target = "task-dot:" + work, Body = "实施第一页"
            };
            transport.Publish(first);
            new UiReviewLoopTransport(store).Publish(first);
            var firstPost = ledger.ReadPost(work, first.PostId);
            var firstTicket = firstPost.Deliveries.Single().Ticket;
            Assert(dispatch.Read().Count(item => item.Id == firstTicket) == 1 && transport.Read(first).State == "waiting",
                "original registration persists a single Dot ticket");
            var conflicting = new UiReviewLoopOrder {
                WorkId = work, RootPostId = root.Id, PostId = first.PostId, Member = "Dot", Target = "task-dot:" + work, Body = "不同正文"
            };
            Assert(Rejects(() => transport.Publish(conflicting)), "a persisted order cannot be redefined");
            dispatch.ClaimGroupDotTask(work, first.PostId);
            var firstReply = "DWD-UI-RESULT " + first.PostId + " READY\n第一页合成预览核验完成";
            dispatch.FinishGroupDotTask(work, first.PostId, firstReply, new string[0]);
            dispatch.FinishGroupDotTask(work, first.PostId, firstReply, new string[0]);
            var done = transport.Read(first);
            Assert(done.State == "returned" && done.Id == "result-" + firstTicket && done.Text.Contains("第一页合成预览核验完成"),
                "Dot receipt is read from the actual original-post claim and finish path");
            var review = new UiReviewLoopOrder {
                WorkId = work, RootPostId = otherRoot.Id, PostId = Guid.NewGuid().ToString("N"),
                Member = "WorkBuddy", Target = target, Body = "验收第一页", SourcePostId = first.PostId, SourceReplyId = done.Id
            };
            Assert(Rejects(() => transport.Publish(review)), "cannot carry a valid receipt to another loop root");
            review.RootPostId = root.Id;
            review.Target = "workbuddy://chat/" + Guid.NewGuid().ToString("D");
            Assert(Rejects(() => transport.Publish(review)) && ledger.FindPost(work, review.PostId) == null,
                "an order for a different binding is not registered or enqueued");
            review.Target = target;
            transport.Publish(review);
            transport.Publish(review);
            var reviewPost = ledger.ReadPost(work, review.PostId);
            var reviewTicket = reviewPost.Deliveries.Single().Ticket;
            Assert(dispatch.Read().Count(item => item.Id == reviewTicket) == 1 &&
                reviewPost.SourcePostId == first.PostId && reviewPost.SourceReplyId == done.Id, "WorkBuddy catches the exact Dot source once");

            var verdict = "DWD-REVIEW " + review.PostId + " PASS\n验收记录与本页原帖匹配";
            var time = WorkStore.Now.ToUnixTimeMilliseconds();
            var nativeLog = Path.Combine(path, "loop-native-fixture.jsonl");
            File.WriteAllLines(nativeLog, new[] {
                json.Serialize(new { type = "message", role = "user", id = question, sessionId = session, cwd = path, timestamp = time,
                    content = new[] { new { type = "input_text", text = review.Body } } }),
                json.Serialize(new { type = "message", role = "assistant", id = "review", parentId = question, sessionId = session, cwd = path, timestamp = time + 1,
                    content = new[] { new { type = "output_text", text = verdict } } }),
                json.Serialize(new { type = "message", role = "user", id = "later", sessionId = session, cwd = path, timestamp = time + 2,
                    content = new[] { new { type = "input_text", text = "无关的下一轮" } } })
            });
            conversation.Ingest(work, "WorkBuddy", new ConversationSource { Thread = target, State = "已同步",
                WorkBuddyDirectoryAligned = true, Messages = WorkBuddyHistory.ReadLog(nativeLog, session, path, includePending: false)
            }, verifiedWorkBuddyLog: true);
            Assert(transport.Read(review).State == "waiting", "unconfirmed native entry does not advance");
            Func<string, RequestItem> find = id => dispatch.Read().SingleOrDefault(item => item.Id == id);
            var receipt = "WorkBuddy 原对话已接收 " + question;
            Assert(dispatch.AdvanceWorkBuddy(find(reviewTicket), "处理中", receipt), "native WorkBuddy request acknowledged");
            Assert(transport.Read(review).State == "waiting", "processing is not a final verdict");
            Assert(dispatch.AdvanceWorkBuddy(find(reviewTicket), "待验收", receipt + "，测试模型 回复已归集。"), "WorkBuddy response acknowledged");
            var checkedReply = transport.Read(review);
            Assert(checkedReply.State == "returned" && checkedReply.Text.Contains("验收记录与本页原帖匹配"), "exact native verdict only");
            Assert(dispatch.AdvanceWorkBuddy(find(reviewTicket), "完成", "用户验收完成。") &&
                transport.Read(review).Id == checkedReply.Id, "final display note retains the exact native verdict");

            var second = new UiReviewLoopOrder {
                WorkId = work, RootPostId = root.Id, PostId = Guid.NewGuid().ToString("N"), Member = "Dot", Target = "task-dot:" + work,
                Body = "实施第二页", SourcePostId = review.PostId, SourceReplyId = checkedReply.Id
            };
            transport.Publish(second);
            transport.Publish(second);
            var secondPost = ledger.ReadPost(work, second.PostId);
            var secondTicket = secondPost.Deliveries.Single().Ticket;
            Assert(dispatch.Read().Count(item => item.Id == secondTicket) == 1 && secondPost.SourceReplyId == checkedReply.Id,
                "the next page keeps its confirmed review provenance and one queue entry");
            dispatch.ClaimGroupDotTask(work, second.PostId);
            var secondReply = "DWD-UI-RESULT " + second.PostId + " READY\n第二页合成预览核验完成";
            dispatch.FinishGroupDotTask(work, second.PostId, secondReply, new string[0]);
            var secondDone = transport.Read(second);
            Assert(secondDone.State == "returned" && secondDone.Id == "result-" + secondTicket,
                "the second page also returns to its exact Dot ticket");

            var secondReview = new UiReviewLoopOrder {
                WorkId = work, RootPostId = root.Id, PostId = Guid.NewGuid().ToString("N"), Member = "WorkBuddy",
                Target = target, Body = "验收第二页", SourcePostId = second.PostId, SourceReplyId = secondDone.Id
            };
            transport.Publish(secondReview);
            transport.Publish(secondReview);
            var secondReviewTicket = ledger.ReadPost(work, secondReview.PostId).Deliveries.Single().Ticket;
            var secondQuestion = Guid.NewGuid().ToString("D");
            var secondVerdict = "DWD-REVIEW " + secondReview.PostId + " PASS\n第二页验收记录匹配";
            File.AppendAllLines(nativeLog, new[] {
                json.Serialize(new { type = "message", role = "user", id = secondQuestion, sessionId = session, cwd = path,
                    timestamp = time + 3, content = new[] { new { type = "input_text", text = secondReview.Body } } }),
                json.Serialize(new { type = "message", role = "assistant", id = "review2", parentId = secondQuestion, sessionId = session,
                    cwd = path, timestamp = time + 4, content = new[] { new { type = "output_text", text = secondVerdict } } }),
                json.Serialize(new { type = "message", role = "user", id = "after-review2", sessionId = session, cwd = path,
                    timestamp = time + 5, content = new[] { new { type = "input_text", text = "验收后无关对话" } } })
            });
            conversation.Ingest(work, "WorkBuddy", new ConversationSource {
                Thread = target, State = "已同步", WorkBuddyDirectoryAligned = true,
                Messages = WorkBuddyHistory.ReadLog(nativeLog, session, path, includePending: false)
            }, verifiedWorkBuddyLog: true);
            var secondCheckpoint = "WorkBuddy 原对话已接收 " + secondQuestion;
            Assert(dispatch.AdvanceWorkBuddy(find(secondReviewTicket), "处理中", secondCheckpoint) &&
                dispatch.AdvanceWorkBuddy(find(secondReviewTicket), "待验收", secondCheckpoint + "，测试模型 回复已归集。"),
                "the second review receives its own native ID");
            Assert(dispatch.Read().Count(item => item.Id == secondReviewTicket) == 1 &&
                transport.Read(secondReview).Text == secondVerdict, "one confirmed WorkBuddy verdict for page two");
            var grouped = json.Serialize(ledger.Snapshot(work, root.Id, w => conversation.Timeline(w, false), find));
            Assert(grouped.Contains("LoopSteps") && Occurrences(grouped, firstReply.Split('\n').Last()) == 1 &&
                Occurrences(grouped, "验收记录与本页原帖匹配") == 1 &&
                Occurrences(grouped, "第二页合成预览核验完成") == 1 && Occurrences(grouped, "第二页验收记录匹配") == 1 &&
                !grouped.Contains("无关的下一轮") && !grouped.Contains("验收后无关对话") &&
                ledger.ReadPost(work, root.Id).Body == root.Body, "each validated reply is linked once to the unmodified original post");
            var other = json.Serialize(ledger.Snapshot(work, otherRoot.Id, w => conversation.Timeline(w, false), find));
            Assert(!other.Contains(firstTicket) && !other.Contains(reviewTicket), "a sibling original cannot pick up loop receipts");
            coordination.SetWorkContact(work, "WorkBuddy", Guid.NewGuid().ToString("D"));
            Assert(Rejects(() => transport.Read(review)), "a changed active WorkBuddy binding blocks the old receipt from advancing");
            Console.WriteLine("PASS UI loop transport: exact Dot final, native WorkBuddy review, one dispatch per page, and root-scoped replies.");
        }

        private static int Occurrences(string text, string fragment)
        {
            return text.Split(new[] { fragment }, StringSplitOptions.None).Length - 1;
        }

        private static bool Rejects(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return true; }
            return false;
        }

        private static void Assert(bool condition, string detail)
        {
            if (!condition) throw new InvalidDataException(detail);
        }
    }
}
