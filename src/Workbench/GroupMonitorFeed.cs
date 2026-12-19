using System;
using System.Collections.Generic;
using System.Linq;

namespace DailyWorkDesk
{
    // Ledger fields alone determine origin. A user can paste any notification text verbatim.
    internal sealed class GroupMonitorNotice
    {
        internal bool IsReview;
        internal string Heading,Route,Summary,Details,Display,Link,LinkText,SourceUserPostId;

        // Only a verified group source owns a fold. Link may instead point at a monitor.
        internal string CompactStatus
        {
            get
            {
                if(!IsReview)return Heading;
                const string separator=" · ";
                int at=Route.LastIndexOf(separator,StringComparison.Ordinal);
                if(at<0)return Heading;
                string state=Route.Substring(at+separator.Length).Trim();
                return state.Length==0 ? Heading : state;
            }
        }

        internal static GroupMonitorNotice From(GroupPost post,string groupSource,bool hasParent)
        {
            if(post.MonitorRoot==null)return null;
            bool review=post.Id==post.MonitorRoot;
            string label=(post.MonitorLabel??"").Trim();
            var lines=label.Replace("\r","").Split('\n');
            const string prefix="群监控 · ";
            var route=lines[0].StartsWith(prefix,StringComparison.Ordinal)?lines[0].Substring(prefix.Length):"";
            var brief=String.Join("\n",lines.Skip(route.Length==0?0:1)).Trim();
            int split=brief.IndexOf('\n');
            var summary=split<0 ? brief : brief.Substring(0,split);
            if(summary.Length>136)summary=GroupMonitorPolicy.Clip(summary,136);
            return new GroupMonitorNotice{
                IsReview=review,Heading=!review ? "自动交办" :
                    (groupSource!=null && post.SourcePostId==groupSource ? "原帖跟进" : "自动通知"),Route=route,
                Summary=summary.Length==0?"等待监控摘要":summary,
                Details=brief==summary ? "" : brief,
                Display=label.Length==0?"群监控 · 等待监控摘要":label,
                SourceUserPostId=groupSource,
                Link=groupSource ?? (!review && hasParent ? post.MonitorRoot : null),
                LinkText=groupSource==null?"定位监控通知":"定位原帖"
            };
        }
    }

    // One disclosure per user message, or one per independent monitor root.
    internal sealed class GroupMonitorSection
    {
        internal string Key, UserPostId, Caption, CreatedAt;
        internal List<GroupPost> Posts;
        internal string AnchorId { get { return UserPostId ?? Posts[0].Id; } }
    }

    internal sealed class GroupMonitorPage
    {
        internal List<GroupPost> Posts;
        internal Dictionary<string,GroupMonitorNotice> Notices;
        internal readonly List<GroupMonitorSection> Sections=new List<GroupMonitorSection>();

        internal string AnchorFor(string postId)
        {
            if(String.IsNullOrEmpty(postId))return null;
            var section=Sections.FirstOrDefault(s=>s.Posts.Any(p=>p.Id==postId));
            return section==null ? postId : section.AnchorId;
        }
    }

    internal sealed class GroupMonitorFeed
    {
        private readonly Dictionary<string,string> roots=new Dictionary<string,string>(StringComparer.Ordinal);
        private string current;

        internal static Dictionary<string,GroupMonitorNotice> History(string work,string provider,IList<GroupPost> posts,
            IEnumerable<RequestItem> tickets)
        {
            var result=new Dictionary<string,GroupMonitorNotice>(StringComparer.Ordinal);
            var requests=tickets.Where(t=>t.WorkId==work).ToLookup(t=>t.Id,StringComparer.Ordinal);
            foreach(var post in posts.Where(p=>p.WorkId==work && p.MonitorRoot!=null && p.Deliveries.Length==1)){
                var route=post.Deliveries[0];
                if(route.Member!=provider || String.IsNullOrEmpty(route.Ticket))continue;
                var rows=requests[route.Ticket].Take(2).ToList();
                if(rows.Count!=1 || !WorkGroupLedger.MatchesTicket(post,route,rows[0]) ||
                    route.Ticket!=GroupMonitorPolicy.Ticket(post,route))continue;
                result[route.Ticket+":request"]=GroupMonitorNotice.From(post,null,false);
            }
            return result;
        }

