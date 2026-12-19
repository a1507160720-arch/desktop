using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;

namespace DailyWorkDesk
{
    internal sealed partial class GroupMonitor
    {
        internal MonitorRoster Roster(string work)
        {
            var item=chat.Work(work);
            var binding=chat.Binding(work);
            var bots=new WorkBots(store.DirectoryPath,null).Read(work);
            Func<string,string> primary=p=>{
                if(p=="Dot") return "task-dot:"+work;
                var contact=binding.Contacts.SingleOrDefault(c=>c.Agent==p);
                return contact!=null && contact.Dedicated && chat.CanCollect(work,contact) ? contact.Target : null;
            };
            var members=TaskGroupMember.ListFor(work,item.Title,bots,primary).Where(m=>m.Available)
                .Select(m=>new MonitorMember { Key=m.Key, Name=m.Name,Provider=m.Provider,Role=m.Role,
                    Target=m.IsRole ? bots.Find(m.Key).Target : primary(m.Provider) })
                .Where(m=>!String.IsNullOrEmpty(m.Target)).ToArray();
            var profile=inbox.Profile(work);
            return new MonitorRoster { WorkId=work,Title=item.Title,Members=members,
                Monitor=profile==null ? null : profile.Member(),
                Problem=store.IsDemo ? "演示群不启动真实通知。" :
                    new[]{"暂停","完成","受阻"}.Contains(item.Status) ? "本工作当前"+item.Status+"，暂停新通知。" : null };
        }
        internal static bool CanWatch(MonitorMember source)
        {
            return source!=null && (source.Provider=="Codex" || source.Provider=="WorkBuddy" || source.Web);
        }

        private MonitorObservation Probe(string work,MonitorMember source)
        {
            if(!CanWatch(source) || !GroupMonitorPolicy.SourceBound(store,chat,work,source)) return null;
            if(source.Provider=="WorkBuddy" && !chat.WorkBuddyListeningEnabled(work)) return null;
            return new ConversationWorker(store).ProbeMonitor(work,source);
        }

        private bool IsRelay(string work,MonitorObservation e)
        {
            if(e.Echo || GroupMonitorPolicy.SystemText(e.UserText)) return true;
            if(e.Provider=="Gemini")
            {
                var state=chat.GeminiFirstState(work);
                if(state.DotExecutionSources.Contains(e.Question) || state.BatchSources.Contains(e.Question) ||
                    state.PendingSidecarSources.Contains(e.Question) || state.SidecarReplies.Any(r=>new[]{r.NativeId,r.ClickNativeId}.Any(n=>!String.IsNullOrEmpty(n) &&
                    SharedConversation.NativeId("Gemini",e.Target,n)==e.Question))) return true;
            }
            if(e.Provider=="Codex") return false;
            var requests=queue.Read().Where(r=>r.WorkId==work && r.Destination==e.Provider && r.Target==e.Target);
            DateTimeOffset now=WorkStore.Now;
            return requests.Any(r=>{
                var native=e.Provider=="Gemini" ? r.GeminiQuestionReceipt : e.Provider=="WorkBuddy" ? r.WorkBuddyNativeQuestionId : null;
                if(!String.IsNullOrEmpty(native)) return SharedConversation.NativeId(e.Provider,e.Target,native)==e.Question;
                DateTimeOffset sent;
                return GroupMonitorPolicy.EchoBody(e.Provider,r.Body,e.UserText) && (r.State==DispatchQueue.Pending || r.State=="处理中" ||
                    DateTimeOffset.TryParse(r.UpdatedAt,out sent) && now-sent<GroupMonitorPolicy.EchoWindow);
            });
        }
        private static bool Manual(GroupPost post)
        {
            return post.UserSentAt!=null && post.MonitorRoot==null && post.LoopRootPostId==null && post.Deliveries!=null &&
                post.Deliveries.Length!=0 && post.Deliveries.All(d=>d.State!=null && d.State.StartsWith("已登记",StringComparison.Ordinal) && d.Ticket!=null);
        }
        private MonitorObservation GroupSource(string work,GroupPost post,IList<GroupPost> posts)
        {
            if(!Manual(post) || GroupMonitorPolicy.SystemText(post.Body)) return null;
            var accepted=WorkGroupLedger.ReadScopedTickets(work,post.Deliveries.Select(d=>d.Ticket),queue,coordination);
            if(post.Deliveries.Any(d=>{
                var t=accepted.SingleOrDefault(row=>row.Id==d.Ticket);
                return !WorkGroupLedger.MatchesTicket(post,d,t) || t.State=="已取消" || GroupMonitorPolicy.Normalize(t.Body)!=GroupMonitorPolicy.Normalize(post.Body);
            })) throw new InvalidDataException("群聊原帖已撤回或收件记录不匹配，停止新分工。");
            var e=new MonitorObservation { WorkId=work,Target="group:"+work,Provider=GroupMonitorPolicy.Group,
                Question=post.Id,UserText=post.Body,NativeAt=post.UserSentAt,CheckedAt=WorkStore.Now.ToString("o") };
            if(GroupMonitorPolicy.Confirmed(post.Body))
            {
                var prev=posts.Where(p=>p.MonitorRoot==null && p.LoopRootPostId==null &&
                    String.CompareOrdinal(p.CreatedAt,post.CreatedAt)<0).OrderByDescending(p=>p.CreatedAt).FirstOrDefault();
                if(prev==null) return null;
                var timeline=chat.Timeline(work,false);
                var tickets=WorkGroupLedger.ReadScopedTickets(work,prev.Deliveries.Select(d=>d.Ticket),queue,coordination);
                DateTimeOffset sent=DateTimeOffset.Parse(post.UserSentAt);
                var replies=prev.Deliveries.SelectMany(d=>timeline.Where(r=>{
                    DateTimeOffset time;
                    return WorkGroupLedger.MayDisplayReply(prev,d,tickets.SingleOrDefault(t=>t.Id==d.Ticket),r) &&
                        DateTimeOffset.TryParse(r.RecordedAt,out time) && time<=sent && !GroupMonitorPolicy.SystemText(r.Text);
                })).OrderByDescending(r=>r.RecordedAt).ToArray();
                if(replies.Length==0) return null;
                e.Previous=prev.Id;e.PriorText=prev.Body;e.Answer=replies[0].Id;
                e.VersionText=String.Join("\n",replies.Select(r=>r.Author+" · "+r.Text));
            }
            e.Seal=GroupMonitorEvidence.Seal(e);
            return e;
        }

