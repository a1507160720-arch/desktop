using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace DailyWorkDesk
{
    internal sealed partial class GroupMonitor
    {
        private static string Members(IEnumerable<MonitorLeg> legs)
        {
            return String.Join("、",legs.Select(t=>t.Member.Name));
        }

        private void SaveState(MonitorGrant settings,MonitorJob job,string state,string detail,bool finished)
        {
            if(job.State==state && job.Detail==detail && !finished) return;
            job.State=state;
            job.Detail=detail;
            job.CheckedAt=WorkStore.Now.ToString("o");
            if(finished) settings.Active.Remove(job.Post);
            settings.LastPost=job.Post;
            settings.Note=state+" · "+detail;
            inbox.Save(job);
            inbox.Save(settings);
            Label(job);
        }

        private void Update(MonitorGrant grant,MonitorJob job,Action<MonitorGrant> apply)
        {
            GroupMonitorInbox.Locked(job.WorkId,()=>{
                var current=Current(grant);
                if(current==null || job.Grant!=current.Id || !current.Active.Contains(job.Post)) return false;
                var saved=inbox.Job(job.WorkId,job.Post);
                if(saved==null || saved.ReviewId!=job.ReviewId || saved.Grant!=current.Id || saved.CheckedAt!=job.CheckedAt) return false;
                apply(current);
                return true;
            });
        }

        private void CheckBeforePosting(MonitorGrant current,MonitorJob job,MonitorLeg[] legs)
        {
            var roster=Roster(job.WorkId);
            if(roster.Problem!=null || !roster.Valid(current.Host) || !current.Host.Matches(job.Host))
                throw new InvalidDataException("监控成员或群状态已变化，停止本轮。");
            if(job.Group ? !current.Group : !current.Watches.Any(w=>w.Source.Target==job.Evidence.Target &&
                w.Source.Provider==job.Evidence.Provider && roster.Valid(w.Source)))
                throw new InvalidDataException("监听来源已经变化。");
            if(job.Evidence.Grant!=current.Id || job.Evidence.WorkId!=current.WorkId ||
                job.Evidence.Seal!=GroupMonitorEvidence.Seal(job.Evidence) ||
                !GroupMonitorEvidence.CanReview(job.Evidence,current.Keywords))
                throw new InvalidDataException("本群的原始交流无法核实。");
            foreach(var leg in legs)
            {
                if(leg==job.Review || job.Advisory || GroupMonitorPolicy.NoDelegation(job.Evidence.UserText) ||
                    !roster.Valid(leg.Member) ||
                    !current.Members.Any(m=>m.Matches(leg.Member)) || job.Exclude.Contains(leg.Member.Key) ||
                    leg.Member.Key==job.Host.Key || leg.Member.Target==job.Evidence.Target)
                    throw new InvalidDataException("成员或绑定有变动，未改派。请重新设置。");
                BuildPost(job,leg);
            }
        }

        private void RecordDecision(MonitorGrant grant,MonitorJob job,Action<MonitorGrant> record,string detail)
        {
            bool recorded=false;
            Update(grant,job,current=>{
                CheckBeforePosting(current,job,new MonitorLeg[0]);
                record(current);
                job.State=GroupMonitorPolicy.Decide;
                job.Detail=detail;
                job.CheckedAt=WorkStore.Now.ToString("o");
                current.LastPost=job.Post;
                current.Note=detail;
                inbox.Save(job);
                inbox.Save(current);
                Label(job);
                recorded=true;
            });
            if(!recorded) throw new InvalidDataException("监控授权或判断已变化，未登记新分工。");
        }

        private string DecisionText(MonitorJob job)
        {
            var answer=job.NativeAnswer;
            var profile=inbox.Profile(job.WorkId);
            if(!MonitorSessionPolicy.Matches(profile,job))
                throw new InvalidDataException("独立监控的原生回执不匹配，仅本次判断待核对。");
            return answer.Text;
        }

        private void ReviewOrNotify(MonitorGrant grant,MonitorJob job)
        {
            if(job.Host.Key!=MonitorProfile.Key || !grant.Host.Matches(job.Host))
                throw new InvalidDataException("旧监控不能进入执行成员对话。");
            if(job.NativeAnswer==null)
            {
                if(job.TemporaryThreadId!=null)
                    throw new InvalidDataException("临时只读判断已登记，未留有完整回执。请核对本条，未再次提交。");
                if(!job.Review.Staged) VerifySource(grant,job);
                GroupMonitorInbox.WithAgent(job.WorkId,()=>{
                    var profile=inbox.Profile(job.WorkId);
                    if(profile==null || !job.Host.Matches(profile.Member()))
                        throw new InvalidDataException("独立监控会话变化。");
                    Exclusive(profile);
                    var answer=Decider().Decide(profile,job,
                        temporary=>RecordDecision(grant,job,current=>MonitorSessionPolicy.Reserve(profile,current,job,temporary),
                            (temporary==null ? "已登记独立判断 · " : "原会话被占用，已登记临时只读判断 · ")+profile.Caption),
                        id=>RecordDecision(grant,job,current=>{job.Review.Ticket=id;job.Review.State="判断中";},
                            "独立 Codex 判断中 · "+profile.Caption));
                    RecordDecision(grant,job,current=>{
                        job.NativeAnswer=answer;
                        if(job.Review.Ticket==null) job.Review.Ticket=answer.TurnId;
                        if(!MonitorSessionPolicy.Matches(profile,job))
                            throw new InvalidDataException("独立监控回执与登记的会话或回合不匹配。");
                        job.Review.State=GroupMonitorPolicy.Done;
                    },"已读回独立判断");
                    return true;
                });
            }
            var text=DecisionText(job);
            var result=GroupMonitorDecision.Parse(job,text);
            job.Reason=result.Reason;
            if(result.Action!="notify" || job.Advisory)
            {
                string state=result.Action=="ask" ? GroupMonitorPolicy.Review :
                    result.Action=="notify" ? "建议跟进" : GroupMonitorPolicy.NoAction;
                string note=result.Action=="notify" ? String.Join("\n",result.Tasks.Select(t=>t.Member.Name+" · "+t.Brief)) :
                    result.Action=="ask" ? "请核对上述问题。" : "本条不增派，原任务继续。";
                Update(grant,job,s=>SaveState(s,job,state,note,true));
                return;
            }
            var digest=GroupMonitorPolicy.Hash(job.Review.Ticket,text);
            if(job.DecisionDigest!=null && digest!=job.DecisionDigest)
                throw new InvalidDataException("监控判断发生变化，停止未发出的通知。");
            if(job.DecisionDigest==null)
            {
                job.DecisionDigest=digest;
                job.Tasks=result.Tasks;
            }
            else if(!job.Tasks.Select(t=>new {t.Member.Key,t.Brief}).SequenceEqual(result.Tasks.Select(t=>new {t.Member.Key,t.Brief})))
                throw new InvalidDataException("分工和已核实的监控判断不一致。");
            VerifySource(grant,job);
            var pending=new List<Action>();
            try
            {
                Update(grant,job,current=>{
                    var legs=job.Tasks;
                    CheckBeforePosting(current,job,legs);
                    if(job.DecisionDigest!=GroupMonitorPolicy.Hash(job.Review.Ticket,DecisionText(job)))
                        throw new InvalidDataException("监控回执已经变化。");
                    SaveState(current,job,GroupMonitorPolicy.Sending,"准备通知 "+Members(legs),false);
                    foreach(var leg in legs)
                    {
                        if(leg.Stopped) continue;
                        try
                        {
                            var notify=Stage(job,leg);
                            if(notify!=null) pending.Add(notify);
                        }
                        catch(Exception x)
                        {
                            leg.Stopped=!leg.Staged;
                            leg.Detail=GroupMonitorPolicy.Clip(x.Message,150);
                            inbox.Save(job);
                        }
                    }
                    var ok=legs.Where(t=>t.Staged).ToArray();
                    string detail=ok.Length==0 ? "没有已核实的登记。" : "已登记 "+Members(ok)+"，等待各自回复。";
                    SaveState(current,job,ok.Length==0 ? GroupMonitorPolicy.Review : GroupMonitorPolicy.Watching,
                        detail+Exceptions(legs),ok.Length==0);
                });
            }
            finally
            {
                Parallel.ForEach(pending,notify=>{
                    try { notify(); }
                    catch(Exception x) { Note(grant,"工单已登记，通知待核对 · "+GroupMonitorPolicy.Clip(x.Message,140)); }
                });
            }
        }

        internal static string Exceptions(IEnumerable<MonitorLeg> legs)
        {
            var failures=legs.Where(t=>t.Stopped || !t.Staged || !String.IsNullOrEmpty(t.Detail))
                .Select(t=>t.Member.Name+"（"+(t.Detail ?? t.State)+"）").ToArray();
            return failures.Length==0 ? "" : " 需核对 "+String.Join("、",failures)+"。";
        }

        private void Waiting(MonitorGrant grant,MonitorJob job,string detail)
        {
            DateTimeOffset start=DateTimeOffset.Parse(job.CreatedAt);
            if(job.State==GroupMonitorPolicy.Watching && job.Tasks.Any(t=>t.Staged))
                start=job.Tasks.Where(t=>t.Staged).Select(t=>DateTimeOffset.Parse(ledger.ReadPost(job.WorkId,t.Post).CreatedAt)).Max();
            if(WorkStore.Now-start>=TimeSpan.FromMinutes(grant.FollowupMinutes))
            {
                var waiting=job.Tasks.Where(t=>t.Staged && !t.Stopped && t.State!=GroupMonitorPolicy.Done).ToArray();
                detail+=" · 需核对"+(waiting.Length==0 ? "独立判断回执" : Members(waiting)+"的原帖、送达及进展")+"，未重复通知";
                if(job.State==GroupMonitorPolicy.Decide && job.NativeAnswer==null &&
                    WorkStore.Now-start>TimeSpan.FromSeconds(Math.Max(grant.FollowupMinutes*60,inbox.Profile(job.WorkId).DecisionSeconds)))
                {
                    Update(grant,job,s=>SaveState(s,job,GroupMonitorPolicy.Review,detail,true));
                    return;
                }
            }
            Update(grant,job,s=>SaveState(s,job,job.State,detail,false));
        }

        private void Advance(MonitorGrant grant,MonitorJob job)
        {
            try
            {
                if(job.State==GroupMonitorPolicy.Watching)
                {
                    var missing=new List<MonitorLeg>();
                    var returned=new List<MonitorLeg>();
                    foreach(var task in job.Tasks.Where(t=>t.Staged && !t.Stopped))
                    {
                        try
                        {
                            if(String.IsNullOrWhiteSpace(Receipt(job,task))) missing.Add(task);
                            else { task.State=GroupMonitorPolicy.Done;task.Detail=null;returned.Add(task); }
                        }
                        catch(InvalidDataException x)
                        {
                            task.Detail=GroupMonitorPolicy.Clip(x.Message,150);
                            task.Stopped=true;
                        }
                    }
                    var problems=Exceptions(job.Tasks);
                    if(missing.Count==0)
                        Update(grant,job,s=>SaveState(s,job,problems.Length==0 ? GroupMonitorPolicy.Done : GroupMonitorPolicy.Review,
                            (returned.Count==0 ? "没有已核实的回复。" : Members(returned)+" 已回复，请查看原帖。")+problems,true));
                    else Waiting(grant,job,"已收到 "+returned.Count+"/"+job.Tasks.Length+" 份回复 · 等待 "+Members(missing)+problems);
                    return;
                }
                if(job.State==GroupMonitorPolicy.Decide || job.State==GroupMonitorPolicy.Sending)
                    ReviewOrNotify(grant,job);
                else Update(grant,job,s=>SaveState(s,job,job.State,job.Detail,true));
            }
            catch(InvalidDataException x)
            {
                Update(grant,job,s=>SaveState(s,job,GroupMonitorPolicy.Review,GroupMonitorPolicy.Clip(x.Message,180),true));
            }
            catch(IOException x)
            {
                if(job.TemporaryThreadId!=null && job.NativeAnswer==null)
                {
                    Update(grant,job,s=>SaveState(s,job,GroupMonitorPolicy.Review,"临时只读判断中断，未重复提交。"+
                        GroupMonitorPolicy.Clip(x.Message,130),true));
                    return;
                }
                Waiting(grant,job,"等待核对 · "+GroupMonitorPolicy.Clip(x.Message,150));
            }
        }
    }
}
