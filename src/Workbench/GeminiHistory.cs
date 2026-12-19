using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    // A cache timestamp records a write, not a successful observation. Only a matching
    // native snapshot can supply the IDs for this particular refresh.
    internal sealed class GeminiHistoryCheck
    {
        internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(65);
        internal static readonly TimeSpan ViewPoll = TimeSpan.FromSeconds(2);
        internal const int RecentTurns = 10;
        internal const string Usage = "任务依赖主 Gemini 最新意见或附件时，先用工作台执行 GeminiHistoryCommand。仅当 PageVerified 和 LatestReplyComplete 均为 true 时作为最新意见使用。Files 是本地文件，Previews 仅供预览，PendingFiles 尚未下载。";
        internal string State, CheckedAt;
        private string lastQuestion, questionText, answerText;
        private bool imageAnswer;
        internal string[] Observed = new string[0];
        internal MonitorObservation MonitorProof;
        internal bool OnPage { get { return Observed.Length != 0; } }

        internal static string Command(string workId)
        {
            return "--conversation-gemini-history " + workId + " --refresh";
        }

        internal static GeminiHistoryCheck Unavailable(string state)
        {
            return new GeminiHistoryCheck { State=state, CheckedAt=WorkStore.Now.ToString("o") };
        }

        internal static bool HasImage(GeminiGeneratedArtifact[] artifacts)
        {
            return artifacts!=null && artifacts.Any(a=>a!=null && a.Kind=="image");
        }

        internal bool LoadingPage
        {
            get
            {
                return !OnPage && (State=="task-tab-token-connecting" || State=="等待原生会话历史载入或消息识别" ||
                    State=="task-tab-scope-mismatch · 等待当前 Chrome 连接中唯一的绑定原对话（当前 0 个）");
            }
        }

        // Gemini sometimes removes this suggestion heading after rendering an image.
        // Compare only. Never rewrite the saved answer or relax text-only replies.
        internal static bool SameAnswer(string saved, string observed, bool image)
        {
            if (saved==observed) return true;
            if (!image || String.IsNullOrWhiteSpace(saved) || String.IsNullOrWhiteSpace(observed)) return false;
            string longer = saved.Length>observed.Length ? saved : observed;
            string shorter = saved.Length>observed.Length ? observed : saved;
            if (!longer.EndsWith("\n 你也可以：",StringComparison.Ordinal)) return false;
            return longer.Substring(0,longer.Length-"\n 你也可以：".Length).TrimEnd('\r','\n')==shorter;
        }

        internal static GeminiHistoryCheck FromPage(string target, ConversationSource result)
        {
            if (result == null || result.Thread != target) return Unavailable("绑定原页地址不一致");
            if (result.State!="已同步" && result.State!="生成中") return Unavailable(result.State ?? "原页不可用");
            if (!result.HistoryTailSafe) return Unavailable("原页末轮尚未完整识别，请稍后刷新");
            var ids=(result.Messages ?? new List<ConversationMessage>()).Where(m => m!=null &&
                (m.Author=="Gemini" || m.Author=="用户") && !String.IsNullOrEmpty(m.Id) &&
                !String.IsNullOrWhiteSpace(m.Text)).Select(m => SharedConversation.NativeId("Gemini",target,m.Id)).ToArray();
            if (ids.Length==0 || ids.Distinct(StringComparer.Ordinal).Count()!=ids.Length)
                return Unavailable("原页消息为空或编号冲突");
            var last = result.Messages.Last();
            if (last==null || ids.Length!=result.Messages.Count) return Unavailable("原页末条消息尚未完整载入");
            var question = last.Author=="用户" ? last : result.Messages.Skip(result.Messages.Count-2).First();
            if (question.Author!="用户" || !Regex.IsMatch(question.Id,@"\A用户:[a-fA-F0-9]{8,64}\z") ||
                (last.Author=="Gemini" && (last.QuestionId!=question.Id ||
                    !Regex.IsMatch(last.Id,@"\AGemini:r_[a-fA-F0-9]{8,64}\z"))))
                return Unavailable("末条消息的原生编号或问答关系无法核对");
            return new GeminiHistoryCheck { State=result.State, Observed=ids, CheckedAt=WorkStore.Now.ToString("o"),
                MonitorProof=GroupMonitorEvidence.Capture("Gemini",result),
                lastQuestion=SharedConversation.NativeId("Gemini",target,question.Id), questionText=question.Text,
                answerText=last.Author=="Gemini" ? last.Text : null, imageAnswer=HasImage(last.GeminiGeneratedArtifacts) };
        }

        internal bool MatchesTail(IEnumerable<ConversationMessage> rows)
        {
            if (!OnPage) return false;
            var question=rows.LastOrDefault(r=>r.Id==lastQuestion);
            var tail=rows.LastOrDefault(r=>r.Author=="用户" || r.Author=="Gemini");
            return question!=null && question.Author=="用户" && question.VerifiedUploadUser &&
                question.Text==questionText && tail!=null && tail.Id==Observed.Last() &&
                (answerText==null ? tail==question : tail.Author=="Gemini" && tail.VerifiedGeminiReply &&
                    SameAnswer(tail.Text,answerText,imageAnswer) && tail.QuestionId==question.Id);
        }

        internal static string Pending(ConversationMessage row)
        {
            var names=row.GeminiPendingFiles ?? new string[0];
            return (names.Length==0 ? "Gemini 附件" : String.Join("、",names)) + " · 暂无本地文件，请查看原回复";
        }

        internal static string Summary(IEnumerable<ConversationMessage> rows)
        {
            var details=rows.Where(r=>r.VerifiedGeminiReply).SelectMany(r=>
                (r.LocalGeminiFiles ?? new string[0]).Where(File.Exists).Select(Path.GetFileName)
                .Concat(r.GeminiPendingFiles ?? new string[0])).Distinct().ToArray();
            return details.Length==0 ? null : "附件 · " + String.Join("、", details);
        }
    }

    internal sealed partial class ConversationWorker
    {
        // ReadDirectQueue also expires and blocks unrelated tickets. An explicit
        // history request may inspect the bound send lane, never maintain it.
        private bool HistorySendInProgress(string id,string target)
        {
            var queue=new DispatchQueue(work);
            var relay=new WebRelay(work,queue,coordination);
            return queue.Read().Any(item=>item.WorkId==id && item.Target==target &&
                item.Destination=="Gemini" && relay.CanPrepareDirect(item));
        }

        // Use a short-lived reader client and the regular per-binding lease. This request
        // never selects a send, claims a ticket, or runs the listener's assignment hooks.
        internal GeminiHistoryCheck RefreshGeminiHistory(string id,string target)
        {
            if (work.IsDemo || !CanObserveGeminiOriginal(id,target))
                return GeminiHistoryCheck.Unavailable("未找到本成员的独立绑定");
            bool daily=chat.PrefersDailyGemini(id,target);
            var profile=BrowserProfile("Gemini");
            if (String.IsNullOrEmpty(profile) || IsDefaultChrome(profile))
                return GeminiHistoryCheck.Unavailable("工作台浏览器配置不可用");
            if (HistorySendInProgress(id,target) || chat.HasEligibleGeminiSidecarUpload(id,target))
                return GeminiHistoryCheck.Unavailable("正在投递，等待原页空闲");
            if (daily)
            {
                // Reserve the next read between receipt checks without displacing a running owner.
                GeminiHistoryCheck result=null;
                var elapsed=System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    Action observe=()=>GeminiTabLease.OpenDailyWhenAvailable(work,target,
                        ()=>chat.PrefersDailyGemini(id,target) && CanObserveGeminiOriginal(id,target),
                        ()=>{
                            result=HistorySendInProgress(id,target) || chat.HasEligibleGeminiSidecarUpload(id,target)
                                ? GeminiHistoryCheck.Unavailable("正在投递，等待原页空闲")
                                : ReadObservedGeminiReplies(id,target,profile,true,historyOnly:true);
                        }, waitSeconds:30, purpose:GeminiTabLease.BackgroundRead);
                    observe();
                    // A new connection may still be warming up. Release the lease before
                    // the single recheck so the regular listener can finish its work.
                    if (result.LoadingPage && elapsed.Elapsed.TotalSeconds<20)
                    {
                        System.Threading.Thread.Sleep(2500);
                        if (!HistorySendInProgress(id,target) && !chat.HasEligibleGeminiSidecarUpload(id,target))
                            observe();
                    }
                    return result;
                }
                catch (IOException ex) { return GeminiHistoryCheck.Unavailable(ex.Message); }
                finally { StopBrowserReader(); }
            }
            var owner=Guid.NewGuid().ToString("D");
            // A short, already-running observation may finish while the dialog opens.
            var wait=System.Diagnostics.Stopwatch.StartNew();
            while (!GeminiTabLease.Run(work,target,owner,false,processScoped:true,
                purpose:GeminiTabLease.BackgroundRead,daily:daily,background:true).Allowed)
            {
                if (wait.Elapsed.TotalSeconds>=3 || HistorySendInProgress(id,target))
                    return GeminiHistoryCheck.Unavailable(GeminiTabLease.Waiting);
                System.Threading.Thread.Sleep(180);
            }
            try
            {
                if (daily!=chat.PrefersDailyGemini(id,target) || !CanObserveGeminiOriginal(id,target) ||
                    HistorySendInProgress(id,target) || chat.HasEligibleGeminiSidecarUpload(id,target))
                    return GeminiHistoryCheck.Unavailable("原页正在使用或绑定已变化");
                return ReadObservedGeminiReplies(id,target,profile,daily,historyOnly:true);
            }
            finally
            {
                try { StopBrowserReader(); }
                finally { GeminiTabLease.Run(work,target,owner,true); }
            }
        }
    }

    internal sealed partial class SharedConversation
    {
        // A scroll can reveal older turns after the newest answer was stored.
        // Insert them before their next known anchor without changing timestamps
        // or moving a newer, unobserved local tail behind a stale page.
        internal static List<ConversationMessage> MergeGeminiOrder(List<ConversationMessage> previous,
            List<ConversationMessage> combined, IEnumerable<string> nativeIds)
        {
            var rows=combined.ToDictionary(m=>m.Id,StringComparer.Ordinal);
            var sequence=nativeIds.Where(rows.ContainsKey).Distinct(StringComparer.Ordinal).ToList();
            if (previous.Count==0 || sequence.Count==0) return combined;
            var original=new HashSet<string>(previous.Select(m=>m.Id),StringComparer.Ordinal);
            var positions=new HashSet<string>(sequence,StringComparer.Ordinal);
            var known=new Queue<string>(sequence.Where(original.Contains));
            if (known.Count==0) return combined;
            var merged=new List<ConversationMessage>(combined.Count);
            int index=0;
            foreach (var old in previous)
            {
                if (!positions.Contains(old.Id)) { merged.Add(old); continue; }
                var next=known.Dequeue();
                while (index<sequence.Count && sequence[index]!=next)
                    merged.Add(rows[sequence[index++]]);
                merged.Add(rows[next]);
                index++;
                if (known.Count==0)
                {
                    while (index<sequence.Count) merged.Add(rows[sequence[index++]]);
                }
            }
            merged.AddRange(combined.Skip(previous.Count).Where(m=>!positions.Contains(m.Id)));
            return merged;
        }

        internal string GeminiHistoryFile(string id,string target)
        {
            return ConversationFile(id,"Gemini",target);
        }

        // Dot's primary history never includes a second bot's private conversation.
        internal object ReadGeminiHistory(string id,bool refresh)
        {
            string target=GeminiFirstBoundUrlForSettings(id);
            if (target==null || !BoundTo(id,"Gemini",target))
                throw new InvalidDataException("此工作没有独立绑定的 Gemini 主对话。");
            var check=refresh ? new ConversationWorker(store).RefreshGeminiHistory(id,target) : null;
            var source=SourceForTarget(id,"Gemini",target);
            if (GeminiFirstBoundUrlForSettings(id)!=target || !BoundTo(id,"Gemini",target))
                throw new InvalidDataException("Gemini 主对话已变化，请重新读取。");
            return DescribeGeminiHistory(id,target,source,check);
        }

        internal static object DescribeGeminiHistory(string id,string target,ConversationSource source,GeminiHistoryCheck check)
        {
            if (source!=null && source.Thread!=target) throw new InvalidDataException("历史与绑定对话不一致。");
            var rows=(source==null || source.Messages==null ? new List<ConversationMessage>() : source.Messages)
                .Where(r=>r!=null && r.Source==target && r.Thread==target && !String.IsNullOrEmpty(r.Id)).ToList();
            var observed=check==null ? new string[0] : check.Observed;
            var ids=new HashSet<string>(observed,StringComparer.Ordinal);
            var visible=rows.ToDictionary(r=>r.Id,StringComparer.Ordinal);
            bool onPage=check!=null && check.MatchesTail(rows);
            var replies=rows.Where(r=>r.Author=="Gemini" && r.VerifiedGeminiReply && !String.IsNullOrEmpty(r.QuestionId))
                .ToLookup(r=>r.QuestionId,StringComparer.Ordinal);
            var questions=onPage ? observed.Where(visible.ContainsKey).Select(key=>visible[key]) : rows;
            var turns=questions.Where(q=>q.Author=="用户" && q.VerifiedUploadUser).Reverse().Take(GeminiHistoryCheck.RecentTurns)
                .Select(q=>new {
                    QuestionId=q.Id, Question=q.Text, q.RecordedAt, OnPage=onPage && ids.Contains(q.Id),
                    Replies=replies[q.Id].Where(r=>!onPage || ids.Contains(r.Id)).Select(r=> {
                        var files=r.LocalGeminiFiles ?? new string[0];
                        return new { r.Id, r.QuestionId, r.RecordedAt, r.Text, r.Markdown,
                            Files=files.Where(File.Exists).ToArray(), PendingFiles=r.GeminiPendingFiles ?? new string[0],
                            Previews=files.Where(p=>File.Exists(p) && (p.Contains("（图片预览）") || p.Contains("（网页预览）"))).ToArray(),
                            NeedsOriginal=r.GeminiArtifactNeedsOriginal || files.Any(p=>!File.Exists(p)) };
                    }).ToArray()
                }).ToArray();
            return new { WorkId=id, Provider="Gemini", Target=target, PageVerified=onPage && turns.Length!=0,
                CheckedAt=check==null ? null : check.CheckedAt, CacheUpdatedAt=source==null ? null : source.ObservedAt,
                State=check==null ? "仅读取缓存" : check.OnPage && !onPage ? "本地最新问答已变化，请重新核对" : check.State,
                CacheState=source==null ? null : source.State,
                LatestOnPage=onPage ? observed.Last() : null,
                LatestReplyComplete=onPage && check.State=="已同步" && visible[observed.Last()].Author=="Gemini",
                Turns=turns };
        }
    }
}