        internal static HashSet<string> Reserved(string data,string work,string target,IEnumerable<ConversationMessage> rows,ISet<string> echoes)
        {
            var storage=new GroupMonitorInbox(data);
            var granted=storage.Grant(work);
            var reserved=new HashSet<string>(StringComparer.Ordinal);
            if(granted==null || !granted.Enabled || !granted.Watches.Any(w=>w.Source.Provider=="Gemini" &&
                w.Source.Target==target && w.Cursor!=null)) return reserved;
            // Only an actual assignment can claim an otherwise valid sidecar order.
            foreach(var m in rows.Where(r=>r!=null && r.Author=="用户" && r.Source==target && r.Thread==target &&
                r.VerifiedUploadUser && !r.ListenerNotice && !r.SidecarTurn && !echoes.Contains(r.Id) &&
                String.IsNullOrEmpty(r.DelegatedBy) && GroupMonitorPolicy.Consider(r.Text,granted.Keywords)))
            {
                var job=storage.Job(work,GroupMonitorPolicy.Id(work,target,m.Id));
                if(job!=null && job.Evidence.Question==m.Id && job.Evidence.Target==target && job.Evidence.UserText==m.Text &&
                    job.DecisionDigest!=null && job.Tasks.Any(t=>t.Staged)) reserved.Add(m.Id);
            }
            return reserved;
        }

        private static bool LaterOverride(GroupPost post,IEnumerable<GroupPost> list)
        {
            return list.Any(p=>p.UserSentAt!=null && String.CompareOrdinal(p.UserSentAt,post.UserSentAt)>0 &&
                GroupMonitorPolicy.ReplacesEarlier(p.Body));
        }

        private void InspectGroup(MonitorGrant grant)
        {
            var list=ledger.Read(grant.WorkId,GroupMonitorPolicy.GroupWindow);
            DateTimeOffset start=DateTimeOffset.Parse(grant.EnabledAt);
            foreach(var post in list.Where(p=>p.UserSentAt!=null && DateTimeOffset.Parse(p.UserSentAt)>start)
                .OrderBy(p=>p.UserSentAt))
            {
                if(!Manual(post) || !GroupMonitorPolicy.Consider(post.Body,grant.Keywords) ||
                    inbox.Job(grant.WorkId,GroupMonitorPolicy.Id(grant.WorkId,"group:"+grant.WorkId,post.Id))!=null ||
                    LaterOverride(post,list)) continue;
                try
                {
                    var e=GroupSource(grant.WorkId,post,list);
                    if(e==null) continue;
                    e.Grant=grant.Id;
                    var recipients=post.Deliveries.Where(d=>d.Member!="Dot").Select(d=>d.Key).ToList();
                    var dot=post.Deliveries.SingleOrDefault(d=>d.Member=="Dot");
                    if(dot!=null && dot.Key!=grant.Host.Key)
                    {
                        var receipt=queue.Read().SingleOrDefault(r=>r.Id==dot.Ticket);
                        if(!DispatchQueue.IsSilentGroupReceipt(receipt)) recipients.Add(dot.Key);
                    }
                    Offer(grant,e,"T3code 群聊",recipients.ToArray());
                }
                catch(InvalidDataException x) { Note(grant,GroupMonitorPolicy.Clip(x.Message,120)); }
            }
            FollowOriginals(grant,list,start);
        }

