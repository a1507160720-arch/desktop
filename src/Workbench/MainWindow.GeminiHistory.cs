using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private sealed class GeminiViewPosition
        {
            internal string Pinned;
            internal int Count;
            private ScrollViewer rail, detail;
            internal void Restore(FrameworkElement root,ScrollViewer nextRail,ScrollViewer nextDetail)
            {
                double left=rail==null ? 0 : rail.VerticalOffset;
                double right=detail==null || Pinned==null ? 0 : detail.VerticalOffset;
                rail=nextRail;
                detail=nextDetail;
                root.Loaded+=delegate {
                    nextRail.ScrollToVerticalOffset(left);
                    nextDetail.ScrollToVerticalOffset(right);
                };
            }
        }

        private sealed class MemberHistorySnapshot
        {
            internal ConversationProjection Projection;
            internal TaskGroupUnread Receipts;
            internal HashSet<string> Unread,Allowed,Excluded;
            internal Dictionary<string,GroupMonitorNotice> MonitorHistory;
        }

        private MemberHistorySnapshot ReadMemberHistory(string workId,string member,string provider)
        {
            bool primary=member==provider;
            var projection=ReadConversationProjection(workId,saveReplyFiles:false);
            var groupUnread=new TaskGroupUnread(_services.ReadReceipts);
            var posts=new WorkGroupLedger(_services.WorkspaceStore.DirectoryPath).Read(workId,null);
            var tickets=WorkGroupLedger.ReadScopedTickets(workId,posts.SelectMany(p=>p.Deliveries).Select(d=>d.Ticket),
                _dispatch,_services.Coordination);
            var unread=groupUnread.UnreadByReply(workId,posts,tickets,projection.Originals.Values.Distinct());
            var roleIds=new HashSet<string>(posts.SelectMany(p=>p.Deliveries).Where(d=>d.BotId!=null && d.Member==provider &&
                (primary || d.Key==member) && d.Ticket!=null).Select(d=>d.Ticket+":request"),StringComparer.Ordinal);
            return new MemberHistorySnapshot {
                Projection=projection, Receipts=groupUnread, Allowed=primary ? null : roleIds,
                MonitorHistory=GroupMonitorFeed.History(workId,provider,posts,tickets),
                Excluded=primary && roleIds.Count!=0 ? roleIds : null,
                Unread=new HashSet<string>(unread.Where(pair=>pair.Value==member).Select(pair=>pair.Key),StringComparer.Ordinal)
            };
        }

        private UIElement RenderMemberHistory(Window window,WorkEvent work,string member,string provider,string caption,
            Func<TaskGroupFile,bool> addToDraft,MemberHistorySnapshot data,GeminiViewPosition position)
        {
            return BuildTaskGroupMemberHistory(work,provider,data.Projection,data.Unread,
                ids=>data.Receipts.Mark(work.WorkId,ids.Select(TaskGroupUnread.ReceiptKey)),window.Close,
                file=>{
                    if (!addToDraft(file)) return false;
                    window.Close();
                    return true;
                },data.Allowed,data.Excluded,caption,position,data.MonitorHistory);
        }

        private bool CurrentGeminiMember(string workId,string member,string target)
        {
            if (member=="Gemini") return _services.Conversation.GeminiFirstBoundUrlForSettings(workId)==target;
            var role=_services.Bots.Read(workId).Find(member);
            return role!=null && role.Joined && role.Member=="Gemini" && role.Target==target;
        }

        private static string GeminiFileStamp(string path)
        {
            var file=new FileInfo(path);
            return file.Exists ? file.LastWriteTimeUtc.Ticks+"/"+file.Length : "-";
        }

        private void InstallGeminiHistory(Window window,WorkEvent work,string member,string target,string caption,
            Func<TaskGroupFile,bool> addToDraft)
        {
            var workId=work.WorkId;
            var root=new DockPanel();
            var line=new DockPanel { Margin=new Thickness(16,10,16,0) };
            var refresh=TaskGroupButton("刷新原对话","#F5F4FF","#D8D5F1","#4338A4");
            AutomationProperties.SetName(refresh,"刷新 Gemini 绑定对话及附件");
            DockPanel.SetDock(refresh,Dock.Right);
            line.Children.Add(refresh);
            var status=FollowText("正在读取本地历史…","#53627A");
            status.VerticalAlignment=VerticalAlignment.Center;
            line.Children.Add(status);
            DockPanel.SetDock(line,Dock.Top);
            root.Children.Add(line);
            var content=new ContentControl { HorizontalContentAlignment=HorizontalAlignment.Stretch,
                VerticalContentAlignment=VerticalAlignment.Stretch };
            root.Children.Add(content);
            window.Content=root;
            var position=new GeminiViewPosition();
            bool loading=false,checking=false,closed=false,invalid=false,loadFailed=false;
            string stamp=null;
            var timer=new DispatcherTimer { Interval=GeminiHistoryCheck.ViewPoll };
            Action invalidate=delegate {
                invalid=true;
                timer.Stop();
                refresh.IsEnabled=false;
                content.Content=null;
                status.Text="成员绑定已更改，请返回群聊重新选择。";
            };

            // Watch only the bound file. The normal listener owns recurring web reads.
            // Manual verification never blocks the dispatcher or another member's view.
            Func<Task> reload=async delegate {
                if (closed || invalid || loading) return;
                loading=true;
                loadFailed=false;
                try
                {
                    var update=await Task.Run(()=>{
                        if (!CurrentGeminiMember(workId,member,target)) return null;
                        var path=_services.Conversation.GeminiHistoryFile(workId,target);
                        var version=GeminiFileStamp(path);
                        var view=version==stamp ? null : ReadMemberHistory(workId,member,"Gemini");
                        if (view!=null && !CurrentGeminiMember(workId,member,target)) return null;
                        return new { Version=version, Data=view };
                    });
                    if (closed || invalid) return;
                    if (update==null) { invalidate(); return; }
                    if (update.Data==null) return;
                    content.Content=RenderMemberHistory(window,work,member,"Gemini",caption,addToDraft,update.Data,position);
                    stamp=update.Version;
                    if (!checking) status.Text="已读取本地历史 · 新回复和附件会自动更新";
                }
                catch (Exception ex)
                {
                    loadFailed=true;
                    if (!closed && !invalid) status.Text="读取历史失败，请刷新重试 · "+ex.Message;
                }
                finally { loading=false; }
            };
            Func<Task> verify=async delegate {
                if (closed || invalid || checking) return;
                checking=true;
                refresh.IsEnabled=false;
                status.Text="正在核对 Gemini 原页与附件 · 可先查看本地历史";
                try
                {
                    var result=await Task.Run(()=>CurrentGeminiMember(workId,member,target) ?
                        new ConversationWorker(_services.WorkspaceStore).RefreshGeminiHistory(workId,target) : null);
                    if (closed || invalid) return;
                    if (result==null) { invalidate(); return; }
                    while (loading && !closed && !invalid) await Task.Delay(50);
                    await reload();
                    if (closed || invalid || loadFailed) return;
                    status.Text=result.OnPage ? "原页已核对 · "+WorkStore.Now.ToString("HH:mm:ss")+
                        (result.State=="生成中" ? " · 正在生成，完成后自动更新" : " · 自动更新中")+
                        (member=="Gemini" ? "" : " · 仅显示本成员的群聊记录") :
                        "当前显示本地缓存 · "+result.State;
                }
                catch (Exception ex)
                {
                    if (!closed && !invalid) status.Text="原页核对失败，当前显示本地缓存 · "+ex.Message;
                }
                finally { checking=false; if (!closed && !invalid) refresh.IsEnabled=true; }
            };
            refresh.Click+=async delegate { await verify(); };
            timer.Tick+=async delegate { await reload(); };
            window.ContentRendered+=async delegate {
                await reload();
                if (closed || invalid) return;
                timer.Start();
                await verify();
            };
            window.Closed+=delegate { closed=true; timer.Stop(); };
        }
    }
}
