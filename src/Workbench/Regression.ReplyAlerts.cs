using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    internal static partial class Regression
    {
        private static int CheckGroupReplyAlerts()
        {
            var data = Path.Combine(Root, "reply-alerts-" + Guid.NewGuid().ToString("N"), "data");
            Directory.CreateDirectory(data);
            var original = ModelSettings.Read(data);
            var policy = original.ReplyAlerts;
            Assert(policy.Popup && policy.Sound && policy.Minutes == 2, "legacy settings");
            Assert(new ModelSettings { GroupReplyIntervalMinutes = 1 }.ReplyAlerts.Minutes == 2, "minimum");
            var gate = new GroupReplyAlertGate(data);
            var at = new DateTimeOffset(2026, 12, 13, 23, 59, 30, TimeSpan.FromHours(8));
            Assert(gate.Reserve("a",policy,at) && gate.Reserve("b",policy,at), "two independent groups");
            Assert(!gate.Reserve("a",policy,at.AddSeconds(60)), "same group different minute");
            var restarted = new GroupReplyAlertGate(data);
            Assert(!restarted.Reserve("a",policy,at.AddMinutes(2).AddTicks(-1).ToUniversalTime()), "119.999 seconds across restart");
            Assert(restarted.Reserve("a",policy,at.AddMinutes(2)), "exact 120 seconds and no sliding suppression");
            ModelSettings.Update(data, s => { s.GroupReplyIntervalMinutes = 5; s.GroupReplyPopup = true; s.GroupReplySound = false; });
            var changed = ModelSettings.Read(data);
            Assert(changed.ReplyAlerts.Minutes == 5 && !changed.ReplyAlerts.Sound && changed.ReplyAlerts.Popup &&
                changed.UsageMinutes == original.UsageMinutes && changed.Gpt == original.Gpt, "persist and preserve unrelated preferences");
            Assert(!gate.Reserve("a", changed.ReplyAlerts, at.AddMinutes(4)) &&
                gate.Reserve("a", changed.ReplyAlerts, at.AddMinutes(7)), "changed interval");
            var off = new ModelSettings { GroupReplyPopup = false, GroupReplySound = false }.ReplyAlerts;
            Assert(!gate.Reserve("c",off,at) && gate.Reserve("c",new ModelSettings { GroupReplyPopup = false }.ReplyAlerts, at), "muted and sound-only");
            Assert(!gate.Reserve("c",policy,at.AddSeconds(30)), "one shared gate for popup and sound");
            using (var services = new AppServices(new WorkStore(data),startPolling:false))
            {
                if (Application.Current == null) new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var window = new MainWindow(services);
                window.CheckReplyAlertVisuals(Root, Assert);
                Assert(services.Dispatch.Read().Count == 0, "settings never dispatch");
                window.Close();
            }
            Console.WriteLine("PASS reply alert defaults, settings, group isolation, exact boundary, restart, privacy, card rendering");
            return 0;
        }

        // Read-only production comparison. No sound, popup, message, mark-as-read, file extraction or dispatch.
        private static int InspectGroupReplyAlerts(string data)
        {
            var store = new WorkStore(data);
            var queue = new DispatchQueue(store);
            var coordination = new Coordination(store);
            var conversation = new SharedConversation(store, coordination, queue);
            var now = WorkStore.Now;
            var source = new GroupReplyAlertSource(store,queue,coordination,conversation,now,e => { throw e; });
            var policy = ModelSettings.Read(data).ReplyAlerts;
            var clock = Stopwatch.StartNew();
            int initial = source.ReadChanges().Count;
            long cold = clock.ElapsedMilliseconds;
            var matches = new List<GroupReplyMatch>();
            int groups = 0;
            foreach (var work in store.Read(WorkStore.Now.Date).Work)
            {
                var watch = Stopwatch.StartNew();
                var rows = source.ReadWork(work.WorkId);
                if (rows.Count == 0) continue;
                groups++;
                matches.AddRange(rows);
                Console.WriteLine("group {0}: matched={1} eligible={2} readMs={3}",groups,rows.Count,rows.Count(r => r.CanNotify),watch.ElapsedMilliseconds);
                var inbox = new GroupReplyInbox(DateTimeOffset.MinValue);
                var eligible = rows.Where(m => m.CanNotify).ToArray();
                if (eligible.Length == 0) continue;
                var notice = inbox.Take(work.WorkId,work.Title,rows);
                Assert(notice != null && notice.Title == work.Title && notice.WorkId == work.WorkId &&
                    eligible.All(r => notice.Members.Contains(r.Delivery.Member)), "full group and provider identity");
                Assert(inbox.Take(work.WorkId,work.Title,rows) == null, "unchanged real receipts are consumed once");
                Assert(new GroupReplyInbox(now).Take(work.WorkId,work.Title,rows.Where(r => {
                    DateTimeOffset stamp;
                    return SharedConversation.TryBeijingTime(r.Reply.RecordedAt,out stamp) && stamp < now;
                })) == null, "no alert for pre-existing history");
            }
            Assert(matches.Where(m => m.Post.Id == m.Post.MonitorRoot && m.Post.Id != null).All(m => !m.CanNotify), "private monitor replies");
            Assert(matches.All(m => !m.Reply.ObservedOnly && !m.Reply.Id.StartsWith("dot-progress-")), "no observations or progress");
            var ready = matches.Where(m => m.CanNotify).ToList();
            var providers = String.Join(", ", ready.GroupBy(m => m.Delivery.Member).Select(g => g.Key + "=" + g.Count()));
            var warm = Stopwatch.StartNew();
            int subsequent = source.ReadChanges().Count;
            var warmMs = warm.ElapsedMilliseconds;
            var history = new GroupReplyAlertSource(store,queue,coordination,conversation,now.AddDays(-1),e => { throw e; });
            var historical = history.ReadChanges();
            Assert(historical.Select(a => a.WorkId).Distinct().Count() == historical.Count, "one card per real chat in a batch");
            var stable = Stopwatch.StartNew();
            var repeat = history.ReadChanges();
            Console.WriteLine("last day: batched chats={0}, repeated={1}, rescanMs={2}",historical.Count,repeat.Count,stable.ElapsedMilliseconds);
            Assert(repeat.All(a => !historical.Any(prior => prior.WorkId == a.WorkId && prior.Members == a.Members)), "no duplicate on stable read");
            Console.WriteLine("real groups={0} eligible={1} named={2} ignored={3} providers=[{4}] coldMs={5} warmMs={6} fresh={7}/{8} popup={9} sound={10} minutes={11}",
                groups,ready.Count,ready.Count(m => m.Delivery.BotId != null),matches.Count-ready.Count,providers,
                cold,warmMs,initial,subsequent,policy.Popup,policy.Sound,policy.Minutes);
            return 0;
        }
    }

    public partial class MainWindow
    {
        internal void CheckReplyAlertVisuals(string output,Action<bool,string> verify)
        {
            var panel = new StackPanel { Background = CreateBrush("#EEF1F7"), Width = 386 };
            bool dismissed = false;
            var card = ReplyAlertCard(new GroupReplyAlert("example","工作台每小时迭代","Codex","Codex · 界面设计"), () => {}, () => dismissed = true);
            panel.Children.Add(card);
            panel.Children.Add(ReplyAlertCard(new GroupReplyAlert("second","论文初稿内容补全与完善","Gemini","Gemini、Dot"), () => {}, () => {}));
            panel.Children.Add(ReplyAlertCard(new GroupReplyAlert(null,"工作台体验群","WorkBuddy","WorkBuddy"), null, () => {}));
            var close = GroupBotControls<Button>(card).Single(b => AutomationProperties.GetName(b) == "关闭回复提醒");
            close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            verify(dismissed && AutomationProperties.GetName(card).Contains("Codex · 界面设计"),"dismiss and correct named provider");
            panel.Measure(new Size(386,Double.PositiveInfinity));
            CaptureContract(panel,Path.Combine(output,"reply-alerts.png"),386,(int)Math.Ceiling(panel.DesiredSize.Height));
            EnableGroupReplyAlerts();
            var settings = BuildGroupReplyAlertSettings(new ModelSettings());
            var surface = new Border { Background = CreateBrush("#F5F7FA"), Child = settings };
            System.Windows.Documents.TextElement.SetFontFamily(surface, FontFamily);
            System.Windows.Documents.TextElement.SetFontSize(surface, 13);
            CaptureContract(surface,Path.Combine(output,"reply-settings.png"),660,266);
            var options = GroupBotControls<CheckBox>(surface).ToList();
            var choice = GroupBotControls<ComboBox>(surface).Single();
            verify(options.Count == 2 && options.All(c => c.IsChecked == true) && (string)choice.SelectedItem == "2 分钟", "defaults in UI");
            verify(GroupBotControls<Button>(surface).Single(b => Equals(b.Content,"预览提醒")).IsEnabled,"manual preview available");
            options.Single(c => Equals(c.Content,"播放系统提示音")).IsChecked = false;
            choice.SelectedItem = "10 分钟";
            GroupBotControls<Button>(surface).Single(b => Equals(b.Content,"保存提醒设置")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var saved = ModelSettings.Read(_services.DataDirectory).ReplyAlerts;
            verify(saved.Minutes == 10 && saved.Popup && !saved.Sound,"settings UI saves actual policy");
            verify(replyToasts.Count == 0 && !replyAlertTimer.IsEnabled,"no popup or listener in a headless window");
        }
    }
}