        internal static GroupMonitorNotice Find(Dictionary<string,GroupMonitorNotice> history,ConversationMessage row)
        {
            string key=row.Author=="用户"?row.Id:row.QuestionId;
            GroupMonitorNotice notice;
            return history!=null && key!=null && history.TryGetValue(key,out notice)?notice:null;
        }

        // Complete only threads intersecting the regular window or a pinned source.
        // A late notification and an older source must remain reachable together.
        internal GroupMonitorPage Window(string work,List<GroupPost> history,string pinned)
        {
            var scoped=history.Where(p=>p.WorkId==work).ToList();
            var recent=GroupFeedWindow.Select(scoped,pinned);
            var notices=Project(work,scoped,scoped);
            var page=new GroupMonitorPage { Posts=recent,Notices=notices };
            if(notices.Count==0)return page;
            var included=new HashSet<string>(recent.Select(p=>p.Id),StringComparer.Ordinal);
            // Automation bursts must not evict ordinary posts from the chat window.
            included.UnionWith(GroupFeedWindow.Select(scoped.Where(p=>p.MonitorRoot==null).ToList(),pinned).Select(p=>p.Id));
            var groups=scoped.Where(p=>p.MonitorRoot!=null).GroupBy(p=>{
                var user=notices[p.Id].SourceUserPostId;
                return user==null ? "root|"+p.MonitorRoot : "user|"+user;
            },StringComparer.Ordinal);
            foreach(var group in groups){
                var first=group.First();
                var user=notices[first.Id].SourceUserPostId;
                if((user==null || !included.Contains(user)) && !group.Any(p=>included.Contains(p.Id)))continue;
                if(user!=null)included.Add(user);
                var rows=group.ToList();
                foreach(var row in rows)included.Add(row.Id);
                var review=rows.LastOrDefault(p=>p.Id==p.MonitorRoot);
                int tasks=rows.Count(p=>p.Id!=p.MonitorRoot);
                var caption=review==null ? "自动交办" : notices[review.Id].CompactStatus;
                if(tasks>0)caption+="  ·  "+tasks+" 项交办";
                else if(rows.Count>1)caption+="  ·  "+rows.Count+" 条记录";
                page.Sections.Add(new GroupMonitorSection {Key=group.Key,UserPostId=user,Caption=caption,
                    CreatedAt=(review ?? first).CreatedAt,Posts=rows});
            }
            page.Posts=scoped.Where(p=>included.Contains(p.Id)).ToList();
            return page;
        }

        internal Dictionary<string,GroupMonitorNotice> Project(string work,IList<GroupPost> history,IList<GroupPost> visible)
        {
            var result=new Dictionary<string,GroupMonitorNotice>(StringComparer.Ordinal);
            if(!visible.Any(p=>p.MonitorRoot!=null))return result;
            var parents=new HashSet<string>(StringComparer.Ordinal);
            var sources=new Dictionary<string,string>(StringComparer.Ordinal);
            var unique=new HashSet<string>(history.Where(p=>p.WorkId==work && !String.IsNullOrEmpty(p.Id))
                .GroupBy(p=>p.Id,StringComparer.Ordinal).Where(g=>g.Count()==1).Select(g=>g.Key),StringComparer.Ordinal);
            var users=new HashSet<string>(StringComparer.Ordinal);
            lock(roots){
                if(current!=work){roots.Clear();current=work;}
                foreach(var post in history.Where(p=>p.WorkId==work)){
                    if(post.Id==post.MonitorRoot && post.Id!=null)parents.Add(post.Id);
                    if(post.MonitorRoot!=null || post.LoopRootPostId!=null || String.IsNullOrWhiteSpace(post.UserSentAt) || !unique.Contains(post.Id))continue;
                    users.Add(post.Id);
                    string root;
                    if(!roots.TryGetValue(post.Id,out root))roots[post.Id]=root=GroupMonitorPolicy.Id(work,"group:"+work,post.Id);
                    sources[root]=post.Id;
                }
            }
            foreach(var post in visible.Where(p=>p.WorkId==work && p.MonitorRoot!=null)){
                string source;
                sources.TryGetValue(post.MonitorRoot,out source);
                if(source==null && users.Contains(post.SourcePostId) && post.Id==post.MonitorRoot &&
                    post.Id==GroupMonitorPolicy.Id(work,"followup:"+work,post.SourcePostId)) source=post.SourcePostId;
                result[post.Id]=GroupMonitorNotice.From(post,source,parents.Contains(post.MonitorRoot));
            }
            return result;
        }
    }
}
