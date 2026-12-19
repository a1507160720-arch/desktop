using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace DailyWorkDesk
{
    internal static partial class Regression
    {
        private sealed class ReviewLoopFixture : IUiReviewLoopTransport
        {
            internal readonly List<UiReviewLoopOrder> Orders = new List<UiReviewLoopOrder>();
            internal readonly Dictionary<string, UiReviewLoopReceipt> Receipts = new Dictionary<string, UiReviewLoopReceipt>();
            internal bool LoseNextPublishConfirmation;
            internal int PublishCalls;

            public void Validate(string workId, string rootPostId, string reviewer, string implementer) { }
            public string ResolveTarget(string workId, string member) { return member + ":" + workId; }

            public void Publish(UiReviewLoopOrder order)
            {
                PublishCalls++;
                if (Orders.All(item => item.PostId != order.PostId)) Orders.Add(order);
                if (LoseNextPublishConfirmation)
                {
                    LoseNextPublishConfirmation = false;
                    throw new IOException("Injected loss of confirmation after queue persistence");
                }
            }

            public UiReviewLoopReceipt Read(UiReviewLoopOrder order)
            {
                UiReviewLoopReceipt receipt;
                return Receipts.TryGetValue(order.PostId, out receipt) ? receipt : new UiReviewLoopReceipt { State = "waiting" };
            }

            internal void Reply(string result)
            {
                var order = Orders.Last();
                Receipts.Add(order.PostId, new UiReviewLoopReceipt {
                    State = "returned", Id = "reply-" + order.PostId,
                    Text = (result == "READY" ? "DWD-UI-RESULT " : "DWD-REVIEW ") + order.PostId + " " + result +
                        "\nEvidence " + order.PostId
                });
            }
        }

        private static void RunUiReviewLoop()
        {
            Assert(UiReviewLoop.RenderTemplate("核对 {{当前页面}}。{{上轮回执}} {{修改意见}}", "文件记录", "reply-77", "REWORK") ==
                "核对 文件记录。上轮已核实回执编号 reply-77 查看原帖回执 reply-77 中的返工意见。",
                "flow template expands the current page and links to the verified rework receipt");
            Assert(UiReviewLoop.RenderTemplate("{{当前页面}} {{上轮回执}} {{修改意见}}", "{{修改意见}}", null, null) ==
                "{{修改意见}} 暂无上轮回执。 暂无本页返工意见。", "flow template avoids recursive substitutions and has explicit first-cycle values");
            string directory = Path.Combine(Path.GetTempPath(), "ui-review-loop-regression-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                const string work = "ui-loop-fixture";
                var ledger = new WorkGroupLedger(directory);
                var post = WorkGroupLedger.Create(work, "Two page trial", new[] { "Dot" }, _ => "task-dot:" + work);
                ledger.Save(post);
                var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.FromHours(8));
                var loop = new UiReviewLoop(directory, () => now);
                var transport = new ReviewLoopFixture { LoseNextPublishConfirmation = true };
                var plan = loop.ReadPlan(work);
                plan.RootPostId = post.Id;
                plan.Pages = new[] { "协作工作流", "文件记录" };
                loop.Save(plan);
                Assert(loop.Tick(work, transport).State == "草稿" && transport.Orders.Count == 0, "saved draft never dispatches");
                loop.SetEnabled(work, true, transport);
                loop.Tick(work, transport);
                string firstId = loop.ReadStatus(work).ActivePostId;
                bool otherRootBlocked = false;
                try { loop.SetEnabled(work, false, expectedRoot: Guid.NewGuid().ToString("N")); }
                catch (InvalidDataException) { otherRootBlocked = true; }
                Assert(otherRootBlocked && loop.ReadStatus(work).Enabled,
                    "historical-root controls cannot pause another active workflow");
                var reopened = new UiReviewLoop(directory, () => now);
                var parallel = Enumerable.Range(0, 4).Select(i => Task.Run(() => reopened.Tick(work, transport))).ToArray();
                Task.WaitAll(parallel);
                Assert(transport.Orders.Count == 1 && transport.PublishCalls == 2 &&
                    transport.Orders[0].PostId == firstId, "reopening and concurrent retry reuse the first exact order");
                Assert(transport.Orders[0].Member == "Dot" && transport.Orders[0].RootPostId == post.Id &&
                    DateTimeOffset.Parse(transport.Orders[0].EnabledAt) == now, "first order retains the authorizing run and root");
                var wakeStore = new WorkStore(directory, demo: true);
                var wakeChild = new GroupPost { WorkId = work, LoopRootPostId = post.Id, Id = firstId };
                CodexDotWake.SetEnabled(directory, true);
                bool unselected = false;
                try { loop.ReserveWakeForActiveStep(wakeStore, wakeChild, () => true); }
                catch (IOException) { unselected = true; }
                Assert(unselected, "a wake requires an originally indexed opt-in");
                post.DotWakeMode = CodexDotWake.Mode;
                var originalDelivery = post.Deliveries.Single();
                originalDelivery.Ticket = WorkGroupLedger.QueueKey(post, originalDelivery);
                originalDelivery.State = "已登记";
                ledger.Save(post);
                CodexDotWake.EnsureFastIndex(directory, post);
                CodexDotWake.EnsureFastIndex(directory, post);
                Assert(loop.ReserveWakeForActiveStep(wakeStore, wakeChild, () => true), "currently selected active child is wakeable");
                loop.SetEnabled(work, false);
                bool pausedWake = false;
                try { loop.ReserveWakeForActiveStep(wakeStore, wakeChild, () => { throw new Exception("paused flow reached reservation"); }); }
                catch (InvalidDataException) { pausedWake = true; }
                Assert(pausedWake, "pause before reservation inhibits previously prepared notice");
                loop.SetEnabled(work, true, transport);
                transport.Reply("READY");
                now = now.AddMinutes(29);
                loop.Tick(work, transport);
                Assert(loop.ReadStatus(work).ActivePostId == firstId, "background waits until the half-hour checkpoint");
                now = now.AddMinutes(1);
                loop.Tick(work, transport);
                loop.Tick(work, transport);
                var firstReview = transport.Orders.Last();
                Assert(transport.Orders.Count == 2 && firstReview.Member == "WorkBuddy" &&
                    firstReview.SourcePostId == firstId && firstReview.SourceReplyId == "reply-" + firstId,
                    "half-hour checkpoint queues only the verified Dot result for review");
                transport.Reply("REWORK");
                loop.Tick(work, transport);
                loop.Tick(work, transport);
                var rework = transport.Orders.Last();
                Assert(transport.Orders.Count == 3 && rework.SourcePostId == firstReview.PostId &&
                    loop.ReadStatus(work).Page == "协作工作流" && rework.Body.Contains("返工"), "rejection stays on the same page");
                transport.Reply("READY");
                loop.Tick(work, transport, manual: true);
                loop.Tick(work, transport, manual: true);
                var secondReview = transport.Orders.Last();
                loop.SetEnabled(work, false);
                transport.Reply("PASS");
                loop.Tick(work, transport, manual: true);
                Assert(loop.ReadStatus(work).Page == "协作工作流" && transport.Orders.Count == 4, "paused loop neither consumes nor dispatches");
                plan.Reviewer = "Dot";
                plan.Implementer = "WorkBuddy";
                plan.ImplementationInstructions = "只做新版任务。";
                loop.Save(plan);
                loop.SetEnabled(work, true, transport);
                loop.Tick(work, transport);
                loop.Tick(work, transport);
                var second = transport.Orders.Last();
                Assert(transport.Orders.Count == 5 && second.SourcePostId == secondReview.PostId &&
                    second.Member == "WorkBuddy" && second.Body.Contains("文件记录") && second.Body.Contains("只做新版任务"),
                    "verified pass once begins page two with saved agent and text");
                transport.Reply("READY");
                loop.Tick(work, transport, manual: true);
                loop.Tick(work, transport, manual: true);
                Assert(transport.Orders.Count == 6 && transport.Orders.Last().Member == "Dot" &&
                    transport.Orders.All(order => order.RootPostId == post.Id), "swapped reviewer and original root persist");
                transport.Reply("PASS");
                for (int repeat = 0; repeat < 4; repeat++) loop.Tick(work, transport, manual: true);
                Assert(loop.ReadStatus(work).State == "完成" && !loop.ReadStatus(work).Enabled && transport.Orders.Count == 6,
                    "two page run terminates and repeated ticks add no orders");

                var badRoot = WorkGroupLedger.Create(work, "Mismatch fixture", new[] { "Dot" }, _ => "task-dot:" + work);
                ledger.Save(badRoot);
                plan.RootPostId = badRoot.Id;
                loop.Save(plan);
                loop.SetEnabled(work, true, transport);
                loop.Tick(work, transport, manual: true);
                transport.Receipts.Add(transport.Orders.Last().PostId, new UiReviewLoopReceipt {
                    State = "returned", Id = "different-result", Text = "DWD-UI-RESULT " + firstId + " READY\nDifferent order"
                });
                loop.Tick(work, transport, manual: true);
                Assert(loop.ReadStatus(work).State == "受阻" && loop.ReadStatus(work).CanRetry
                    && transport.Orders.Count == 7, "unmatched result cannot advance");
                loop.RetryBlocked(work, transport);
                loop.Tick(work, transport, manual: true);
                Assert(transport.Orders.Count == 8 && loop.ReadStatus(work).Page == plan.Pages[0],
                    "explicit retry of verified malformed reply stays on page with new post");
                CheckAgentWorkflowTemplate(Path.Combine(directory, "general-template"), now);
                CheckTemplateDispatchLimit(directory, now);
                CheckReviewCanvasLayout(directory);
                Console.WriteLine("PASS: 30-minute two-page UI loop, rework, pause, versioned edits, original receipt chain, concurrent retry, and termination.");
                UiReviewLoopTransportRegression.Check(Path.Combine(directory, "transport"));
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }
        private static void CheckAgentWorkflowTemplate(string directory, DateTimeOffset now)
        {
            const string work = "workflow-template-fixture";
            const string otherWork = "other-work";
            var defaults = AgentWorkflowTemplate.Read(directory);
            Assert(defaults.IntervalMinutes == 30 && defaults.Implementer == "Dot" && defaults.Reviewer == "WorkBuddy",
                "global workflow starts with usable independent roles");
            defaults.Tasks = new[] { "核对来源", "归档交付" };
            defaults.Implementer = "WorkBuddy";
            defaults.Reviewer = "Dot";
            defaults.ManualOnly = true;
            defaults.ImplementationInstructions = "执行 {{当前任务}}，核对 {{当前页面}}。";
            defaults.Save(directory);
            var saved = AgentWorkflowTemplate.Read(directory);
            var draft = saved.DraftFor(work);
            var otherDraft = saved.DraftFor(otherWork);
            draft.Pages[0] = "临时调整";
            Assert(otherDraft.WorkId == otherWork && otherDraft.RootPostId == null && draft.RootPostId == null &&
                otherDraft.Pages[0] == "核对来源" && saved.ManualOnly && saved.Implementer == "WorkBuddy",
                "saved global settings make independent work drafts without inheriting an original post");
            Assert(!Directory.Exists(Path.Combine(directory, "ui-review-loops-v2")),
                "saving a global template never creates or enables a run");

            var ledger = new WorkGroupLedger(directory);
            var original = WorkGroupLedger.Create(work, "Workflow fixture", new[] { "Dot" }, _ => "task-dot:" + work);
            var next = WorkGroupLedger.Create(work, "Different workflow fixture", new[] { "Dot" }, _ => "task-dot:" + work);
            var foreign = WorkGroupLedger.Create(otherWork, "Other workflow fixture", new[] { "Dot" }, _ => "task-dot:" + otherWork);
            foreach (var post in new[] { original, next, foreign }) ledger.Save(post);

            var loop = new UiReviewLoop(directory, () => now);
            var wrong = saved.DraftFor(work);
            wrong.RootPostId = foreign.Id;
            bool rejected = false;
            try { loop.Save(wrong, newWorkflow: true); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected, "applying a template cannot bind another work's root");

            var pilotPath = Path.Combine(directory, "ui-coordination-pilots-v1");
            Directory.CreateDirectory(pilotPath);
            File.WriteAllText(Path.Combine(pilotPath, next.Id + ".json"), "{}");
            wrong.RootPostId = next.Id;
            rejected = false;
            try { loop.Save(wrong, newWorkflow: true); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected, "an existing pilot root cannot be enrolled a second time");

            var plan = saved.DraftFor(work);
            plan.RootPostId = original.Id;
            loop.Save(plan, saved.ManualOnly, newWorkflow: true);
            rejected = false;
            try { loop.Save(plan, newWorkflow: true); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected, "a second new-workflow save cannot replace the saved draft");
            rejected = false;
            try { loop.RegisterSinglePagePilot(work, original.Id, () => { throw new Exception("unexpected duplicate pilot"); }); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected, "an original already reserved by a workflow cannot become a second running pilot");
            var transport = new ReviewLoopFixture();
            loop.Tick(work, transport);
            Assert(transport.Orders.Count == 0, "applied draft does not send any orders");
            loop.SetEnabled(work, true, transport, original.Id);
            loop.Tick(work, transport);
            Assert(transport.Orders.Count == 0 && loop.ReadStatus(work).ManualOnly,
                "a manually enabled template ignores the background tick");
            loop.Tick(work, transport, manual: true, expectedRoot: original.Id);
            var order = transport.Orders.Single();
            Assert(order.Member == "WorkBuddy" && order.RootPostId == original.Id &&
                order.Body.Contains("执行 核对来源，核对 核对来源。"),
                "the existing runner expands both task variable forms and respects the saved role");
            var reopened = new UiReviewLoop(directory, () => now);
            reopened.Tick(work, transport, manual: true, expectedRoot: original.Id);
            Assert(transport.Orders.Single().PostId == order.PostId, "reopening reuses the pending order");
            Console.WriteLine("PASS: global workflow template persistence, independent drafts, original-post scope, manual run and restart deduplication.");
        }

        private static void CheckTemplateDispatchLimit(string directory, DateTimeOffset now)
        {
            const string work = "ui-loop-overlong-template";
            var ledger = new WorkGroupLedger(directory);
            var post = WorkGroupLedger.Create(work, "Template fixture", new[] { "Dot" }, _ => "task-dot:" + work);
            ledger.Save(post);
            var loop = new UiReviewLoop(directory, () => now);
            var fixture = new ReviewLoopFixture();
            var plan = loop.ReadPlan(work);
            plan.RootPostId = post.Id;
            plan.Pages = new[] { new string('页', 95) };
            plan.ImplementationInstructions = String.Concat(Enumerable.Repeat("{{当前页面}}", 70));
            loop.Save(plan);
            loop.SetEnabled(work, true, fixture);
            var rejected = loop.Tick(work, fixture, manual: true);
            Assert(rejected.State == "受阻" && rejected.ActivePostId == null && fixture.PublishCalls == 0,
                "overlong expanded tasks stop before a child order is locked or created");
            plan.ImplementationInstructions = "执行 {{当前页面}}";
            loop.Save(plan);
            loop.SetEnabled(work, true, fixture);
            loop.Tick(work, fixture, manual: true);
            Assert(fixture.PublishCalls == 1 && fixture.Orders.Single().Body.Contains(plan.Pages[0]),
                "the same saved run can recover with a shorter template");
        }

        private static void CheckReviewCanvasLayout(string directory)
        {
            var store = new WorkStore(Path.Combine(directory, "canvas"), demo: true);
            using (var services = new AppServices(store, startPolling: false))
            {
                var window = new MainWindow(services);
                var nodes = new System.Windows.Controls.Button[3];
                var labels = new System.Windows.Controls.TextBlock[3];
                var headings = new System.Windows.Controls.TextBlock[3];
                var view = (System.Windows.Controls.DockPanel)Invoke(window, "BuildReviewFlowCanvas", nodes, labels, headings,
                    new[] { "定时触发", "UI 验收巡检", "执行 UI 修复" }, new Action<int>(index => { }));
                view.Measure(new System.Windows.Size(375, 397));
                view.Arrange(new System.Windows.Rect(0, 0, 375, 397));
                view.UpdateLayout();
                var scroll = (System.Windows.Controls.ScrollViewer)view.Children[1];
                var diagram = (System.Windows.Controls.Viewbox)scroll.Content;
                Assert(nodes.All(node => node != null) && labels.All(label => label != null) &&
                    headings.All(heading => heading != null) &&
                    diagram.Width > 0 && diagram.Width <= scroll.ActualWidth &&
                    nodes[2].Content is System.Windows.Controls.StackPanel,
                    "compact workbench fits the canvas and all three config buttons without a second window");
                Func<System.Windows.Controls.TabItem> workflowPage = () => {
                    var settings = (System.Windows.Controls.TabControl)Invoke(window, "BuildModelSettingsPages");
                    return settings.Items.OfType<System.Windows.Controls.TabItem>()
                        .Single(tab => Equals(tab.Header, "智能体协作流程"));
                };
                var item = workflowPage();
                const string tasksLabel = "任务顺序（每行一项）";
                Func<System.Windows.Controls.TabItem, System.Windows.Controls.TextBox> tasksInput = tab =>
                    Descendants(tab).OfType<System.Windows.Controls.TextBox>()
                        .Single(field => System.Windows.Automation.AutomationProperties.GetName(field) == tasksLabel);
                tasksInput(item).Text = "收集交付\n独立核验";
                Descendants(item).OfType<System.Windows.Controls.Button>()
                    .Single(button => Equals(button.Content, "保存全局模板"))
                    .RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert(AgentWorkflowTemplate.Read(store.DirectoryPath).Tasks.SequenceEqual(new[] { "收集交付", "独立核验" }),
                    "the settings save button persists the workflow definition");
                Assert(tasksInput(workflowPage()).Text == String.Join(Environment.NewLine, new[] { "收集交付", "独立核验" }),
                    "reopening settings restores the saved workflow without launching it");

                const string busyWork = "template-work-with-existing-flow";
                var ledger = new WorkGroupLedger(store.DirectoryPath);
                var existingRoot = WorkGroupLedger.Create(busyWork, "Existing work", new[] { "Dot" }, _ => "task-dot:" + busyWork);
                ledger.Save(existingRoot);
                var loop = new UiReviewLoop(store);
                var existing = AgentWorkflowTemplate.Default().DraftFor(busyWork);
                existing.RootPostId = existingRoot.Id;
                loop.Save(existing);
                var picker = Descendants(item).OfType<System.Windows.Controls.ComboBox>().Single(field =>
                    System.Windows.Automation.AutomationProperties.GetName(field) == "协作流程工作");
                var work = new WorkEvent { WorkId = busyWork, Title = "已有流程的测试工作" };
                picker.ItemsSource = new[] { work };
                picker.SelectedItem = work;
                Descendants(item).OfType<System.Windows.Controls.Button>()
                    .Single(button => Equals(button.Content, "套用到工作"))
                    .RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert(Descendants(item).OfType<System.Windows.Controls.TextBlock>()
                    .Any(label => label.Text.Contains("请用「打开当前流程」")) &&
                    loop.ReadStatus(busyWork).RootPostId == existingRoot.Id && !loop.ReadStatus(busyWork).Enabled,
                    "settings explain an existing draft without changing its original post or authorization");
                window.Close();
            }
        }
    }
}
