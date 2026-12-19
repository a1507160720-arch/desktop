using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DailyWorkDesk
{
    // One private Codex identity per work. Provisioning does not authorize a source or a recipient.
    internal sealed class MonitorProfile
    {
        internal const string Key="isolated-monitor";
        public string WorkId,ThreadId,Title,VerifiedAt;
        public string Model="gpt-6.3-astra", Effort="high";
        public int DecisionSeconds=240;
        internal void Check(string work)
        {
            Guid id;
            if(WorkId!=work || !GroupMonitorPolicy.WorkKey.IsMatch(work ?? "") ||
                String.IsNullOrWhiteSpace(Title) || !Title.StartsWith("群监控 · ",StringComparison.Ordinal) ||
                (ThreadId!=null && (!Guid.TryParseExact(ThreadId,"D",out id) || id==Guid.Empty)) ||
                (ThreadId==null && VerifiedAt!=null) ||
                !System.Text.RegularExpressions.Regex.IsMatch(Model ?? "",@"\Agpt-[0-9][a-z0-9.\-]{1,48}\z") ||
                !new[]{"low","medium","high","xhigh"}.Contains(Effort) || DecisionSeconds<30 || DecisionSeconds>1800)
                throw new InvalidDataException("该群独立监控配置无效，请核对会话、模型和推理强度。");
        }
        internal MonitorMember Member()
        {
            if(VerifiedAt==null) return null;
            return new MonitorMember { Key=Key,Provider="Codex",Name="独立 Codex",Role="本群监控判断",
                Target="codex://threads/"+ThreadId };
        }
        internal string Caption { get { return Model+" · "+(Effort=="high" ? "高推理" : Effort); } }
    }

    internal sealed class MonitorAnswer
    {
        public string ThreadId,TurnId,Model,Effort,Text,PromptDigest;
    }

    // Persist the reservation BEFORE turn/start. A caller recovering a reservation may only read it.
    internal interface IMonitorDecider
    {
        void VerifyIdentity(MonitorProfile profile);
        void Provision(MonitorProfile profile,Action<string> reserve);
        MonitorAnswer Decide(MonitorProfile profile,MonitorJob job,Action<string> reserve,Action<string> started);
    }

    internal sealed partial class GroupMonitorInbox
    {
        private string ProfilePath(string work)
        {
            if(!GroupMonitorPolicy.WorkKey.IsMatch(work ?? "")) throw new InvalidDataException("群编号无效。");
            return Path.Combine(root,"profiles",work+".json");
        }
        internal MonitorProfile Profile(string work)
        {
            var value=Read<MonitorProfile>(ProfilePath(work));
            if(value!=null) value.Check(work);
            return value;
        }
        internal void SaveProfile(MonitorProfile value)
        {
            value.Check(value.WorkId);
            Save(ProfilePath(value.WorkId),value);
        }
        internal IEnumerable<MonitorProfile> Profiles()
        {
            var folder=Path.Combine(root,"profiles");
            if(!Directory.Exists(folder)) yield break;
            foreach(var path in Directory.GetFiles(folder,"*.json"))
            {
                var row=Profile(Path.GetFileNameWithoutExtension(path));
                if(row!=null && row.ThreadId!=null) yield return row;
            }
        }
        internal bool Reserved(string id)
        {
            return Profiles().Any(p=>String.Equals(p.ThreadId,id,StringComparison.OrdinalIgnoreCase));
        }
        internal static T WithAgent<T>(string work,Func<T> action)
        {
            using(var gate=new Mutex(false,@"Local\DailyWorkDesk.MonitorCodex."+DispatchQueue.DotHash(work)))
            {
                try { if(!gate.WaitOne(0)) throw new IOException("本群独立监控正忙，保留原判断队列。"); }
                catch(AbandonedMutexException) { }
                try { return action(); }
                finally { gate.ReleaseMutex(); }
            }
        }
    }

    internal sealed partial class GroupMonitor
    {
        private IMonitorDecider Decider()
        {
            return new MonitorCodexClient(coordination.Route(),store.DirectoryPath);
        }

        // Check against the execution routes again immediately before each native invocation.
        private void Exclusive(MonitorProfile profile)
        {
            var thread=profile.ThreadId;
            var routes=coordination.Route();
            var botStore=new WorkBots(store.DirectoryPath,null);
            var wake=CodexDotDesktopWorker.Read(store);
            Func<string,bool> same=id=>String.Equals(id,thread,StringComparison.OrdinalIgnoreCase);
            if(thread==null || routes==null || same(routes.ThreadId) || (wake!=null && same(wake.ThreadId)) ||
                (routes.WorkRoutes!=null && routes.WorkRoutes.Values.Any(b=>b!=null && same(b.CodexThreadId))) ||
                inbox.Profiles().Any(p=>p.WorkId!=profile.WorkId && same(p.ThreadId)) ||
                chat.ActiveMonitorThreads().Any(same) ||
                store.Read(WorkStore.Now.Date).Work.Any(w=>botStore.Read(w.WorkId).Roles.Any(b=>same(b.ThreadId))))
                throw new InvalidDataException("独立监控与现有会话冲突，未向任何工作对话投递。");
        }

        private MonitorProfile VerifyAgent(string work,MonitorProfile profile)
        {
            if(store.IsDemo || profile==null || profile.ThreadId==null || String.IsNullOrWhiteSpace(profile.VerifiedAt))
                throw new InvalidDataException("群监控尚未完成首次验证。");
            profile.Check(work);
            Exclusive(profile);
            Decider().VerifyIdentity(profile);
            var latest=inbox.Profile(work);
            if(latest==null || !profile.Member().Matches(latest.Member()) || latest.Title!=profile.Title)
                throw new InvalidDataException("群监控绑定已变化，请重新打开设置。");
            Exclusive(latest);
            return latest;
        }

        internal object CheckAgent(string work)
        {
            var profile=VerifyAgent(work,inbox.Profile(work));
            return new { profile.WorkId,profile.ThreadId,profile.Title,IdentityVerified=true,
                profile.Model,profile.Effort,WriteAccessRequested=false };
        }

        internal object SetTemporaryPolicy(string work,string grantId,string threadId,bool enabled)
        {
            var profile=VerifyAgent(work,inbox.Profile(work));
            GroupMonitorInbox.Locked(work,()=>{
                var current=Settings(work);
                if(current==null || !current.Enabled || current.Id!=grantId || profile.ThreadId!=threadId ||
                    !current.Host.Matches(profile.Member()) || !Roster(work).Valid(current.Host))
                    throw new InvalidDataException("本群授权或监控会话已变化，未更新占用处理设置。");
                if(current.AllowTemporaryWhenBusy==enabled) return false;
                current.AllowTemporaryWhenBusy=enabled;
                inbox.Save(current);
                return true;
            });
            return Status(work);
        }

        internal MonitorProfile EnsureAgent(string work)
        {
            if(store.IsDemo) throw new InvalidDataException("演示群不创建实际监控会话。");
            // Updating a verified binding is a metadata read, not a new writer.
            var existing=inbox.Profile(work);
            if(existing!=null && existing.VerifiedAt!=null) return VerifyAgent(work,existing);
            return GroupMonitorInbox.WithAgent(work,()=>{
                var title=chat.Work(work).Title;
                var profile=inbox.Profile(work) ?? new MonitorProfile { WorkId=work,
                    Title="群监控 · "+GroupMonitorPolicy.Clip(title,90)+" · "+GroupMonitorPolicy.Hash(work).Substring(0,8) };
                profile.Check(work);
                if(profile.VerifiedAt!=null) return VerifyAgent(work,profile);
                if(profile.ThreadId!=null) Exclusive(profile);
                Decider().Provision(profile,id=>{
                    profile.ThreadId=id;
                    // Keep the native ID even if another group's profile cannot yet be read.
                    // VerifiedAt remains null and no judgment can run until the independent checks pass.
                    inbox.SaveProfile(profile);
                    Exclusive(profile);
                });
                Exclusive(profile);
                profile.VerifiedAt=WorkStore.Now.ToString("o");
                inbox.SaveProfile(profile);
                return profile;
            });
        }

        internal object Provision(string work,bool observeGroup)
        {
            var profile=EnsureAgent(work);
            GroupMonitorInbox.Locked(work,()=>{
                var grant=Settings(work);
                if(grant==null)
                {
                    if(!observeGroup || Roster(work).Problem!=null) return false;
                    grant=new MonitorGrant { WorkId=work,Id=Guid.NewGuid().ToString("N"),Enabled=true,Group=true,
                        EnabledAt=WorkStore.Now.ToString("o"),Host=profile.Member(),Note="仅本群新帖 · 只给建议",
                        Instructions="",Keywords="",Members=new MonitorMember[0],Watches=new MonitorWatch[0],FollowupMinutes=GroupMonitorPolicy.DefaultMinutes };
                    GroupMonitorPolicy.Check(Roster(work),grant);
                    inbox.Save(grant);
                    return true;
                }
                if(grant.Host.Matches(profile.Member())) return false;
                if(grant.Host.Key==MonitorProfile.Key) throw new InvalidDataException("独立监控会话已变化，旧授权不会转移。");
                // Preserve the cursor, grant, and already registered tasks. Never replay an old judgment.
                foreach(var post in grant.Active.ToArray())
                {
                    var job=inbox.Job(work,post);
                    if(job==null || job.Grant!=grant.Id || job.State==GroupMonitorPolicy.Watching) continue;
                    if(job.Tasks.Any(t=>t.Staged))
                    {
                        job.State=GroupMonitorPolicy.Watching;
                        job.Detail="继续核对原成员回执，未重新分派。";
                    }
                    else
                    {
                        job.State=GroupMonitorPolicy.Review;
                        job.Detail="旧判断已隔离，原工作继续，未重新投递。";
                        grant.Active.Remove(post);
                    }
                    inbox.Save(job);
                    Label(job);
                }
                grant.Host=profile.Member();
                grant.Note="已隔离监控 · 保留原监听范围和进度";
                inbox.Save(grant);
                return true;
            });
            return Status(work);
        }
    }
}
