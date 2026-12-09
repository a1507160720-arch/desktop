using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace DailyWorkDesk
{
    internal static partial class Regression
    {
        private static void CheckDotExecutionQueue()
        {
            string dir = Path.Combine(Root, "dot-task-regression");
            var store = new WorkStore(dir, demo: true);
            var work = Sample(0);
            store.ImportEvent(work, null);
            var queue = new DispatchQueue(store);
            var chat = new SharedConversation(store, new Coordination(store), queue);
            var root = queue.Publish("Codex", null, "比对两版文档", "虚构任务", work.WorkId).Id + ":request";
            var unrelated = queue.Publish("Codex", null, "其他问题", "虚构任务", work.WorkId).Id + ":request";
            const string input = "将已指定的两版合成文档整理为差异表。";
            var attempts = Enumerable.Range(0, 4).Select(n => Task.Run(() =>
                new DispatchQueue(store).PublishDotExecution(work.WorkId, "sample:1", root, input))).ToArray();
            Task.WaitAll(attempts);
            string id = attempts[0].Result.Id;
            Assert(attempts.All(t => t.Result.Id == id) && queue.PendingDotTasks(work.WorkId).Count() == 1,
                "same source creates one durable Dot execution across concurrent calls");
            Action<Action> rejects = action => {
                bool refused = false;
                try { action(); } catch (InvalidDataException) { refused = true; }
                Assert(refused, "invalid Dot operation must be rejected");
            };
            rejects(() => queue.PublishDotExecution(work.WorkId, "sample:1", unrelated, input));
            rejects(() => queue.DotTask("work-other", id));
            string[] owners = {Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N")};
            var claims = owners.Select(token => Task.Run(() => {
                try { queue.ClaimDotTask(work.WorkId, id, token); return true; }
                catch (InvalidDataException) { return false; }
            })).ToArray();
            Task.WaitAll(claims);
            Assert(claims.Count(t => t.Result) == 1 && !queue.PendingDotTasks(work.WorkId).Any(),
                "Dot claim has exactly one winner and takes task off the pending queue");
            string winner = claims[0].Result ? owners[0] : owners[1];
            string loser = claims[0].Result ? owners[1] : owners[0];
            Assert(queue.ClaimDotTask(work.WorkId, id, winner).State == "处理中", "Dot may safely retry its own claim");
            string file = Path.Combine(dir, "两版差异.txt");
            File.WriteAllText(file, "原数值=3，新数值=7");
            string explanation = new string('甲', 4100) + "\n结果。";
            rejects(() => queue.FinishDotTask(work.WorkId, id, loser, explanation, file));
            rejects(() => queue.AddFeedback(work.WorkId, "Dot", "未经领取", "测试", file, id));
            rejects(() => queue.FinishDotTask(work.WorkId, id, winner, explanation, file + ".md"));
            Assert(queue.FinishDotTask(work.WorkId, id, winner, explanation, file).State == "完成" &&
                new DispatchQueue(store).FinishDotTask(work.WorkId, id, winner, explanation, file).State == "完成",
                "Dot delivery and retry persist exactly one result");
            var receipt = queue.ReadFeedback(work.WorkId).Single(e => e.Next == id);
            string delivered = new Uri(receipt.Link).LocalPath;
            Assert(delivered != file && File.ReadAllText(delivered) == File.ReadAllText(file) &&
                ReplyMarkdown.FullEventText(dir, receipt) == explanation, "Dot output retains the actual artifact and full response");
            var threads = chat.Threads(work.WorkId);
            Assert(threads.Single(t => t.Question.Id == root).Replies.Single().Id == receipt.EventId &&
                !threads.Single(t => t.Question.Id == unrelated).Replies.Any(), "Dot result returns to the original question after reload");
            var nativeProjection = chat.CodexOutputs(work.WorkId);
            chat.AppendDotDocuments(nativeProjection, null);
            Assert(nativeProjection.Replies.Single().Id == receipt.EventId &&
                nativeProjection.Replies.Single().Author == "Dot" &&
                CodexArtifacts.OpenablePath(nativeProjection.Replies.Single().CodexArtifacts.Single(), dir) == delivered,
                "a real claimed Dot archive contributes one Dot timeline node");
            var outside = Path.Combine(Root, "dot-private-delivery.txt");
            File.WriteAllText(outside, "delivered private file");
            string time = WorkStore.Now.AddSeconds(-1).ToString("o");
            var registered = queue.RegisterDotDocument(work.WorkId, "chat.delivery.1", time, "Private delivery", outside);
            Assert(queue.RegisterDotDocument(work.WorkId, "chat.delivery.1", time, "Private delivery", outside).EventId == registered.EventId &&
                !chat.Threads(work.WorkId).Any(t => t.Replies.Any(r => r.Id == registered.EventId)) &&
                !queue.ReadFeedback(work.WorkId).Any(r => r.EventId == registered.EventId),
                "explicit private delivery has a stable id and never creates a work question");
            var combined = chat.CodexOutputs(work.WorkId);
            chat.AppendDotDocuments(combined, null);
            Assert(combined.Replies.Count == 2 && combined.Replies.Any(r => r.Id == registered.EventId && r.Author == "Dot"),
                "the same timeline shows private and claimed deliveries");
            Assert(!queue.DotDocumentReplies("work-other", combined.Replies).Any(), "Dot deliveries do not cross work boundaries");
            File.WriteAllText(outside, "different bytes");
            rejects(() => queue.RegisterDotDocument(work.WorkId, "chat.delivery.1", time, "Private delivery", outside));
            File.WriteAllText(new Uri(registered.Link).LocalPath, "changed archive");
            var afterTamper = chat.CodexOutputs(work.WorkId);
            chat.AppendDotDocuments(afterTamper, null);
            Assert(afterTamper.Replies.Count == 1 && afterTamper.Replies[0].Id == receipt.EventId,
                "changed private archive cannot masquerade as the delivered file");
            File.WriteAllText(file, "不同文件版本");
            rejects(() => queue.FinishDotTask(work.WorkId, id, winner, explanation, file));
            rejects(() => queue.FinishDotTask(work.WorkId, id, winner, "不同结果", file));
            var followup = chat.PlanThreadReply(work, root, "请监控演示流程", "Dot");
            string followupId = chat.Register(work, followup, "请监控演示流程", "回传进度", followup.Attachments, null);
            var manual = queue.Publish("Dot", null, "普通交接", "未关联对话", work.WorkId);
            Assert(Json.Serialize(queue.PendingDotTasks(work.WorkId)).Contains(followupId) &&
                !Json.Serialize(queue.PendingDotTasks(work.WorkId)).Contains(manual.Id) &&
                queue.DotTask(work.WorkId, followupId).Body == "请监控演示流程", "direct Dot followup can be discovered and read by its original id");
            rejects(() => queue.DotTask("work-other", followupId));
            rejects(() => queue.ClaimDotTask(work.WorkId, manual.Id, winner));
            rejects(() => queue.Update(followupId, "处理中", "跳过领取"));
            rejects(() => queue.FinishDotTask(work.WorkId, followupId, winner, "未领取就写回", null));
            Assert(queue.ClaimDotTask(work.WorkId, followupId, winner).Delivered &&
                !Json.Serialize(queue.PendingDotTasks(work.WorkId)).Contains(followupId), "Dot followup has a real receipt after its atomic claim");
            rejects(() => queue.ClaimDotTask(work.WorkId, followupId, loser));
            Assert(queue.FinishDotTask(work.WorkId, followupId, winner, "已核对演示流程。", null).State == "完成" &&
                queue.FinishDotTask(work.WorkId, followupId, winner, "已核对演示流程。", null).State == "完成" &&
                chat.Threads(work.WorkId).Single(t => t.Question.Id == root).Replies.Any(reply =>
                    reply.QuestionId == followupId + ":request" && reply.Author == "Dot"),
                "text-only Dot completion is idempotent and stays in the original discussion");
            string replyKey = "Gemini:synthetic-verified";
            string original = new string('甲', 6000) + "末段有 19 条记录。";
            var summaryTask = queue.QueueGeminiSummary(work.WorkId, replyKey, root, original);
            Assert(queue.QueueGeminiSummary(work.WorkId, replyKey, root, original).Id == summaryTask.Id &&
                queue.GeminiSummaryFor(work.WorkId, replyKey) == null &&
                queue.GeminiSummaryStates(work.WorkId)[replyKey] == "待转交",
                "repeated observation queues one summary with no placeholder presented as Dot output");
            Assert(Json.Serialize(chat.ReadDotExecutionSource(work.WorkId, summaryTask.Id)).Contains(original) &&
                !summaryTask.Body.Contains(original), "Dot receives the exact single full reply");
            rejects(() => chat.ReadDotExecutionSource("work-other", summaryTask.Id));
            queue.ClaimDotTask(work.WorkId, summaryTask.Id, winner);
            string digest = Path.Combine(dir, "摘要.md");
            const string points = "- 末段列出了 19 条记录。";
            File.WriteAllText(digest, points);
            rejects(() => queue.FinishDotTask(work.WorkId, summaryTask.Id, loser, "已交摘要", digest));
            queue.FinishDotTask(work.WorkId, summaryTask.Id, winner, "已交摘要", digest);
            Assert(queue.FinishDotTask(work.WorkId, summaryTask.Id, winner, "已交摘要", digest).State == "完成" &&
                queue.GeminiSummaryFor(work.WorkId, replyKey) == points && queue.GeminiSummaryFor("work-other", replyKey) == null &&
                !chat.Timeline(work.WorkId).Any(row => row.Text.Contains("总结 Gemini 这条回复") || row.Text == "已交摘要"),
                "Dot summary renders the delivered content and stays out of ordinary conversations");
            string codexKey = "Codex:fixture-final";
            var codexTask = queue.QueueReplySummary("Codex", work.WorkId, codexKey, root, original);
            string codexSource = Json.Serialize(chat.ReadDotExecutionSource(work.WorkId, codexTask.Id));
            Assert(codexSource.Contains("\"Author\":\"Codex\"") && codexSource.Contains(original) &&
                queue.HasCodexSummaryTask(work.WorkId, codexKey, queue.Read()) &&
                !DispatchQueue.IsGeminiSummaryTask(codexTask), "the existing Dot queue accepts an isolated Codex reply source");
            queue.ClaimDotTask(work.WorkId, codexTask.Id, winner);
            queue.FinishDotTask(work.WorkId, codexTask.Id, winner, "已摘要", digest);
            Assert(queue.ReplySummaryFor(work.WorkId, "Codex", codexKey) == points &&
                queue.GeminiSummaryFor(work.WorkId, codexKey) == null,
                "the Codex digest returns on its own model and reply key");
            string automaticDir = Path.Combine(Root, "dot-codex-auto-summary");
            var automaticStore = new WorkStore(automaticDir);
            automaticStore.ImportEvent(work, null);
            const string nativeThread = "01a2033f-1122-4777-8777-990011223344";
            string fake = Path.Combine(automaticDir, "codex.exe");
            File.WriteAllText(fake, "");
            File.WriteAllText(Path.Combine(automaticDir, "coordination-route.json"), Json.Serialize(new {
                ThreadId = "01a2033f-1122-4777-8777-990011223345", ThreadTitle = "默认", CodexExe = fake,
                WorkRoutes = new Dictionary<string, WorkAssistantRoute> { { work.WorkId,
                    new WorkAssistantRoute { CodexThreadId = nativeThread, CodexThreadTitle = "回归对话" } } }
            }));
            var automaticQueue = new DispatchQueue(automaticStore);
            var automaticChat = new SharedConversation(automaticStore, new Coordination(automaticStore), automaticQueue);
            string nativeTarget = "codex://threads/" + nativeThread;
            Action<bool> ingest = finished => {
                var records = new List<ConversationMessage> {
                    new ConversationMessage { Id = "q", Author = "用户", Text = "合成用户原问题", RecordedAt = WorkStore.Now.AddMinutes(-1).ToString("o") }
                };
                if (finished) records.Add(new ConversationMessage { Id = "completed", Author = "Codex", QuestionId = "q",
                    Text = original, RecordedAt = WorkStore.Now.ToString("o") });
                automaticChat.Ingest(work.WorkId, "Codex", new ConversationSource {
                    Thread = nativeTarget, State = finished ? "已同步" : "生成中", Messages = records
                }, verifiedCodexRollout: true);
            };
            ingest(false);
            Assert(!automaticQueue.PendingDotTasks(work.WorkId).Any(), "Codex in progress is not queued");
            ingest(true);
            ingest(true);
            Assert(automaticQueue.PendingDotTasks(work.WorkId).Count() == 1 &&
                ((System.Collections.ICollection)Json.Deserialize<Dictionary<string, object>>(Json.Serialize(automaticChat.DotSummaryPending(
                    work.WorkId, WorkStore.Now.AddHours(-1).ToString("o"))))["Pending"]).Count == 0,
                "verified native Codex completion automatically queues once and leaves the former Dot polling route empty");
            Console.WriteLine("PASS: Dot Codex summaries are linked to precisely one completed source and stored separately");
            Console.WriteLine("PASS: Dot summarizes one full Gemini reply and returns an independently attributable digest");
            Console.WriteLine("PASS: Dot execution deduplicates dispatch, atomically claims tasks and returns the verified artifact to its source thread");
        }
    }
}
