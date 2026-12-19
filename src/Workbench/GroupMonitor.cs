using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace DailyWorkDesk
{
    // Configuration and execution share the same work-scoped contract. The UI
    // passes pinned member identities, never a raw thread or a provider fallback.
    internal sealed partial class GroupMonitor
    {
        private readonly WorkStore store;
        private readonly Coordination coordination;
        private readonly DispatchQueue queue;
        private readonly SharedConversation chat;
        private readonly WorkGroupLedger ledger;
        private readonly GroupMonitorInbox inbox;

        internal GroupMonitor(WorkStore store)
        {
            this.store=store;
            coordination=new Coordination(store);
            queue=new DispatchQueue(store);
            chat=new SharedConversation(store,coordination,queue);
            ledger=new WorkGroupLedger(store.DirectoryPath);
            inbox=new GroupMonitorInbox(store.DirectoryPath);
        }

        internal IEnumerable<string> WorkIds() { return inbox.WorkIds(); }
        internal MonitorGrant Settings(string work) { return inbox.Grant(work); }

        internal object Status(string work)
        {
            var roster=Roster(work);
            var s=Settings(work);
            var p=inbox.Profile(work);
            return new {
                WorkId=work, Enabled=s!=null && s.Enabled, Grant=s==null ? null : s.Id,
                Host=p!=null ? MonitorProfile.Key : null, HostValid=roster.Monitor!=null && (s==null || roster.Valid(s.Host)),
                Agent=p, Followup=s==null ? null : s.FollowupNote,Tracking=s==null ? null : s.TrackedPosts, Advisory=s!=null && s.Members.Length==0,
                roster.Problem, EnabledAt=s==null ? null : s.EnabledAt,
                Group=s!=null && s.Group, AllowTemporaryWhenBusy=s!=null && s.AllowTemporaryWhenBusy,
                Detail=s==null ? "未设置" : s.Note,
                Eligible=roster.Monitor==null ? new MonitorMember[0] : new[]{roster.Monitor},
                Notifications=s==null ? null : s.Members.Select(m=>new {m.Key,m.Name,Valid=roster.Valid(m)}).ToArray(),
                Sources=s==null ? null : s.Watches.Select(w=>new {w.Source.Key,w.Source.Name,w.Note,Valid=roster.Valid(w.Source)}).ToArray(),
                LastPost=s==null ? null : s.LastPost, Active=s==null ? null : s.Active
            };
        }

        internal object Inspect(string work,string post)
        {
            var job=inbox.Job(work,post);
            if(job==null) throw new InvalidDataException("该群没有这条监控记录。");
            return new { job.WorkId,job.Post,job.CreatedAt,job.SourceName,job.UserText,job.PriorText,job.VersionText,
                job.CurrentReply,job.Evidence.Question,job.Evidence.Answer,job.Files,job.PendingFiles,
                job.State,job.Detail,job.Reason,job.Advisory,Monitor=job.Host.Name,job.Review.Ticket,
                job.TemporaryThreadId,job.AllowTemporaryWhenBusy,
                Native=job.NativeAnswer==null ? null : new {job.NativeAnswer.ThreadId,job.NativeAnswer.TurnId,job.NativeAnswer.Model,job.NativeAnswer.Effort},
                Assignments=job.Tasks.Select(t=>new { t.Member.Name,t.Ticket,t.Post,t.Brief,t.State,t.Detail }).ToArray() };
        }

        internal MonitorGrant Configure(string work,string expected,bool group,MonitorMember[] sources,
            MonitorMember[] recipients,string instructions,string keywords,int minutes,bool allowTemporaryWhenBusy)
        {
            var profile=EnsureAgent(work);
            return Enable(work,expected,profile.Member(),group,sources,recipients,instructions,keywords,minutes,allowTemporaryWhenBusy);
        }

        private void StopActive(MonitorGrant grant)
        {
            foreach(var id in grant.Active.ToArray())
            {
                var job=inbox.Job(grant.WorkId,id);
                if(job==null || job.Grant!=grant.Id) continue;
                job.State=GroupMonitorPolicy.Cancelled;
                job.Detail="已停止新通知，已登记的工单仍保留在群里。";
                inbox.Save(job);
                Label(job);
            }
            grant.Active.Clear();
        }

        internal MonitorGrant Disable(string work,string expected)
        {
            return GroupMonitorInbox.Locked(work,()=>{
                var s=Settings(work);
                if(s==null || s.Id!=expected) throw new InvalidDataException("群监控已切换，请重新打开设置。");
                s.Enabled=false;
                s.Note="已暂停，不再发出新通知。";
                inbox.Save(s);
                StopActive(s);
                inbox.Save(s);
                return s;
            });
        }

        internal MonitorGrant Enable(string work,string expected,MonitorMember host,bool group,MonitorMember[] sources,
            MonitorMember[] recipients,string instructions,string keywords,int minutes,bool allowTemporaryWhenBusy=false)
        {
            var grant=new MonitorGrant { WorkId=work,Id=Guid.NewGuid().ToString("N"),Host=host,Group=group,
                AllowTemporaryWhenBusy=allowTemporaryWhenBusy,
                Enabled=true,Members=recipients,Instructions=(instructions ?? "").Trim(),Keywords=(keywords ?? "").Trim(),
                FollowupMinutes=minutes, Note=GroupMonitorPolicy.Ready,
                Watches=sources.Select(s=>new MonitorWatch { Source=s,Note="首次连通后从当时开始" }).ToArray() };
            GroupMonitorPolicy.Check(Roster(work),grant);
            var preserved=GroupMonitorInbox.Locked(work,()=>{
                var prior=Settings(work);
                if((prior==null ? null : prior.Id)!=expected) throw new InvalidDataException("群监控设置已更新，请重新打开。");
                if(!MonitorSessionPolicy.SameScope(prior,grant)) return null;
                if(prior.AllowTemporaryWhenBusy!=allowTemporaryWhenBusy)
                {
                    prior.AllowTemporaryWhenBusy=allowTemporaryWhenBusy;
                    inbox.Save(prior);
                }
                return prior;
            });
            if(preserved!=null) return preserved;
            // A new setting never inherits another monitor's cursor or decisions.
            // Establish available baselines during setup. A disconnected source
            // starts at its first healthy read, independently of the other ones.
            var anchors=grant.Watches.Select(w=>Task.Run(()=>{
                try { return Probe(work,w.Source); }
                catch(Exception ex) { Program.LogRuntimeFailure(ex);return null; }
            })).ToArray();
            if(anchors.Length!=0) Task.WaitAll(anchors,GroupMonitorPolicy.BaselineBudget);
            for(int i=0;i<anchors.Length;i++)
            {
                var watch=grant.Watches[i];
                if(!anchors[i].IsCompleted || anchors[i].Result==null) continue;
                var anchor=anchors[i].Result;
                if(anchor.Provider!=watch.Source.Provider || anchor.Target!=watch.Source.Target) continue;
                watch.Cursor=anchor.Question;
                watch.Note="已建立起点";
            }
            return GroupMonitorInbox.Locked(work,()=>{
                var prior=Settings(work);
                if((prior==null ? null : prior.Id)!=expected) throw new InvalidDataException("群监控设置已更新，请重新打开。");
                GroupMonitorPolicy.Check(Roster(work),grant);
                if(prior!=null && prior.Enabled)
                {
                    prior.Enabled=false;
                    inbox.Save(prior);
                    StopActive(prior);
                }
                grant.EnabledAt=WorkStore.Now.ToString("o");
                inbox.Save(grant);
                return grant;
            });
        }

        // A new grant replaces earlier permissions. No reply, restart or stale
        // worker can revive a disabled grant.
        private MonitorGrant Current(MonitorGrant snapshot)
        {
            var now=Settings(snapshot.WorkId);
            return now!=null && now.Enabled && now.Id==snapshot.Id && snapshot.Host.Matches(now.Host) ? now : null;
        }

        private static bool AlreadySent(MonitorMember member,MonitorMember[] sent)
        {
            return sent.Any(s=>member.Key==s.Key || String.Equals(s.Target,member.Target,StringComparison.OrdinalIgnoreCase));
        }

        private void Offer(MonitorGrant grant,MonitorObservation e,string caption,string[] exclude)
        {
            string work=grant.WorkId;
            string post=GroupMonitorPolicy.Id(work,e.Target,e.Question);
            if(!GroupMonitorEvidence.CanReview(e,grant.Keywords) || e.WorkId!=work || e.Grant!=grant.Id ||
                e.Seal!=GroupMonitorEvidence.Seal(e) || inbox.Job(work,post)!=null) return;
            var roster=Roster(work);
            if(roster.Problem!=null || !roster.Valid(grant.Host)) return;
            var engaged=roster.Members.Where(m=>exclude.Contains(m.Key) || m.Key==grant.Host.Key || m.Target==e.Target).ToArray();
            var advise=grant.Members.Length==0 || GroupMonitorPolicy.Qualified(e.UserText);
            var job=new MonitorJob { WorkId=work,Grant=grant.Id,Post=post,Host=grant.Host,Evidence=e,Advisory=advise,
                AllowTemporaryWhenBusy=grant.AllowTemporaryWhenBusy,
                Group=e.Provider==GroupMonitorPolicy.Group,Exclude=exclude,UserText=e.UserText,PriorText=e.PriorText,
                VersionText=e.VersionText,CurrentReply=e.CurrentReply,SourceName=caption,
                CreatedAt=WorkStore.Now.ToString("o"),ReviewId=Guid.NewGuid().ToString("N"),
                Candidates=(advise ? roster.Members : grant.Members).Where(m=>roster.Valid(m) && !AlreadySent(m,engaged)).ToArray(),
                State=GroupMonitorPolicy.Decide,Tasks=new MonitorLeg[0],Files=new string[0],PendingFiles=new string[0] };
            if(e.Provider=="Gemini")
            {
                var source=chat.SourceForTarget(work,e.Provider,e.Target);
                var basis=source==null || source.Messages==null ? null : source.Messages.SingleOrDefault(m=>
                    m.Id==(GroupMonitorPolicy.Confirmed(e.UserText) ? e.Answer : e.Response) && m.Thread==e.Target &&
                    m.VerifiedGeminiReply && m.Text==(GroupMonitorPolicy.Confirmed(e.UserText) ? e.VersionText : e.CurrentReply));
                if(basis!=null)
                {
                    job.Files=(basis.LocalGeminiFiles ?? new string[0]).Where(File.Exists).ToArray();
                    job.PendingFiles=basis.GeminiPendingFiles ?? new string[0];
                }
            }
            job.Review=new MonitorLeg { Member=grant.Host, Post=job.Post, State="待判断" };
            // An assigned group still needs independent oversight even if no spare recipient is available.
            if(GroupMonitorPolicy.NoDelegation(job.UserText)) job.Candidates=new MonitorMember[0];
            if(job.Candidates.Length==0) job.Advisory=true;
            try { job.Prompt=GroupMonitorDecision.Prompt(job,grant); }
            catch(InvalidDataException x) { job.State=GroupMonitorPolicy.Review;job.Detail=x.Message; }
            GroupMonitorInbox.Locked(work,()=>{
                var s=Current(grant);
                if(s==null || inbox.Job(work,post)!=null) return false;
                job.AllowTemporaryWhenBusy=s.AllowTemporaryWhenBusy;
                inbox.Save(job);
                if(job.State==GroupMonitorPolicy.Decide) s.Active.Add(post);
                s.LastPost=post;
                s.Note=caption+" · "+(job.Detail ?? job.State);
                inbox.Save(s);
                return true;
            });
        }

        private void Note(MonitorGrant grant,string message)
        {
            GroupMonitorInbox.Locked(grant.WorkId,()=>{
                var current=Current(grant);
                if(current==null || current.Note==message) return false;
                current.Note=message;
                inbox.Save(current);
                return true;
            });
        }

        // Separate jobs for each feed and each open order. A slow browser or a
        // busy recipient must not delay any of the other conversations.
        internal void Schedule(string work,Action<string,Action> schedule)
        {
            var grant=Settings(work);
            if(grant==null || !grant.Enabled || store.IsDemo) return;
            string scope=work+"|"+grant.Id+"|";
            var roster=Roster(work);
            if(roster.Problem!=null)
            {
                Disable(work,grant.Id);
                return;
            }
            if(grant.Host.Key!=MonitorProfile.Key)
            {
                schedule(scope+"migrate",()=>{
                    try { Provision(work,false); }
                    catch(Exception x) { Note(grant,"独立监控待核对 · "+GroupMonitorPolicy.Clip(x.Message,130)); }
                });
                return;
            }
            if(!roster.Valid(grant.Host)) { Note(grant,"独立监控需核对，未转交给成员。"); return; }
            if(grant.Group) schedule(scope+"group",()=>{
                try { InspectGroup(grant); }
                catch(Exception x) { Note(grant,"群消息待核对 · "+GroupMonitorPolicy.Clip(x.Message,140)); }
            });
            foreach(var watch in grant.Watches)
                schedule(scope+"watch|"+watch.Source.Key,()=>{
                    try { InspectWatch(grant,watch); }
                    catch(Exception x) { NoteWatch(grant,watch,"待核对 · "+GroupMonitorPolicy.Clip(x.Message,100)); }
                });
            bool deciding=false;
            foreach(var post in grant.Active)
            {
                var next=inbox.Job(work,post);
                if(next!=null && next.State==GroupMonitorPolicy.Decide && next.NativeAnswer==null)
                {
                    if(deciding) continue;
                    deciding=true;
                }
                schedule(scope+"order|"+post,()=>{
                    try
                    {
                        var job=inbox.Job(grant.WorkId,post);
                        if(job!=null && job.Grant==grant.Id) Advance(grant,job);
                        else Note(grant,"监控记录与本群不一致，请核对。");
                    }
                    catch(Exception x) { Note(grant,"监控待核对 · "+GroupMonitorPolicy.Clip(x.Message,140)); }
                });
            }
        }
    }
}
