using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private void ShowMonitorButton(Button open,string work,List<TaskGroupMember> members)
        {
            open.Content="群监控 · 设置";
            open.ToolTip="每群一个独立 Codex，只判断新交流，不打断在途任务";
            foreach(var m in members) m.IsMonitor=false;
            if(work==null || _services.UsesDemoData) return;
            try
            {
                var grant=new GroupMonitorInbox(_services.WorkspaceStore.DirectoryPath).Grant(work);
                if(grant==null) return;
                if(!grant.Enabled) { open.Content="群监控 · 已暂停";open.ToolTip=grant.Note;return; }
                var profile=new GroupMonitorInbox(_services.WorkspaceStore.DirectoryPath).Profile(work);
                bool warning=grant.FollowupNote!=null || profile==null || !grant.Host.Matches(profile.Member()) || (grant.Note ?? "").Contains("核对");
                open.Content=warning ? "群监控 · 需核对" : "群监控 · 独立 Codex";
                open.ToolTip=(profile==null ? "独立会话待建立" : profile.Caption+"\n"+profile.ThreadId)+"\n"+grant.Note+(grant.FollowupNote==null ? "" : "\n"+grant.FollowupNote);
            }
            catch(Exception x)
            {
                if(!BotDataError(x)) throw;
                open.Content="群监控 · 需核对";
                open.ToolTip=x.Message;
            }
        }

        private static TextBlock MonitorText(string text,double size,string color,bool bold=false)
        {
            return new TextBlock { Text=text,FontSize=size,Foreground=CreateBrush(color),
                FontWeight=bold ? FontWeights.SemiBold : FontWeights.Normal,TextWrapping=TextWrapping.Wrap,
                Margin=new Thickness(0,0,0,6),LineHeight=size+6 };
        }

        private void OpenGroupMonitor(string work,string title)
        {
            if(String.IsNullOrEmpty(work) || _services.UsesDemoData) return;
            var service=new GroupMonitor(_services.WorkspaceStore);
            var window=new Window { Owner=this,Title="群监控 · "+title,Width=640,Height=754,
                MaxHeight=Math.Max(420,SystemParameters.WorkArea.Height-36),MinWidth=476,MinHeight=400,
                WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false,
                Background=Brushes.White,FontFamily=FontFamily,FontSize=13 };
            AutomationProperties.SetAutomationId(window,"group-monitor-settings");
            var layout=new DockPanel { Margin=new Thickness(23,18,22,16) };
            var header=new StackPanel();
            header.Children.Add(MonitorText("群监控",21,WorkspacePalette.Ink,true));
            header.Children.Add(MonitorText(title+"  /  每群一名监控，按职责通知一人或多人",13,WorkspacePalette.Muted));
            var status=MonitorText("正在核对本群成员…",13,WorkspacePalette.AccentText);
            AutomationProperties.SetAutomationId(status,"group-monitor-status");
            header.Children.Add(status);
            DockPanel.SetDock(header,Dock.Top);
            layout.Children.Add(header);
            var footer=new DockPanel { Margin=new Thickness(0,14,0,0),LastChildFill=false };
            var pause=TaskGroupButton("暂停监控",WorkspacePalette.Paper,WorkspacePalette.Line,"#A14128");
            pause.Visibility=Visibility.Collapsed;
            var close=TaskGroupButton("取消",WorkspacePalette.Paper,WorkspacePalette.Line,WorkspacePalette.Ink);
            var save=TaskGroupButton("从现在开始",WorkspacePalette.AccentText,WorkspacePalette.AccentText,"#FFFFFF");
            AutomationProperties.SetAutomationId(save,"group-monitor-save");
            AutomationProperties.SetAutomationId(pause,"group-monitor-pause");
            save.Margin=new Thickness(10,0,0,0);
            save.IsEnabled=false;
            close.IsCancel=true;
            close.Click+=delegate { window.Close(); };
            DockPanel.SetDock(pause,Dock.Left);DockPanel.SetDock(save,Dock.Right);DockPanel.SetDock(close,Dock.Right);
            footer.Children.Add(pause);footer.Children.Add(save);footer.Children.Add(close);
            DockPanel.SetDock(footer,Dock.Bottom);layout.Children.Add(footer);
            var body=new StackPanel { Margin=new Thickness(0,8,10,0) };
            layout.Children.Add(new ScrollViewer { Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled });
            window.Content=layout;

            var host=MonitorText("",13,WorkspacePalette.AccentText,true);
            AutomationProperties.SetAutomationId(host,"group-monitor-host");
            body.Children.Add(MonitorText("独立 Codex 监控",14,WorkspacePalette.Ink,true));
            body.Children.Add(host);
            var address=new TextBox { IsReadOnly=true,BorderThickness=new Thickness(0),Margin=new Thickness(0,4,0,4) };
            body.Children.Add(address);
            var temporary=new CheckBox { Content="原会话被占用时，允许本群使用临时只读会话判断",
                Margin=new Thickness(0,6,0,5),VerticalContentAlignment=VerticalAlignment.Center };
            AutomationProperties.SetAutomationId(temporary,"group-monitor-temporary-when-busy");
            body.Children.Add(temporary);
            body.Children.Add(MonitorText("临时会话只处理本次内容，结果保留在群监控记录里。原会话和历史不变。",12,WorkspacePalette.Muted));
            body.Children.Add(MonitorText("每群单独判断。执行任务的对话不接收监控提示。无人勾选「可通知」时，仅在群里给出建议。",12,WorkspacePalette.Muted));
            var group=new CheckBox { Content="T3code 群聊中我发的新消息",Margin=new Thickness(0,7,0,9) };
            AutomationProperties.SetAutomationId(group,"group-monitor-group");
            body.Children.Add(group);
            var rows=new Grid { Margin=new Thickness(0,4,0,8) };
            rows.ColumnDefinitions.Add(new ColumnDefinition());
            rows.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(88) });
            rows.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(88) });
            body.Children.Add(new Border { Child=rows,Background=CreateBrush("#F7F8FC"),CornerRadius=new CornerRadius(10),
                BorderBrush=CreateBrush(WorkspacePalette.Line),BorderThickness=new Thickness(1),Padding=new Thickness(12,5,10,3),
                Margin=new Thickness(0,1,0,9) });
            Action<FrameworkElement,int,int> cell=(item,x,y)=>{
                Grid.SetColumn(item,x);Grid.SetRow(item,y);rows.Children.Add(item);
            };
            rows.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
            cell(MonitorText("本群成员",12,WorkspacePalette.Muted,true),0,0);
            for(int col=1;col<=2;col++)
            {
                var label=MonitorText(col==1 ? "监听对话" : "可通知",12,WorkspacePalette.Muted,true);
                label.HorizontalAlignment=HorizontalAlignment.Center;
                cell(label,col,0);
            }
            body.Children.Add(MonitorText("首次连通只记下起点，不补发旧消息。监控不通知自己或原任务收件人。勾选网页端「可通知」后，分工会发送到该成员的绑定对话。",12,WorkspacePalette.Muted));
            var rule=new TextBox { MinHeight=56,MaxLength=GroupMonitorPolicy.InstructionLimit,TextWrapping=TextWrapping.Wrap,
                AcceptsReturn=true,Padding=new Thickness(8,6,8,6),Margin=new Thickness(0,0,0,5) };
            var words=new TextBox { MaxLength=GroupMonitorPolicy.InstructionLimit,MinHeight=30,Padding=new Thickness(8,5,8,5),Margin=new Thickness(0,0,0,9) };
            AutomationProperties.SetAutomationId(rule,"group-monitor-instructions");
            AutomationProperties.SetAutomationId(words,"group-monitor-keywords");
            body.Children.Add(MonitorText("分工偏好（可选）",14,WorkspacePalette.Ink,true));
            body.Children.Add(rule);
            body.Children.Add(MonitorText("例如，采纳改稿意见后请编辑更新正文，让审校独立复查。涉及外发或范围不清时先问我。",12,WorkspacePalette.Muted));
            body.Children.Add(MonitorText("补充触发词（用逗号分隔）",13,WorkspacePalette.Ink,true));
            body.Children.Add(MonitorText("已包含“按这版改”“更新论文”“并行处理”等。候选消息交给监控判断，普通闲聊不派单。",12,WorkspacePalette.Muted));
            body.Children.Add(words);
            var timing=new StackPanel { Orientation=Orientation.Horizontal,Margin=new Thickness(0,2,0,7) };
            var minutes=new TextBox { Width=50,MaxLength=3,Padding=new Thickness(5,3,5,3),Margin=new Thickness(7,0,7,0) };
            timing.Children.Add(MonitorText("等待",13,WorkspacePalette.Ink));
            timing.Children.Add(minutes);
            timing.Children.Add(MonitorText("分钟仍无回复时标为待核对，不重复通知",13,WorkspacePalette.Ink));
            body.Children.Add(timing);
            var hint=MonitorText("",12,"#9A4C15");
            body.Children.Add(hint);
            var listen=new Dictionary<MonitorMember,CheckBox>();
            var notify=new Dictionary<MonitorMember,CheckBox>();
            MonitorGrant previous=null;
            MonitorRoster roster=null;
            window.Loaded+=async delegate {
                try
                {
                    var data=await Task.Run(()=>new {Roster=service.Roster(work),Grant=service.Settings(work),Agent=new GroupMonitorInbox(_services.WorkspaceStore.DirectoryPath).Profile(work)});
                    if(!window.IsVisible) return;
                    roster=data.Roster;
                    previous=data.Grant;
                    bool active=previous!=null && previous.Enabled;
                    if(active)
                    {
                        pause.Visibility=Visibility.Visible;
                        save.Content="保存设置";
                    }
                    status.Text=roster.Problem ?? (previous==null ? "尚未启用 · 只在你保存后监听本群" :
                        (active ? "当前监控  "+previous.Host.Caption : "已暂停")+"  ·  "+GroupMonitorPolicy.Clip(previous.Note,86));
                    group.IsChecked=previous==null || previous.Group;
                    temporary.IsChecked=previous!=null && previous.AllowTemporaryWhenBusy;
                    rule.Text=previous==null ? "" : previous.Instructions;
                    words.Text=previous==null ? "" : previous.Keywords;
                    minutes.Text=(previous==null ? GroupMonitorPolicy.DefaultMinutes : previous.FollowupMinutes).ToString();
                    var profile=data.Agent ?? new MonitorProfile();
                    host.Text=profile.Caption+" · "+(profile.VerifiedAt==null ? "保存时建立并核对" : "已独立绑定");
                    address.Text=profile.VerifiedAt==null ? "不会占用现有成员会话" : "codex://threads/"+profile.ThreadId;
                    int y=0;
                    foreach(var m in roster.Members)
                    {
                        y++;
                        rows.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
                        var old=previous==null ? null : previous.Watches.FirstOrDefault(w=>w.Source.Matches(m));
                        var label=new StackPanel { Margin=new Thickness(0,4,3,1),ToolTip=m.Role ?? m.Caption };
                        label.Children.Add(MonitorText(m.Caption,13,WorkspacePalette.Ink));
                        if(old!=null && active) label.Children.Add(MonitorText(old.Note,11,WorkspacePalette.Muted));
                        cell(label,0,y);
                        for(int col=1;col<=2;col++)
                        {
                            if(col==1 && !GroupMonitor.CanWatch(m))
                            {
                                var dash=MonitorText("—",12,WorkspacePalette.Muted);
                                dash.HorizontalAlignment=HorizontalAlignment.Center;
                                cell(dash,col,y);
                                continue;
                            }
                            bool value=col==1 ? (old!=null) :
                                (previous!=null && previous.Members.Any(n=>n.Matches(m)));
                            var check=new CheckBox { IsChecked=value,HorizontalAlignment=HorizontalAlignment.Center,
                                VerticalAlignment=VerticalAlignment.Center,Padding=new Thickness(8,5,8,5),MinHeight=28,
                                VerticalContentAlignment=VerticalAlignment.Center,ToolTip=(col==1 ? "监听 " : "允许通知 ")+m.Name };
                            AutomationProperties.SetName(check,check.ToolTip.ToString());
                            AutomationProperties.SetAutomationId(check,(col==1 ? "monitor-source-" : "monitor-recipient-")+m.Key);
                            (col==1 ? listen : notify).Add(m,check);
                            cell(check,col,y);
                        }
                    }
                    hint.Text=active ? "只改临时判断选项会保留进度。调整监听范围、分工或等待时间后从现在重新开始。" : "启用后，监控只接收勾选来源的新交流。";
                    if(!CodexDotWake.Enabled(_services.DataDirectory)) hint.Text+=" Dot 当前只登记工单，未开启通过 Codex 唤醒。";
                    save.IsEnabled=roster.Problem==null;
                }
                catch(Exception x) { status.Text="无法读取群设置 · "+x.Message; }
            };
            bool saving=false;
            window.Closing+=delegate(object sender,System.ComponentModel.CancelEventArgs e) { if(saving) e.Cancel=true; };
            Func<Func<MonitorGrant>,Task> apply=async action=>{
                saving=true;
                status.Text="正在核对设置和监听起点…";
                footer.IsEnabled=body.IsEnabled=false;
                try { await Task.Run(action); saving=false;window.Close(); }
                catch(Exception x) { saving=false;status.Text=x.Message;footer.IsEnabled=body.IsEnabled=true; }
            };
            pause.Click+=async delegate { await apply(()=>service.Disable(work,previous.Id)); };
            save.Click+=async delegate {
                int wait;
                if(!Int32.TryParse(minutes.Text,out wait)) { status.Text="请填写 1 到 120 之间的分钟数。";return; }
                bool groupSource=group.IsChecked==true;
                bool allowTemporary=temporary.IsChecked==true;
                var sources=listen.Where(t=>t.Value.IsChecked==true).Select(t=>t.Key).ToArray();
                var targets=notify.Where(t=>t.Value.IsChecked==true).Select(t=>t.Key).ToArray();
                var rules=rule.Text;
                var terms=words.Text;
                await apply(()=>service.Configure(work,previous==null ? null : previous.Id,groupSource,sources,targets,rules,terms,wait,allowTemporary));
            };
            window.ShowDialog();
        }
    }
}
