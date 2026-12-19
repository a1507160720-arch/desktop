using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace DailyWorkDesk
{
    // A proof is produced only by a native collector. Imported rows and the
    // conversation viewer cannot publish a monitor decision.
    internal static class GroupMonitorEvidence
    {
        internal static MonitorObservation Capture(string provider,ConversationSource page)
        {
            if(page==null || page.Messages==null || String.IsNullOrEmpty(page.Thread)) return null;
            if(provider=="WorkBuddy")
            {
                if(!page.WorkBuddyDirectoryAligned || (page.State!="已同步" && page.State!="生成中" &&
                    page.State!="本轮结束 · 原生回执已核对")) return null;
            }
            else if(page.State!="已同步" && page.State!="生成中") return null;
            if(provider=="Gemini" && !page.HistoryTailSafe) return null;
            var rows=page.Messages.Where(r=>r!=null && (r.Author==provider || r.Author=="用户")).ToList();
            bool local=provider=="Codex" || provider=="WorkBuddy";
            string empty=GroupMonitorPolicy.EmptyAnchor(provider,page.Thread);
            if(local && page.State=="已同步" && page.Messages.Count==0)
                return new MonitorObservation { Target=page.Thread,Provider=provider,Question=empty,Echo=true,
                    Ids=new[]{empty},CheckedAt=WorkStore.Now.ToString("o") };
            if(rows.Count==0 || rows.Any(r=>String.IsNullOrEmpty(r.Id) || String.IsNullOrWhiteSpace(r.Text))) return null;
            if(provider=="WorkBuddy")
                rows=rows.OrderBy(r=>{ DateTimeOffset at; return DateTimeOffset.TryParse(r.RecordedAt,out at) ? at : DateTimeOffset.MinValue; }).ToList();
            int first=Math.Max(0,rows.Count-GroupMonitorPolicy.GroupWindow);
            Func<ConversationMessage,string> key=r=>r==null ? null : SharedConversation.NativeId(provider,page.Thread,r.Id);
            var ids=rows.Skip(first).Select(key).ToArray();
            if(first==0 && local) ids=new[]{empty}.Concat(ids).ToArray();
            if(ids.Distinct(StringComparer.Ordinal).Count()!=ids.Length) return null;
            var stamp=WorkStore.Now.ToString("o");
            var turns=new List<MonitorObservation>();
            ConversationMessage previous=rows.Take(first).LastOrDefault(r=>r.Author=="用户");
            for(int k=first;k<rows.Count;k++)
            {
                var q=rows[k];
                if(q.Author!="用户") continue;
                if(provider=="Gemini" && !SharedConversation.IsGeminiUserNativeId(q.Id)) return null;
                var basis=k>0 && rows[k-1].Author==provider ? rows[k-1] : null;
                if(basis!=null && (previous==null || (!String.IsNullOrEmpty(basis.QuestionId) && basis.QuestionId!=previous.Id))) basis=null;
                if(basis!=null && provider=="Gemini" && (basis.QuestionId!=previous.Id ||
                    !System.Text.RegularExpressions.Regex.IsMatch(basis.Id,@"\AGemini:r_[a-fA-F0-9]{8,64}\z"))) basis=null;
                int end=k+1;
                while(end<rows.Count && rows[end].Author==provider) end++;
                var answer=end==k+1 ? null : rows[end-1];
                if(answer!=null && !String.IsNullOrEmpty(answer.QuestionId) && answer.QuestionId!=q.Id) answer=null;
                var result=new MonitorObservation { Target=page.Thread,Provider=provider,CheckedAt=stamp,
                    Question=key(q),Previous=key(previous),Answer=key(basis),Response=key(answer),Ids=ids,
                    Echo=q.ListenerNotice || q.SidecarTurn || !String.IsNullOrEmpty(q.DelegatedBy) ||
                        GroupMonitorPolicy.SystemText(q.Text), NativeAt=q.RecordedAt, UserText=q.Text,
                    PriorText=previous==null ? null : previous.Text,VersionText=basis==null ? null : basis.Text,
                    CurrentReply=answer==null || (end==rows.Count && page.State=="生成中") ? null : answer.Text };
                result.Seal=Seal(result);
                turns.Add(result);
                previous=q;
            }
            if(turns.Count==0) return null;
            var last=turns.Last();
            last.Earlier=turns.Take(turns.Count-1).ToArray();
            return last;
        }

        internal static bool Superseded(MonitorObservation turn,IEnumerable<MonitorObservation> batch)
        {
            return batch.SkipWhile(r=>r.Question!=turn.Question).Skip(1)
                .Any(r=>!r.Echo && GroupMonitorPolicy.ReplacesEarlier(r.UserText));
        }
        internal static string Seal(MonitorObservation e)
        {
            return GroupMonitorPolicy.Hash(e.Provider,e.Target,e.Question,e.UserText,e.Previous,e.PriorText,e.Answer,e.VersionText);
        }
        internal static bool SameTurn(MonitorObservation expected,MonitorObservation latest)
        {
            return expected!=null && latest!=null && !latest.Echo && expected.Provider==latest.Provider &&
                expected.Target==latest.Target && expected.Question==latest.Question &&
                expected.Seal==Seal(expected) && expected.Seal==latest.Seal && latest.Seal==Seal(latest) &&
                (String.IsNullOrEmpty(expected.CurrentReply) || GroupMonitorPolicy.Confirmed(expected.UserText) ||
                 (expected.Response==latest.Response && expected.CurrentReply==latest.CurrentReply));
        }
        internal static bool AfterCursor(MonitorGrant grant,MonitorWatch watch,MonitorObservation proof,DateTimeOffset now)
        {
            DateTimeOffset at,start,recorded;
            if(proof==null || !grant.Enabled || proof.Grant!=grant.Id || grant.WorkId!=proof.WorkId ||
                watch.Source.Target!=proof.Target || watch.Source.Provider!=proof.Provider || proof.Seal!=Seal(proof) ||
                !DateTimeOffset.TryParse(grant.EnabledAt,out start) || !DateTimeOffset.TryParse(proof.CheckedAt,out at) ||
                at<=start || at>now || now-at>GroupMonitorPolicy.Fresh || proof.Ids==null ||
                !proof.Ids.Contains(proof.Question) || proof.Ids.Distinct().Count()!=proof.Ids.Length) return false;
            if(watch.Cursor==GroupMonitorPolicy.EmptyAnchor(proof.Provider,proof.Target) &&
                (!DateTimeOffset.TryParse(proof.NativeAt,out recorded) || recorded<=start)) return false;
            if(!String.IsNullOrEmpty(proof.NativeAt) && DateTimeOffset.TryParse(proof.NativeAt,out recorded) && (recorded<=start || recorded>now)) return false;
            int anchor=Array.IndexOf(proof.Ids,watch.Cursor);
            return anchor>=0 && anchor<Array.IndexOf(proof.Ids,proof.Question);
        }
        internal static bool CanReview(MonitorObservation e,string keywords)
        {
            if(e==null || e.Echo || !GroupMonitorPolicy.Consider(e.UserText,keywords)) return false;
            if(!GroupMonitorPolicy.Confirmed(e.UserText)) return true;
            return !String.IsNullOrWhiteSpace(e.VersionText) && e.Answer!=null &&
                !GroupMonitorPolicy.SystemText(e.VersionText) && !GroupMonitorPolicy.SystemText(e.PriorText);
        }
    }

    internal sealed partial class ConversationWorker
    {
        private bool monitorRead;
        private MonitorObservation monitorProof;
        internal MonitorObservation ProbeMonitor(string workId,MonitorMember source)
        {
            if(!GroupMonitorPolicy.SourceBound(work,chat,workId,source)) return null;
            if(source.Provider=="Gemini")
            {
                coordination.ReadGeminiWorkflow();
                var check=RefreshGeminiHistory(workId,source.Target);
                if(check==null || !check.OnPage) return null;
                return check.MonitorProof;
            }
            if(source.Provider=="WorkBuddy") return new WorkBuddyHistory(work).ProbeMonitor(workId,source.Target);
            monitorRead=true;
            try
            {
                if(source.Provider=="Codex") ReadCodex(workId,source.Target);
                if(source.Provider=="DeepSeek") ReadDeepSeekHistory(workId,source.Target);
                return monitorProof;
            }
            finally { monitorRead=false;StopBrowserReader(); }
        }
    }

    internal sealed partial class WorkBuddyHistory
    {
        private string monitorTarget;
        private MonitorObservation monitorProof;
        internal MonitorObservation ProbeMonitor(string workId,string target)
        {
            monitorTarget=target;
            Scan(workId);
            return monitorProof;
        }
    }
}
