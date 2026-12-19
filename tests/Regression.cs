using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    internal static class Regression
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly string Root = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly string Candidate = Path.Combine(Root, "DailyWorkDesk.exe");

        [STAThread]
        internal static int Main(string[] args)
        {
            try
            {
                var store = new WorkStore(Path.Combine(Root, "data"));
                CheckStore(store);
                CheckMilestoneStore();
                CheckProcessHistory();
                CheckRequests(store);
                CheckRequestAttachments();
                CheckOngoingFeedback(store);
                CheckPublicWorkspace();
                bool dataOnly = args.SequenceEqual(new[] { "--data-only" });
                if (!dataOnly) CheckNativeControls(store);
                Console.WriteLine(dataOnly ? "PASS: JSONL, CLI, local queue and receipt persistence" : "PASS: JSONL, CLI, local queue and WPF controls");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static void CheckPublicWorkspace()
        {
            string directory = Path.Combine(Root, "中文 公开版验收");
            Directory.CreateDirectory(directory);
            var store = new WorkStore(directory);
            var draft = Sample(0);
            draft.EventId = draft.WorkId = null;
            var saved = store.Save(draft);
            saved.Status = "进行中";
            store.Save(saved);
            Assert(new WorkStore(directory).Read(WorkStore.Now.Date).History[saved.WorkId].Count == 2,
                "work and stage changes survive reopening in the isolated workspace");

            var queue = new DispatchQueue(store);
            var item = queue.Publish(DispatchQueue.ManualDestination, null, "本地交接", "合成任务", saved.WorkId);
            queue.Update(item.Id, "处理中", "演示回执");
            Assert(new DispatchQueue(new WorkStore(directory)).Read().Single().Receipt == "演示回执",
                "manual receipt survives reopening");

            string output = Path.Combine(directory, "导出 工作日志.jsonl");
            Run(0, "--data-dir", directory, "--export", output);
            Assert(File.ReadAllLines(output, Encoding.UTF8).Length == 2, "export writes the two original work events");
            Run(1, "--data-dir", directory, "--export", output);

            string requestFile = Path.Combine(directory, "requests", "events.jsonl");
            var legacy = WorkStore.Record(Sample(0));
            legacy["id"] = "legacy-request-event";
            legacy["work_id"] = "legacy-request";
            legacy["project"] = "Gemini";
            legacy["status"] = "已转交";
            legacy["source"] = saved.WorkId;
            legacy["note"] = "  旧版正文\n";
            legacy["gemini_direct"] = true;
            File.AppendAllText(requestFile, Json.Serialize(legacy) + "\n", new UTF8Encoding(false));
            queue.Update("legacy-request", "待验收", "历史记录仅作本机复核");
            var history = File.ReadLines(requestFile, Encoding.UTF8).Select(Json.DeserializeObject)
                .Cast<Dictionary<string, object>>().Where(row => Equals(row["work_id"], "legacy-request")).ToList();
            Assert(history.Count == 2 && history.All(row => Equals(row["gemini_direct"], true) &&
                Equals(row["note"], "  旧版正文\n")), "compatibility fields and original body stay intact across manual updates");

            string path;
            bool demo;
            Program.ParseStartup(new[] { "--demo" }, Root, out path, out demo);
            Assert(demo && path == Path.Combine(Root, "demo-data"), "demo mode has a separate data folder");
        }

        private static WorkEvent Sample(int index)
        {
            return new WorkEvent {
                EventId = "event-" + index, WorkId = "work-" + index,
                RecordedAt = WorkStore.Now.AddMinutes(-10).ToString("o", CultureInfo.InvariantCulture),
                Project = "演示项目", Title = "示例工作 " + index, Status = WorkStore.States[index],
                Note = "合成回归数据", Source = "本地回归", Milestones = new List<string> { "完成第一步" },
                MilestoneTotal = index == 0 ? (int?)null : 4, Next = "接续任务"
            };
        }

        private static void CheckStore(WorkStore store)
        {
            string document = Path.Combine(Root, "演示文档.txt");
            File.WriteAllText(document, "synthetic");
            string input = Path.Combine(Root, "legacy.jsonl");
            string log = Path.Combine(store.DirectoryPath, "events.jsonl");
            var events = Enumerable.Range(0, 6).Select(Sample).ToList();
            events[1].Link = "https://example.org/work?id=2";
            events[2].Link = document;
            WriteEvents(input, events);
            Assert(Run(0, "--import", input).Contains("\"added\":6"), "initial CLI import");
            byte[] before = File.ReadAllBytes(log);
            Assert(Run(0, "--import", input).Contains("\"skipped\":6"), "CLI replay");
            var summary = store.Read(WorkStore.Now.Date);
            Assert(summary.Work.Count == 6 && summary.Counts.Values.All(n => n == 1), "six states");
            Assert(summary.Work.Single(x => x.WorkId == "work-0").Link == null, "legacy schema");
            Assert(summary.Work.Single(x => x.WorkId == "work-1").Link == events[1].Link, "HTTPS round trip");
            Assert(new Uri(summary.Work.Single(x => x.WorkId == "work-2").Link).LocalPath == document, "local link round trip");

            var added = Sample(1);
            added.EventId = "new-event";
            var bad = Sample(2);
            bad.EventId = "future";
            bad.RecordedAt = WorkStore.Now.AddHours(1).ToString("o", CultureInfo.InvariantCulture);
            WriteEvents(input, new[] { added, bad });
            Run(1, "--import", input);
            bad.EventId = "conflict-link";
            bad.RecordedAt = added.RecordedAt;
            bad.Link = "file:///C:/example.exe";
            WriteEvents(input, new[] { added, bad });
            Run(1, "--import", input);
            bad.EventId = "event-1";
            bad.Link = null;
            WriteEvents(input, new[] { added, bad });
            Run(1, "--import", input);
            Assert(before.SequenceEqual(File.ReadAllBytes(log)), "replay and rejected batches leave bytes unchanged");
            foreach (string unsafeLink in new[] { "http://example.org/", @"\\host\share\file.txt", "https://user:secret@example.org/", "javascript:alert(1)" })
            {
                try { WorkLink.Normalize(unsafeLink); }
                catch (InvalidDataException) { continue; }
                throw new InvalidOperationException("Invalid link accepted");
            }
            var edit = summary.Work.Single(x => x.WorkId == "work-1");
            edit.Status = "待确认";
            Assert(store.Save(edit).Link == events[1].Link, "editing retains link");
        }

        private static void CheckRequests(WorkStore store)
        {
            var dispatch = new DispatchQueue(store);
            Assert(dispatch.Read().Count == 0, "empty local queue");
            var created = dispatch.Publish("Codex", "HTML", "合成请求", new string('测', 900), "work-0");
            Assert(created.State == "待转交" && created.WorkId == "work-0", "publish is local");
            Assert(Run(0, "--requests").Contains(created.Id), "read request from fresh process");
            Run(1, "--request-status", created.Id, "完成", "不可跳过验收");
            Run(0, "--request-status", created.Id, "已转交", "合成回执");
            Run(0, "--request-status", created.Id, "已转交", "合成回执");
            Assert(File.ReadLines(Path.Combine(store.DirectoryPath, "requests", "events.jsonl")).Count() == 2, "receipt replay");
            var reloaded = new DispatchQueue(store).Read().Single();
            Assert(reloaded.Body.Length == 900 && reloaded.State == "已转交" && reloaded.Receipt == "合成回执", "persistent body and receipt");
            Assert(reloaded.CreatedAt == created.CreatedAt && Run(0, "--requests").Contains(created.CreatedAt), "CLI retains full created timestamp");
            dispatch.Publish("Gemini", "WPF", "第二条合成请求", "界面回归", null);
            var requests = dispatch.Read();
            Assert(DispatchQueue.Filter(requests, "Codex", "已转交").Single().Id == created.Id, "compound filter");
            Assert(DispatchQueue.Filter(requests, "Codex", "待转交").Count == 0, "no cross-matching filters");
            Assert(store.Read(WorkStore.Now.Date).Work.Count == 6, "queue stays out of work counts");
        }

        private static void CheckMilestoneStore()
        {
            string dir = Path.Combine(Root, "milestone-test");
            var store = new WorkStore(dir);
            var work = Sample(1);
            work.WorkId = null;
            work.EventId = null;
            work.Milestones.Add("验收目录");
            work.MilestoneDetails = new List<MilestoneDetail> {
                new MilestoneDetail { Title = "验收目录", CompletedOn = "2026-10-01",
                    Notes = "核对两个入口。", Link = "https://example.org/milestone" }
            };
            var saved = store.Save(work);
            var loaded = new WorkStore(dir).Read(WorkStore.Now.Date).Work.Single();
            var nodes = MilestoneDetail.FromWork(loaded);
            Assert(nodes.Count == 2 && nodes[0].CompletedOn == null && nodes[1].CompletedOn == "2026-10-01" &&
                nodes[1].Notes == "核对两个入口。" && nodes[1].Link == "https://example.org/milestone" &&
                loaded.MilestoneTotal == 4, "mixed legacy and enriched milestones round trip");
            Assert(((List<string>)WorkStore.Record(loaded)["milestones"]).SequenceEqual(work.Milestones),
                "summary retains legacy milestones wire shape");

            string input = Path.Combine(Root, "milestones-replay.jsonl");
            WriteEvents(input, new[] { saved });
            Assert(store.Import(input).Skipped == 1, "enriched events replay by stable event ID");
            string log = Path.Combine(dir, "events.jsonl");
            byte[] before = File.ReadAllBytes(log);
            foreach (var bad in new[] {
                new MilestoneDetail { Title = "验收目录", CompletedOn = "2026-02-30" },
                new MilestoneDetail { Title = "验收目录", Link = "file:///C:/example.exe" },
                new MilestoneDetail { Title = "不存在的里程碑", Notes = "合成错误" }
            })
            {
                loaded.MilestoneDetails = new List<MilestoneDetail> { bad };
                try
                {
                    store.Save(loaded);
                    throw new Exception("Invalid milestone was accepted.");
                }
                catch (InvalidDataException) { }
            }
            Assert(before.SequenceEqual(File.ReadAllBytes(log)), "invalid dates, paths and title associations preserve log");
        }

        private static void CheckProcessHistory()
        {
            string dir = Path.Combine(Root, "process-test");
            var store = new WorkStore(dir);
            var work = Sample(1);
            var now = WorkStore.Now;
            work.RecordedAt = now.AddDays(-2).ToString("o", CultureInfo.InvariantCulture);
            work.Milestones.Clear();
            work.MilestoneTotal = null;
            work.ProgressPercent = 60;
            work.Link = "https://example.org/work";
            var other = Sample(2);
            // Sample subtracts ten minutes, which can put the unrelated event on the previous day.
            other.RecordedAt = now.ToString("o", CultureInfo.InvariantCulture);
            string path = Path.Combine(Root, "process-fixture.jsonl");
            WriteEvents(path, new[] { work, other });
            store.Import(path);
            var loaded = store.Read(WorkStore.Now.Date).Work.Single(x => x.WorkId == work.WorkId);
            string nextStatus = loaded.Status == "待确认" ? "进行中" : "待确认";
            var result = store.Save(loaded.WithProcess("合成版本完成", "合成审查", "v2.01", "https://example.org/release", nextStatus));
            var reopened = new WorkStore(dir).Read(WorkStore.Now.Date);
            var steps = reopened.History[work.WorkId];
            Assert(steps.Count == 2 && steps[0].EventId == work.EventId && steps[1].EventId == result.EventId &&
                steps[1].VersionLabel == "v2.01" && steps[1].EvidenceLink == "https://example.org/release" &&
                steps[1].Note == "合成版本完成" && steps[1].Source == "合成审查" && steps[1].Link == work.Link &&
                steps[1].Milestones.Count == 0 && !steps[1].MilestoneTotal.HasValue && steps[1].Status == nextStatus &&
                steps[0].Status == work.Status && !steps[1].ProgressPercent.HasValue && steps[0].ProgressPercent == 60 &&
                reopened.Work.Single(x => x.WorkId == work.WorkId).Status == nextStatus && reopened.Counts[nextStatus] > 0,
                "new status, release and evidence persist together; old state and percent remain in history");
            var historyFor = typeof(MainWindow).GetMethod("HistoryFor", BindingFlags.Static | BindingFlags.NonPublic);
            var oldCard = (IList<WorkEvent>)historyFor.Invoke(null, new object[] { steps[0], reopened.History });
            Assert(oldCard.Count == 1 && oldCard[0].EventId == work.EventId, "change cards do not include later timeline events");
            var historical = store.Read(now.Date.AddDays(-1));
            Assert(historical.History[work.WorkId].Single().EventId == work.EventId &&
                !historical.History.ContainsKey(other.WorkId), "historical timeline excludes later and unrelated events");
        }

        private static void CheckRequestAttachments()
        {
            var store = new WorkStore(Path.Combine(Root, "attachment-test"));
            var dispatch = new DispatchQueue(store);
            string source = Path.Combine(Root, "检查清单.txt");
            File.WriteAllText(source, "synthetic original", Encoding.UTF8);
            byte[] text = File.ReadAllBytes(source);
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/P1sAAAAASUVORK5CYII=");
            var request = dispatch.Publish("Gemini", null, "核对附件", "合成要求", null, new[] {
                new RequestFileDraft { Name = "检查清单.txt", SourcePath = source },
                new RequestFileDraft { Name = "截图.png", ImageBytes = png }
            });
            File.WriteAllText(source, "synthetic replacement", Encoding.UTF8);
            var reopened = new DispatchQueue(store);
            var loaded = reopened.Read().Single();
            string folder = reopened.AttachmentFolder(loaded);
            Assert(loaded.Id == request.Id && loaded.State == "待转交" && loaded.Attachments.Count == 2 &&
                loaded.Attachments[0].Name == "检查清单.txt" && loaded.Attachments[0].Bytes == text.Length &&
                File.ReadAllBytes(Path.Combine(folder, "1.txt")).SequenceEqual(text) &&
                File.ReadAllBytes(Path.Combine(folder, "2.png")).SequenceEqual(png),
                "request stores file and image copies independently of original paths");
            Assert(reopened.Update(request.Id, "已转交", "合成回执").Attachments.Count == 2, "status changes retain attachment metadata");
            try
            {
                reopened.Publish("Dot", null, "无效附件", "合成要求", null, new[] {
                    new RequestFileDraft { Name = "missing.png", SourcePath = Path.Combine(Root, "missing.png") }
                });
                throw new Exception("Missing attachment published.");
            }
            catch (FileNotFoundException) { }
            Assert(reopened.Read().Count == 1 &&
                Directory.GetDirectories(Path.GetDirectoryName(folder)).Length == 1, "file-copy failure leaves no incomplete request or batch");
        }

        private static void CheckNativeControls(WorkStore store)
        {
            using (var services = new AppServices(store))
            {
                if (Application.Current == null) new Application();
                var window = new MainWindow(services);
                CheckSidebarTemplate(window);
                CheckRequestBadges(window);
                CheckPendingShortcut(window);
                CheckFilteredWorkSummary(window, store.Read(WorkStore.Now.Date));
                CheckClearWorkFilters(window);
                CheckCurrentWorkSort(window);
                CheckVisualWorkCards(window, store.Read(WorkStore.Now.Date));
                CheckMilestoneTimeline(window);
                CheckDockedHandoff(window, store.Read(WorkStore.Now.Date).Work.First());
                var search = Descendants(window).OfType<TextBox>()
                    .Single(x => AutomationProperties.GetName(x) == "搜索工作");
                var searchLabel = Descendants(window).OfType<Label>().Single(x => x.Target == search);
                var searchCommand = window.CommandBindings.Cast<CommandBinding>().Select(x => x.Command)
                    .OfType<RoutedUICommand>().Single(x => x.Name == "FocusSearch");
                var gesture = searchCommand.InputGestures.OfType<KeyGesture>().Single();
                Assert(gesture.Key == Key.F && gesture.Modifiers == ModifierKeys.Control &&
                    AutomationProperties.GetAcceleratorKey(search) == "Ctrl+F" &&
                    ((string)searchLabel.Content).Contains("Ctrl+F") &&
                    AutomationProperties.GetHelpText(search) == (string)search.ToolTip &&
                    ToolTipService.GetShowsToolTipOnKeyboardFocus(search) == false,
                    "search help matches bound keyboard gesture and leaves keyboard focus unobstructed");
                var sample = Sample(1);
                string selected = null;
                Action<string> select = s => selected = s;
                var controls = Descendants(Invoke(window, "BuildStatusPreview", store.Read(WorkStore.Now.Date).Counts, null, select)).OfType<Button>().ToList();
                Assert(controls.Count == 6, "six native status filters");
                controls[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert(selected == "待确认", "status callback");
                var counts = new Dictionary<string, int> { { "未开始", 1 }, { "进行中", 2 }, { "完成", 3 } };
                var gauge = Invoke(window, "BuildStatusPreview", counts, null, select);
                string[] statusNames = { "未开始", "进行中", "待确认", "受阻", "完成", "暂停" };
                foreach (string status in statusNames)
                {
                    int count;
                    counts.TryGetValue(status, out count);
                    var tick = Descendants(gauge).OfType<Button>().Single(x =>
                        AutomationProperties.GetName(x).Contains(status));
                    var tickLabels = Descendants(tick).OfType<TextBlock>().Select(x => x.Text).ToList();
                    Assert(tickLabels.Contains(status) && tickLabels.Contains(count + " 项"), "every tick includes its own name and count");
                    Assert(tick.Focusable && Descendants(tick).OfType<System.Windows.Shapes.Path>().Any(),
                        "arc and tick labels share a keyboard-accessible control");
                }
                Assert(Descendants(gauge).OfType<TextBlock>().Count() == 12, "six labels and counts without a center readout");
                var activeGauge = Invoke(window, "BuildStatusPreview", counts, "进行中", select);
                Assert(Descendants(activeGauge).OfType<TextBlock>().Count() == 12,
                    "filter keeps all six tick readouts visible");
                Descendants(activeGauge).OfType<Button>().Single(x => AutomationProperties.GetName(x).Contains("进行中"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert(selected == null, "re-selecting the same sector clears the status filter");
                sample.ProgressPercent = 60;
                foreach (string status in statusNames)
                {
                    sample.Status = status;
                    var card = Invoke(window, "RenderWorkCard", sample, false, new List<WorkEvent> { sample });
                    var stage = Descendants(card).OfType<Canvas>().Single(x =>
                        AutomationProperties.GetName(x) == "当前阶段：" + status);
                    var sectors = stage.Children.OfType<System.Windows.Shapes.Path>().ToList();
                    int stageIndex = Array.IndexOf(statusNames, status);
                    Assert(sectors.Count == statusNames.Length && sectors[stageIndex].Opacity == 1 &&
                        sectors.Where((slice, i) => i != stageIndex).All(slice => slice.Opacity < 1) &&
                        stage.Children.OfType<TextBlock>().Any(x => x.Text == status),
                        "work dial highlights the matching stage and labels it directly");
                    var needle = stage.Children.OfType<System.Windows.Shapes.Line>().Single();
                    double angle = Math.Atan2(needle.Y1 - needle.Y2, needle.X2 - needle.X1) * 180 / Math.PI;
                    Assert(Math.Abs(angle - (165 - stageIndex * 30)) < 0.1, "work needle points to the current stage");
                    Assert(Descendants(card).OfType<ScrollViewer>().Any(x => AutomationProperties.GetName(x) == "工作时间轴") &&
                        Descendants(card).OfType<TextBlock>().Any(x => x.Text == status) &&
                        !Descendants(card).OfType<ProgressBar>().Any() &&
                        !Descendants(card).OfType<TextBlock>().Any(x => x.Text.EndsWith("%")),
                        "every status has a time line and current category without a quantitative progress widget");
                }
                var statusHistory = new List<WorkEvent> {
                    new WorkEvent { Status = "未开始", RecordedAt = "2026-11-20T08:00:00.0000000+08:00" },
                    new WorkEvent { Status = "进行中", RecordedAt = "2026-11-20T09:00:00.0000000+08:00" },
                    new WorkEvent { Status = "进行中", RecordedAt = "2026-11-20T10:00:00.0000000+08:00",
                        VersionLabel = "v2.01", Note = "结果：已核对\n合成结果细节" }
                };
                var quickTrack = Invoke(window, "BuildProgressRail", statusHistory, true);
                var historyLabels = Descendants(quickTrack).OfType<TextBlock>().Select(x => x.Text).ToList();
                Assert(historyLabels.SequenceEqual(new[] { "未开始", "进行中", "已核对" }) &&
                    Descendants(quickTrack).OfType<Button>().Count() == 3, "work glance shows status changes and marked outcomes");
                Assert(sample.WithProcess("", "本机", null, null, "待确认", "有产物").Outcome == "有产物" &&
                    sample.WithProcess("先阅读\n结果：已核对", "本机", null, null).Outcome == null,
                    "only deliberately marked result headings become visual outcome chips");
                Invoke(window, "SwitchView", 3);
                Assert(Descendants(window).OfType<TextBlock>().Any(x => x.Text.Contains("合成请求")), "queue reachable from main window");
                const string preciseTime = "2026-11-21T00:09:45.4602863+08:00";
                var demoRequest = new RequestItem { Target = "HTML", CreatedAt = preciseTime, UpdatedAt = null };
                Func<TextBlock> getMetadata = () => Descendants(Invoke(window, "RenderRequestCard", demoRequest))
                    .OfType<TextBlock>().Single(x => x.Text.Contains("工作对象：HTML"));
                var metadata = getMetadata();
                Assert(metadata.Text.Contains("2026-11-21 00:09:45") && metadata.Text.Contains("北京时间") &&
                    metadata.Text.Contains("更新：未记录") && !metadata.Text.Contains("4602863"), "short visible time and missing value");
                Assert(metadata.ToolTip.ToString().Contains(preciseTime), "tooltip retains complete precision");
                demoRequest.UpdatedAt = preciseTime;
                metadata = getMetadata();
                Assert(metadata.Text.Contains("创建与更新：2026-11-21 00:09:45") && !metadata.Text.Contains(" · 更新：") &&
                    metadata.ToolTip.ToString().Contains("原始创建时间：" + preciseTime) &&
                    metadata.ToolTip.ToString().Contains("原始更新时间：" + preciseTime), "only exact equal valid times combine, both originals kept");
                demoRequest.UpdatedAt = "2026-11-21T00:09:45.4602864+08:00";
                metadata = getMetadata();
                Assert(metadata.Text.Contains("创建：2026-11-21 00:09:45") &&
                    metadata.Text.Contains("更新：2026-11-21 00:09:45") &&
                    metadata.ToolTip.ToString().Contains(demoRequest.UpdatedAt), "different subsecond updates stay distinct");
                demoRequest.CreatedAt = "bad-date";
                demoRequest.UpdatedAt = "bad-date";
                metadata = getMetadata();
                Assert(!metadata.Text.Contains("bad-date") && !metadata.Text.Contains("创建与更新") &&
                    metadata.ToolTip.ToString().Contains("bad-date"), "malformed values stay separate and visible in tooltip");
                var filterBoxes = Descendants(window).OfType<ComboBox>().Where(x => AutomationProperties.GetName(x).Contains("筛选交接请求")).ToList();
                Assert(filterBoxes.Count == 2, "two queue filter controls");
                filterBoxes[0].SelectedItem = "Codex";
                filterBoxes[1].SelectedItem = "待转交";
                Assert(Descendants(window).OfType<TextBlock>().Any(x => x.Text == "显示 0 / 2 条"), "visible zero count");
                var reset = Descendants(window).OfType<Button>().Single(x => AutomationProperties.GetName(x) == "重置交接队列筛选条件");
                reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert(Descendants(window).OfType<TextBlock>().Any(x => x.Text == "显示 2 / 2 条"), "reset shows all requests");
                sample.Link = "https://example.org/";
                int linkActions = 0;
                Action markLinkAction = () => linkActions++;
                var links = Descendants(Invoke(window, "BuildWorkLinkActions", sample, markLinkAction, markLinkAction)).OfType<Button>().ToList();
                foreach (var button in links) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert(links.Count == 2 && linkActions == 2, "explicit link actions");
                window.Close();
            }
        }

        private static void CheckSidebarTemplate(MainWindow window)
        {
            var labels = new[] { "今日总览", "项目看板", "日期历史", "要求交接", "文件记录" };
            var nav = Descendants(window).OfType<Button>().Where(x => labels.Contains(x.Content as string)).ToArray();
            Assert(nav.Length == 5 && nav.All(x => x.Focusable && x.Template == nav[0].Template), "sidebar buttons share the native template");
            Assert(nav[0].Tag.Equals(true) && AutomationProperties.GetItemStatus(nav[0]) == "当前视图", "selected view metadata");
            nav[0].ApplyTemplate();
            var activeBorder = nav[0].Template.FindName("RootBorder", nav[0]) as Border;
            Assert(activeBorder != null && ((SolidColorBrush)activeBorder.Background).Color == Color.FromRgb(37, 99, 235), "normal selection uses dark blue");
            var triggers = nav[0].Template.Triggers;
            Assert(triggers.OfType<Trigger>().Any(x => x.Property == UIElement.IsKeyboardFocusedProperty &&
                x.Setters.OfType<Setter>().Any(y => y.Property == Border.BorderBrushProperty && y.TargetName == "RootBorder")), "visible focus has a separate outline");
            Assert(triggers.OfType<MultiTrigger>().Any(x => x.Conditions.Count == 2 &&
                x.Conditions.Cast<Condition>().Any(y => y.Property == UIElement.IsMouseOverProperty) &&
                x.Conditions.Cast<Condition>().Any(y => y.Property == FrameworkElement.TagProperty)), "selected hover is distinct");
            nav[3].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(nav[3].Tag.Equals(true) && nav[0].Tag.Equals(false) &&
                AutomationProperties.GetItemStatus(nav[3]) == "当前视图", "native click updates selection");
        }

        private static void CheckRequestBadges(MainWindow window)
        {
            var backgrounds = new HashSet<Color>();
            foreach (string state in DispatchQueue.States)
            {
                var badge = (Border)Invoke(window, "CreateRequestStateBadge", state);
                var label = (TextBlock)badge.Child;
                Assert(label.Text == "状态：" + state, "visible request state label " + state);
                var background = ((SolidColorBrush)badge.Background).Color;
                var foreground = ((SolidColorBrush)label.Foreground).Color;
                Assert(backgrounds.Add(background), "distinct request state palette " + state);
                double a = Luminance(background);
                double b = Luminance(foreground);
                Assert((Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05) >= 4.5, "text contrast for " + state);
            }
            var blank = (Border)Invoke(window, "CreateRequestStateBadge", " ");
            Assert(((TextBlock)blank.Child).Text == "状态：未记录", "missing request state label");
        }

        private static double Luminance(Color color)
        {
            Func<byte, double> linear = component =>
            {
                double v = component / 255.0;
                return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            };
            return 0.2126 * linear(color.R) + 0.7152 * linear(color.G) + 0.0722 * linear(color.B);
        }

        private static void CheckPendingShortcut(MainWindow window)
        {
            int callbacks = 0;
            string destination = null;
            string state = null;
            Action<string, string> apply = (nextDestination, nextState) =>
            {
                callbacks++;
                destination = nextDestination;
                state = nextState;
            };
            var filters = Invoke(window, "BuildRequestFilters", new TextBlock(), "Codex", "待转交", apply);
            var toggle = Descendants(filters).OfType<ToggleButton>().Single();
            var combos = Descendants(filters).OfType<ComboBox>().ToArray();
            Assert(toggle.IsChecked == true && callbacks == 0, "initialized shortcut mirrors current filter");
            Assert(AutomationProperties.GetName(toggle).Contains("待转交"), "shortcut has accessible name");

            toggle.IsChecked = false;
            Assert(callbacks == 1 && destination == "Codex" && state == null &&
                (string)combos[1].SelectedItem == "全部状态", "shortcut off clears only state");
            toggle.IsChecked = true;
            Assert(callbacks == 2 && destination == "Codex" && state == "待转交" &&
                (string)combos[1].SelectedItem == "待转交", "shortcut on applies state once");

            combos[1].SelectedItem = "待验收";
            Assert(toggle.IsChecked == false && callbacks == 3 && state == "待验收", "dropdown clears shortcut");
            var reset = Descendants(filters).OfType<Button>().Single(x => AutomationProperties.GetName(x) == "重置交接队列筛选条件");
            reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(toggle.IsChecked == false && callbacks == 4 && destination == null && state == null,
                "reset clears both filters in one callback");
        }

        private static void CheckFilteredWorkSummary(MainWindow window, WorkSummary source)
        {
            var item = Sample(1);
            item.Next = null;
            var formatter = typeof(MainWindow).GetMethod("FormatFilteredWorkSummary", BindingFlags.Static | BindingFlags.NonPublic);
            var summary = (string)formatter.Invoke(null, new object[] { new[] { item } });
            Assert(summary.Contains(item.Title) && summary.Contains(item.Project) && summary.Contains(item.Status) &&
                summary.Contains("下一步：未记录") && !summary.Contains(item.Note) && !summary.Contains(item.Source),
                "summary includes four intended fields only");
            string copied = null;
            Action<string> copy = value => copied = value;
            var preview = (Window)Invoke(window, "CreateWorkSummaryWindow", summary, 1, copy);
            var textBox = Descendants(preview).OfType<TextBox>().Single();
            Assert(textBox.Text == summary && textBox.IsReadOnly, "summary is visible and read-only");
            var copyButton = Descendants(preview).OfType<Button>()
                .Single(x => AutomationProperties.GetName(x) == "复制当前筛选工作摘要到剪贴板");
            Assert(copied == null && copyButton.IsEnabled, "preview alone does not copy");
            copyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(copied == summary && Descendants(preview).OfType<TextBlock>()
                .Any(x => x.Text.StartsWith("已成功复制 1 项")), "copy action receives exactly the preview");
            preview.Close();

            var noResults = Invoke(window, "BuildContent", source, "空的合成项目", "", 0);
            var entry = Descendants(noResults).OfType<Button>().Single(x => (x.Content as string) == "查看筛选摘要");
            Assert(!entry.IsEnabled, "no summary entry action on empty results");
        }

        private static void CheckClearWorkFilters(MainWindow window)
        {
            var fields = BindingFlags.Instance | BindingFlags.NonPublic;
            var project = (ComboBox)typeof(MainWindow).GetField("_projectCombo", fields).GetValue(window);
            var search = (TextBox)typeof(MainWindow).GetField("_searchBox", fields).GetValue(window);
            var status = typeof(MainWindow).GetField("_statusFilter", fields);
            var date = typeof(MainWindow).GetField("_selectedDate", fields);
            var view = typeof(MainWindow).GetField("_currentView", fields);
            var holder = (ContentControl)typeof(MainWindow).GetField("_contentHost", fields).GetValue(window);
            var clear = Descendants(window).OfType<Button>().Single(x => (x.Content as string) == "清除全部筛选");
            Invoke(window, "SwitchView", 0);
            Assert(!clear.IsEnabled, "clear all is disabled without filters");
            project.SelectedIndex = 1;
            search.Text = "示例";
            status.SetValue(window, "进行中");
            Invoke(window, "RenderCurrentSummary");
            Assert(clear.IsEnabled, "clear all is active with filters");
            int renders = 0;
            var descriptor = DependencyPropertyDescriptor.FromProperty(ContentControl.ContentProperty, typeof(ContentControl));
            EventHandler changed = delegate { renders++; };
            descriptor.AddValueChanged(holder, changed);
            try { clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
            finally { descriptor.RemoveValueChanged(holder, changed); }
            Assert(renders == 1 && project.SelectedIndex == 0 && search.Text.Length == 0 &&
                status.GetValue(window) == null && !clear.IsEnabled && (int)view.GetValue(window) == 0,
                "one update clears all filters and keeps the current view");

            status.SetValue(window, "完成");
            Invoke(window, "SwitchView", 2);
            Invoke(window, "ChangeHistoryDate", WorkStore.Now.Date.AddDays(-1));
            DateTime selectedDate = (DateTime)date.GetValue(window);
            Assert(!clear.IsEnabled, "history ignores the hidden work status");
            search.Text = "筛选条件";
            clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(search.Text.Length == 0 && (DateTime)date.GetValue(window) == selectedDate &&
                (string)status.GetValue(window) == "完成" && (int)view.GetValue(window) == 2,
                "history clears visible filters and keeps its date and latent status");
            status.SetValue(window, null);
            Invoke(window, "SwitchView", 0);
        }

        private static void CheckCurrentWorkSort(MainWindow window)
        {
            var recent = Sample(1);
            var firstTie = Sample(1);
            var secondTie = Sample(1);
            recent.RecordedAt = "2026-10-01T11:00:00.0000000+08:00";
            firstTie.RecordedAt = secondTie.RecordedAt = "2026-10-01T09:00:00.0000000+08:00";
            recent.Title = "最近一项";
            firstTie.Title = "同刻第一项";
            secondTie.Title = "同刻第二项";
            foreach (var item in new[] { recent, firstTie, secondTie }) item.Project = "排序演示";
            var source = new WorkSummary
            {
                Date = new DateTime(2026, 10, 1),
                Work = new List<WorkEvent> { recent, firstTie, secondTie },
                Changes = new List<WorkEvent> { recent, secondTie, firstTie }
            };
            var summary = typeof(MainWindow).GetField("_currentSummary", BindingFlags.Instance | BindingFlags.NonPublic);
            summary.SetValue(window, source);
            Invoke(window, "RenderCurrentSummary");
            Func<object, ComboBox> sort = host => Descendants(host).OfType<ComboBox>()
                .SingleOrDefault(box => AutomationProperties.GetName(box) == "当前工作排序方式");
            Func<object, IEnumerable<string>> titles = host => Descendants(host).OfType<TextBlock>()
                .Select(label => label.Text).Where(label => label.StartsWith("[排序演示] ", StringComparison.Ordinal))
                .Select(label => label.Substring("[排序演示] ".Length));
            var changes = new[] { recent.Title, secondTie.Title, firstTie.Title };
            var descending = new[] { recent.Title, firstTie.Title, secondTie.Title };
            var ascending = new[] { firstTie.Title, secondTie.Title, recent.Title };
            Assert(sort(window).SelectedIndex == 0 && titles(window).SequenceEqual(descending.Concat(changes)),
                "default work order and independent change order");
            sort(window).SelectedIndex = 1;
            Assert(sort(window).SelectedIndex == 1 && titles(window).SequenceEqual(ascending.Concat(changes)),
                "selection reverses work order without perturbing ties or changes");
            var clear = Descendants(window).OfType<Button>().Single(x => (x.Content as string) == "清除全部筛选");
            var search = Descendants(window).OfType<TextBox>().Single(x => AutomationProperties.GetName(x) == "搜索工作");
            search.Text = "同刻";
            Assert(sort(window).SelectedIndex == 1 && titles(window).Take(2).SequenceEqual(ascending.Take(2)),
                "search preserves selected sort");
            clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(sort(window).SelectedIndex == 1 && titles(window).SequenceEqual(ascending.Concat(changes)),
                "clearing filters preserves selected sort");

            var board = Invoke(window, "BuildContent", source, "", "", 1);
            Assert(sort(board).SelectedIndex == 1 && titles(board).SequenceEqual(ascending),
                "board uses the selected order within its status group");
            var history = Invoke(window, "BuildContent", source, "", "", 2);
            Assert(sort(history) == null && titles(history).SequenceEqual(descending.Concat(changes)),
                "history retains both original orders");
            Assert(source.Work.SequenceEqual(new[] { recent, firstTie, secondTie }), "ordering keeps stored summary intact");
            Invoke(window, "SwitchView", 0);
            sort(window).SelectedIndex = 0;
        }

        private static void CheckVisualWorkCards(MainWindow window, WorkSummary source)
        {
            Func<object, int> rails = view => Descendants(view).OfType<ScrollViewer>()
                .Count(item => AutomationProperties.GetName(item) == "工作时间轴");
            Func<object, int> edits = view => Descendants(view).OfType<Button>()
                .Count(item => AutomationProperties.GetName(item).StartsWith("更新阶段与结果，", StringComparison.Ordinal));
            var overview = Invoke(window, "BuildContent", source, "", "", 0);
            Assert(rails(overview) == source.Work.Count + source.Changes.Count && edits(overview) == source.Work.Count,
                "every visible current card has a timeline and a gauge-driven edit");
            var changes = Descendants(overview).OfType<Expander>().Single(item =>
                item.Header is string && ((string)item.Header).StartsWith("今日变更", StringComparison.Ordinal));
            Assert(!changes.IsExpanded, "past changes start folded to prioritize parallel work");
            var board = Invoke(window, "BuildContent", source, "", "", 1);
            Assert(rails(board) == source.Work.Count && edits(board) == source.Work.Count, "board uses the same visual cards");
            var history = Invoke(window, "BuildContent", source, "", "", 2);
            Assert(rails(history) == source.Work.Count + source.Changes.Count && edits(history) == 0, "historical timelines are read-only");
            var filtered = Invoke(window, "BuildContent", source, "", source.Work[0].Title, 1);
            Assert(rails(filtered) == 1 && edits(filtered) == 1, "filter preserves the matched visual work card");
            Invoke(window, "SwitchView", 0);
        }

        private static void CheckMilestoneTimeline(MainWindow window)
        {
            const string url = "https://example.org/milestone";
            var nodes = new List<MilestoneDetail> {
                new MilestoneDetail { Title = "旧节点" },
                new MilestoneDetail { Title = "较晚节点", CompletedOn = "2026-10-03" },
                new MilestoneDetail { Title = "较早节点", CompletedOn = "2026-10-01", Notes = "合成完成内容", Link = url }
            };
            string opened = null, copied = null;
            Action<string> open = link => opened = link;
            Action<string> copy = link => copied = link;
            var timeline = Invoke(window, "BuildMilestoneTimeline", nodes, open, copy);
            var toggles = Descendants(timeline).OfType<ToggleButton>().ToList();
            Assert(toggles.Count == 3 && toggles.All(node => node.IsChecked == false) &&
                AutomationProperties.GetName(toggles[0]).Contains("较早节点") &&
                AutomationProperties.GetName(toggles[1]).Contains("较晚节点") &&
                AutomationProperties.GetName(toggles[2]).Contains("未记录日期"), "dated order and explicit unknown date");
            var nodeBody = ((StackPanel)toggles[0].Parent).Children.OfType<StackPanel>().Single();
            Assert(nodeBody.Visibility == Visibility.Collapsed, "node notes start hidden");
            toggles[0].IsChecked = true;
            Assert(opened == null && copied == null &&
                nodeBody.Visibility == Visibility.Visible &&
                Descendants(nodeBody).OfType<TextBlock>().Any(text => text.Text == "合成完成内容"),
                "node disclosure does not launch or copy a link");
            var actions = Descendants(nodeBody).OfType<Button>().ToList();
            actions.Single(button => (string)button.Content == "打开资料").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            actions.Single(button => (string)button.Content == "复制链接").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(opened == url && copied == url, "explicit milestone actions use the selected node link");
        }

        private static void CheckOngoingFeedback(WorkStore store)
        {
            var work = store.Read(WorkStore.Now.Date).Work.First();
            var workspace = new WorkStore(Path.Combine(Root, "feedback-test"));
            string seed = Path.Combine(Root, "feedback-work.jsonl");
            WriteEvents(seed, new[] { work });
            workspace.Import(seed);
            var dispatch = new DispatchQueue(workspace);
            var request = dispatch.Publish("Dot", null, "合成跟进", "发送当时的原文", work.WorkId);
            dispatch.AddFeedback(work.WorkId, "Gemini", "第一轮合成反馈", "离线演示", null, null);
            dispatch.AddFeedback(work.WorkId, "Gemini", "第二轮合成反馈", "离线演示", "https://example.org/review", null);
            dispatch.AddFeedback(work.WorkId, "Dot", "已检查清单", "本地回传", null, request.Id);
            var latest = dispatch.ReadFeedback(work.WorkId);
            Assert(latest.Count == 3 && latest.First(x => x.Project == "Gemini").Note == "第二轮合成反馈" &&
                latest.First(x => x.Project == "Dot").Next == request.Id && dispatch.Read().Single(x => x.Id == request.Id).Body == "发送当时的原文",
                "ongoing feedback is newest first, can be unlinked to a request and never rewrites sent text");
            string file = Path.Combine(Root, "feedback-replay.jsonl");
            WriteEvents(file, new[] { latest[0] });
            Assert(dispatch.ImportFeedback(file).Skipped == 1 && dispatch.ReadFeedback(work.WorkId).Count == 3,
                "feedback import is stable-ID idempotent");
            try
            {
                dispatch.AddFeedback(work.WorkId, "Gemini", "合成不匹配", "回归", null, request.Id);
                throw new Exception("Mismatched recipient feedback was accepted.");
            }
            catch (InvalidDataException) { }
            Assert(dispatch.ReadFeedback(work.WorkId).Count == 3, "bad feedback link does not write");
            var updated = dispatch.Update(request.Id, "已转交", "第一条回执");
            updated = dispatch.Update(updated.Id, "已转交", "同状态更新回执");
            Assert(updated.Receipt == "同状态更新回执", "receipt can advance without a forced state transition");
            var ui = new DispatchQueue(store);
            ui.AddFeedback(work.WorkId, "Gemini", "第二轮合成反馈", "离线演示", null, null);
        }

        private static void CheckDockedHandoff(MainWindow window, WorkEvent work)
        {
            Invoke(window, "OpenHandoffComposer", work);
            var input = Descendants(window).OfType<TextBox>()
                .Single(box => AutomationProperties.GetName(box) == "输入交接要求");
            var recipients = Descendants(window).OfType<RadioButton>().ToList();
            Assert(recipients.Count == DispatchQueue.Destinations.Length && input.Text.Length == 0 &&
                recipients.Single(button => AutomationProperties.GetName(button) == "选择 人工").IsChecked == true,
                "linked composer starts without prefilled text and defaults to manual handoff");
            recipients.Single(button => AutomationProperties.GetName(button) == "选择 Gemini").IsChecked = true;
            var context = Descendants(window).OfType<CheckBox>().Single(box => (string)box.Content == "随附最新工作摘要");
            Assert(context.IsChecked == false && Descendants(window).OfType<TextBlock>().Any(label => label.Text == "第二轮合成反馈"),
                "real latest reply is in the work view and outgoing context is opt-in");
            var dotCard = Descendants(window).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button).StartsWith("Dot，", StringComparison.Ordinal));
            dotCard.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(!Descendants(window).OfType<TextBlock>().Any(label => label.Text == "第二轮合成反馈") &&
                Descendants(window).OfType<TextBlock>().Any(label => label.Text == "暂无反馈"),
                "only the chosen agent preview is visible");
            var geminiCard = Descendants(window).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button).StartsWith("Gemini，", StringComparison.Ordinal));
            geminiCard.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(Descendants(window).OfType<TextBlock>().Any(label => label.Text == "第二轮合成反馈"),
                "icon tile switches back to the selected latest reply");
            var activity = Invoke(window, "BuildActivityMap", new List<WorkEvent> {
                new WorkEvent { Status = "进行中", Note = "阶段记录\n此段正文默认不展示", RecordedAt = work.RecordedAt } });
            Assert(Descendants(activity).OfType<System.Windows.Shapes.Ellipse>().Count() == 1 &&
                Descendants(activity).OfType<Button>().Count() == 1 &&
                !Descendants(activity).OfType<TextBlock>().Any(label => label.Text.Contains("此段正文默认不展示")),
                "timeline node is visual and full prose is deferred");
            context.IsChecked = true;
            var previewFold = Descendants(window).OfType<Expander>().Single(node =>
                (string)node.Header == "预览将附带的摘要");
            Assert(!previewFold.IsExpanded, "opting into context does not expand its text automatically");
            Assert(Descendants(window).OfType<TextBlock>().Any(label => label.Text.Contains("Gemini 最新反馈") &&
                label.Text.Contains("第二轮合成反馈")), "preview includes the latest reply for the selected recipient");
            input.Text = "同一个交接草稿\n继续检查";
            Invoke(window, "RefreshView");
            var send = Descendants(window).OfType<Button>().Single(button => (button.Content as string) == "存入本机队列");
            Assert(send.IsEnabled && input.Text == "同一个交接草稿\n继续检查" &&
                Descendants(window).OfType<TextBox>().Contains(input) &&
                Descendants(window).OfType<TextBlock>().Any(label => label.Text == "关联工作：" + work.Title),
                "queue refresh preserves draft, selection and linked work");
            var heading = typeof(MainWindow).GetMethod("GetHandoffTitle", BindingFlags.Static | BindingFlags.NonPublic);
            Assert((string)heading.Invoke(null, new object[] { "\n  待核对标题\r\n不截断正文" }) == "待核对标题",
                "title derives from first nonempty line");
            Invoke(window, "SwitchView", 0);
        }

        private static void WriteEvents(string path, IEnumerable<WorkEvent> events)
        {
            File.WriteAllLines(path, events.Select(x => Json.Serialize(WorkStore.Record(x))), new UTF8Encoding(false));
        }

        private static object Invoke(MainWindow window, string name, params object[] args)
        {
            return typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(window, args);
        }

        private static IEnumerable<object> Descendants(object entry)
        {
            var element = entry as DependencyObject;
            if (element == null) yield break;
            foreach (object item in LogicalTreeHelper.GetChildren(element))
            {
                yield return item;
                foreach (object child in Descendants(item)) yield return child;
            }
        }

        private static string Run(int expectedCode, params string[] args)
        {
            var input = new ProcessStartInfo(Candidate, String.Join(" ", args.Select(x => "\"" + x + "\""))) {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, CreateNoWindow = true
            };
            using (var process = Process.Start(input))
            {
                if (!process.WaitForExit(15000))
                {
                    process.Kill();
                    throw new InvalidOperationException("Test process timed out.");
                }
                string output = process.StandardOutput.ReadToEnd();
                string error = process.StandardError.ReadToEnd();
                Assert(process.ExitCode == expectedCode, string.Join(" ", args) + " : " + output + " " + error);
                return output;
            }
        }

        private static void Assert(bool result, string description)
        {
            if (!result) throw new InvalidOperationException("FAIL: " + description);
        }
    }
}