        private void InspectWatch(MonitorGrant grant,MonitorWatch watch)
        {
            var roster=Roster(grant.WorkId);
            if(!roster.Valid(watch.Source)) { NoteWatch(grant,watch,"绑定变化，等待重新设置");return; }
            DateTimeOffset last;
            if(DateTimeOffset.TryParse(watch.CheckedAt,out last) && WorkStore.Now-last<GroupMonitorPolicy.RefreshAfter) return;
            if(watch.Source.Provider=="WorkBuddy" && !chat.WorkBuddyListeningEnabled(grant.WorkId))
            {
                NoteWatch(grant,watch,"WorkBuddy 原生历史监听已关闭");
                return;
            }
            var proof=Probe(grant.WorkId,watch.Source);
            if(proof==null) { NoteWatch(grant,watch,"原对话暂不可读，等待重连");return; }
            if(watch.Cursor==null) { NoteWatch(grant,watch,"已建立起点",proof.Question);return; }
            if(proof.Question==watch.Cursor) { NoteWatch(grant,watch,"监听中");return; }
            var batch=proof.Turns().ToList();
            int from=Array.IndexOf(proof.Ids,watch.Cursor);
            if(from<0 || from>=Array.IndexOf(proof.Ids,proof.Question))
            {
                NoteWatch(grant,watch,"找不到起点，请核对原对话再保存");
                return;
            }
            foreach(var turn in batch.Where(e=>Array.IndexOf(proof.Ids,e.Question)>from))
            {
                turn.WorkId=grant.WorkId;
                turn.Grant=grant.Id;
                if(!GroupMonitorEvidence.AfterCursor(grant,watch,turn,WorkStore.Now))
                {
                    NoteWatch(grant,watch,"原对话时间或起点需核对");
                    return;
                }
                if(GroupMonitorEvidence.CanReview(turn,grant.Keywords) && !GroupMonitorEvidence.Superseded(turn,batch) &&
                    !IsRelay(grant.WorkId,turn)) Offer(grant,turn,watch.Source.Caption,new[]{watch.Source.Key});
            }
            NoteWatch(grant,watch,"监听中",proof.Question);
        }

        private void NoteWatch(MonitorGrant snapshot,MonitorWatch watch,string note,string next=null)
        {
            GroupMonitorInbox.Locked(snapshot.WorkId,()=>{
                var grant=Settings(snapshot.WorkId);
                if(grant==null || grant.Id!=snapshot.Id || !grant.Enabled) return false;
                var current=grant.Watches.Single(w=>w.Source.Key==watch.Source.Key);
                if(current.Cursor!=watch.Cursor) return false;
                current.Note=note;
                current.CheckedAt=WorkStore.Now.ToString("o");
                if(next!=null) current.Cursor=next;
                inbox.Save(grant);return true;
            });
        }

        private void VerifySource(MonitorGrant grant,MonitorJob job)
        {
            MonitorObservation proof;
            string work=job.WorkId;
            if(job.Group)
            {
                var list=ledger.Read(work,GroupMonitorPolicy.GroupWindow);
                var source=list.SingleOrDefault(p=>p.Id==job.Evidence.Question);
                if(source==null || LaterOverride(source,list))
                    throw new InvalidDataException("原群帖超出核对范围或已有更正，停止新通知。");
                proof=GroupSource(work,source,list);
            }
            else
            {
                var watch=grant.Watches.SingleOrDefault(w=>w.Source.Target==job.Evidence.Target);
                if(watch==null || !Roster(work).Valid(watch.Source)) throw new InvalidDataException("监听来源已变化。");
                var page=Probe(work,watch.Source);
                if(page==null) throw new IOException("尚未实时读回原交流，暂不通知。");
                var batch=page.Turns().ToArray();
                proof=batch.SingleOrDefault(e=>e.Question==job.Evidence.Question);
                if(proof==null || GroupMonitorEvidence.Superseded(proof,batch))
                    throw new InvalidDataException("原对话已有更正，或该轮超出核对范围。");
                if(IsRelay(work,proof)) throw new InvalidDataException("该消息为工作台回声，停止分工。");
            }
            if(proof==null) throw new IOException("尚未实时读回原交流，暂不通知。");
            if(!GroupMonitorEvidence.SameTurn(job.Evidence,proof))
                throw new InvalidDataException("你有后续消息或采纳版本已变化，停止本次未发出的通知。");
        }
    }
}
