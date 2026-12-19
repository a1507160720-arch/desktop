using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DailyWorkDesk
{
    internal sealed partial class DispatchQueue
    {
        // Inspect persisted transitions only. No claim, event write or worker is involved.
        internal object InspectGroupRecallBoundary(IEnumerable<GroupPost> posts)
        {
            var history=requests.Events().ToLookup(e=>e.WorkId,StringComparer.Ordinal);
            int queued=0, leftQueue=0, progressed=0;
            foreach (var post in posts)
                foreach (var route in post.Deliveries.Where(d=>d.Member!="Codex" && !String.IsNullOrEmpty(d.Ticket))) {
                    var events=history[route.Ticket].ToArray();
                    if (events.Length==0) continue;
                    var first=ToItem(events[0],events[0]);
                    if (!RecallCandidate(post,route,first) || !IsQueueOnly(first.Destination,events[0])) continue;
                    queued++;
                    var transition=events.Skip(1).FirstOrDefault(e=>!IsQueueOnly(first.Destination,e));
                    if (transition==null) continue;
                    leftQueue++;
                    if (RecallCandidate(post,route,ToItem(events[0],transition)))
                        throw new Exception("First non-queue event exposed as withdrawable.");
                    if (events.Any(e=>e.Status=="完成" || e.Status=="待验收")) progressed++;
                }
            return new { Queued=queued,LeftQueue=leftQueue,Returned=progressed };
        }
    }

    public partial class MainWindow
    {
        // Exercise only the local widgets and decision. No submission, worker or user data.
        private static void CheckGroupFileVersions(string path)
        {
            var file=Path.Combine(path,"recipient-copy.dat");
            var bytes=new byte[]{1,2,3,4};
            File.WriteAllBytes(file,bytes);
            var firstTime=File.GetLastWriteTimeUtc(file);
            string later=Path.Combine(path,"later.dat");
            string replacement=Path.Combine(path,"replacement.dat");
            File.WriteAllBytes(later,bytes);
            File.WriteAllBytes(replacement,new byte[]{9,8,7,6});
            using (var batch=new GroupSendFiles(new[]{ new RequestFileDraft {Name="第一份",SourcePath=file},
                new RequestFileDraft {Name="第二份",SourcePath=later} })) {
                var timestamp=File.GetLastWriteTimeUtc(later);
                var checking=batch.IdentifyAsync(System.Threading.CancellationToken.None);
                File.SetLastWriteTimeUtc(replacement,timestamp);
                File.Replace(replacement,later,null);
                // Both the pinned read and the subsequent content check can detect the change.
                bool rejected=false;
                try {
                    checking.GetAwaiter().GetResult();
                    batch.Seal(path);
                } catch (IOException error) {
                    if (!error.Message.Contains("「第二份」已变化")) throw;
                    rejected=true;
                }
                if (!rejected) throw new Exception("A later file was replaced during initial verification.");
            }
            var drafts=new[] {new RequestFileDraft {Name="附件.dat",SourcePath=file},
                new RequestFileDraft {Name="图片.png",ImageBytes=(byte[])bytes.Clone()}};
            using(var batch=new GroupSendFiles(drafts)) {
                batch.IdentifyAsync(System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                if (Directory.EnumerateFiles(path,".group-*.tmp").Any()) throw new Exception("Early file import.");
                File.WriteAllBytes(file,new byte[]{4,3,2,1});
                File.SetLastWriteTimeUtc(file,firstTime);
                bool refused=false;
                try {batch.Seal(path);} catch(IOException error) {
                    if (!error.Message.Contains("「附件.dat」已变化")) throw;
                    refused=true;
                }
                if(!refused) throw new Exception("Replaced attachment accepted.");
            }
            File.WriteAllBytes(file,bytes);
            using(var batch=new GroupSendFiles(drafts)) {
                batch.IdentifyAsync(System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                if(!batch.Matches(drafts)) throw new Exception("Unmodified files rejected.");
                var copies=batch.Seal(path);
                drafts[1].ImageBytes[0]=0;
                if(batch.Matches(drafts)) throw new Exception("Changed image accepted.");
                foreach(var i in new[]{0,1}) {
                    File.WriteAllBytes(file,new byte[]{(byte)(10+i)});
                    foreach(var copy in copies) using(var stream=new MemoryStream()) {
                        copy.CopyTo(stream);
                        if(!bytes.SequenceEqual(stream.ToArray())) throw new Exception("Attachment changed between recipients.");
                    }
                }
            }
            if (Directory.EnumerateFiles(path,".group-*.tmp").Any()) throw new Exception("Attachment snapshot leaked.");
        }

        private void CheckGroupSend(FrameworkElement surface,string path,TextBox body,params CheckBox[] choices)
        {
            var storage=Path.Combine(path,"undo-preferences");
            Directory.CreateDirectory(storage);
            CheckGroupFileVersions(storage);
            if (GroupSendPolicy.Read(storage)!=10 || GroupSendPolicy.Set(storage,20)!=20 || GroupSendPolicy.Read(storage)!=20)
                throw new Exception("Undo preference did not persist.");
            bool rejected=false;
            try {GroupSendPolicy.Set(storage,0);} catch (ArgumentOutOfRangeException) {rejected=true;}
            if (!rejected || GroupSendPolicy.Read(storage)!=20) throw new Exception("Unexpected send policy.");
            var keyboard=new GroupSendHold(10,true);
            if (keyboard.PressEnter(false,false)) throw new Exception("Enter bypassed file checks.");
            keyboard.StartCountdown();
            if (keyboard.PressEnter(false,false) || keyboard.PressEnter(true,false) || keyboard.Decision.IsCompleted)
                throw new Exception("The initiating Enter released the hold.");
            keyboard.SyncEnter(false);
            if (keyboard.PressEnter(true,false)) throw new Exception("Key repeat accepted after a focus change.");
            keyboard.SyncEnter(false);
            if (keyboard.PressEnter(false,true) || keyboard.Decision.IsCompleted) throw new Exception("Modified Enter released the hold.");
            keyboard.SyncEnter(false);
            if (!keyboard.PressEnter(false,false) || !keyboard.Decision.Result || keyboard.Release() || keyboard.Undo())
                throw new Exception("A second Enter must share the single send decision.");
            var preparing=new GroupSendHold(5,true);
            if (preparing.Expire() || preparing.Release() || preparing.Remaining!=5 || !preparing.Undo())
                throw new Exception("File inspection allowed an early release.");
            preparing.StartCountdown();
            if (preparing.Release() || preparing.Decision.Result) throw new Exception("File inspection released an undone draft.");
            var cancelled=new GroupSendHold(10);
            cancelled.SyncEnter(true);
            if (cancelled.PressEnter(false,false) || !AutomationProperties.GetHelpText(body).Contains("再按一次 Enter"))
                throw new Exception("Missing key-up guard or group keyboard help.");
            if (cancelled.Expire() || !cancelled.Undo() || cancelled.Undo() || cancelled.Release() || cancelled.PressEnter(false,false) || cancelled.Decision.Result)
                throw new Exception("A cancelled hold could be released.");
            var committed=new GroupSendHold(5);
            if (!committed.Release() || committed.Undo() || committed.Release() || !committed.Decision.Result)
                throw new Exception("A released hold was resolved twice.");
            if (!GroupBotControls<Button>(surface).Any(b=>AutomationProperties.GetName(b)=="发送给 2 位") ||
                choices.Any(c=>c.ActualHeight<37 || c.ActualWidth<90 || c.IsChecked!=true || !Equals(c.DataContext,"mention")))
                throw new Exception("Mention, target size or audience count lost.");
            string draft=body.Text;
            var localFiles=new GroupSendFiles(new RequestFileDraft[0]);
            var decision=_groupSendStrip.Confirm(localFiles,10,"测试任务",new[]{"资料分析","独立复核"},true);
            try {
                RenderBotPanel(surface,1200,740,Path.Combine(path,"held.png"));
                var sendNow=GroupBotControls<Button>(surface).Single(b=>AutomationProperties.GetAutomationId(b)=="group-send-now");
                if (sendNow.IsDefault || AutomationProperties.GetAcceleratorKey(sendNow)!="Enter" ||
                    !sendNow.Content.ToString().Contains("Enter") || !_groupSendStrip.Root.Focusable)
                    throw new Exception("Enter must be discoverable and local to the confirmation strip.");
                if (!_groupSendStrip.Waiting || decision.IsCompleted ||
                    !GroupBotControls<TextBlock>(surface).Any(b=>AutomationProperties.GetAutomationId(b)=="group-send-summary" &&
                        b.Text.Contains("资料分析") && b.Text.Contains("独立复核") && b.Text.Contains("Dot")))
                    throw new Exception("Held recipients are not visible.");
                GroupBotControls<Button>(surface).Single(b=>AutomationProperties.GetAutomationId(b)=="group-send-undo")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!decision.IsCompleted || decision.Result || _groupSendStrip.Waiting || draft!=body.Text ||
                    choices.Any(c=>c.IsChecked!=true)) throw new Exception("Undo changed content or audience.");
            } finally { _groupSendStrip.Undo(); localFiles.Dispose(); }
            Console.WriteLine("PASS local send controls, full hit areas, mentions, undo, separate Enter presses, single decision, preferences, sealed files and review length.");
        }
    }
}
