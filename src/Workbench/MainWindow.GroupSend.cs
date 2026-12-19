using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Threading.Tasks;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private GroupSendStrip _groupSendStrip;

        // Docked to the shell so Undo stays reachable when the user visits another workspace tab.
        private sealed class GroupSendStrip
        {
            private readonly MainWindow owner;
            private readonly DispatcherTimer timer;
            private readonly TextBlock title, summary, seconds;
            private readonly Border meter, track;
            private readonly Button undo, release;
            private GroupSendHold pending;
            internal readonly Border Root;
            internal bool Waiting { get { return pending != null; } }
            internal bool Registering { get; set; }

            internal GroupSendStrip(MainWindow owner)
            {
                this.owner=owner;
                var grid = new Grid { Margin=new Thickness(14,10,14,9) };
                foreach (var width in new[] {GridLength.Auto,new GridLength(1,GridUnitType.Star),GridLength.Auto})
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width=width });
                seconds = FollowCompact("",16,WorkspacePalette.AccentText);
                seconds.FontWeight=FontWeights.Bold;
                seconds.HorizontalAlignment=HorizontalAlignment.Center;
                seconds.VerticalAlignment=VerticalAlignment.Center;
                grid.Children.Add(new Border { Width=58,Height=39,CornerRadius=new CornerRadius(10),
                    VerticalAlignment=VerticalAlignment.Center,Background=CreateBrush("#E7E2FF"),Child=seconds });
                var body = new StackPanel { VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(11,0,14,0) };
                title = FollowCompact("",13,WorkspacePalette.Ink);
                title.FontWeight=FontWeights.SemiBold;
                AutomationProperties.SetLiveSetting(title,AutomationLiveSetting.Polite);
                summary=FollowCompact("",12,"#4E506D");
                summary.Margin=new Thickness(0,3,0,0);
                body.Children.Add(title);
                body.Children.Add(summary);
                Grid.SetColumn(body,1);grid.Children.Add(body);
                var actions = new StackPanel { Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center };
                release=owner.TaskGroupButton("立即发送  Enter","#FFFFFF","#CCC7EB",WorkspacePalette.AccentText);
                release.ToolTip="倒计时期间再按一次 Enter，立即发送这条群消息";
                AutomationProperties.SetName(release,"立即发送");
                AutomationProperties.SetAcceleratorKey(release,"Enter");
                release.Margin=new Thickness(0,0,9,0);
                undo=owner.TaskGroupButton("撤回",WorkspacePalette.Accent,WorkspacePalette.Accent,"#FFFFFF");
                undo.ToolTip="停止发送并保留原草稿。在群聊按 Esc 或 Ctrl+Z 也可以撤回。";
                undo.FontWeight=FontWeights.SemiBold;
                foreach(var action in new[]{release,undo}) {
                    action.MinWidth=92;action.MinHeight=37;action.Cursor=Cursors.Hand;
                    actions.Children.Add(action);
                }
                Grid.SetColumn(actions,2);
                grid.Children.Add(actions);
                meter=new Border { Background=CreateBrush(WorkspacePalette.Accent),HorizontalAlignment=HorizontalAlignment.Left };
                track=new Border { Height=3,Background=CreateBrush("#E4DFFF"),Child=meter };
                var layout=new DockPanel();
                DockPanel.SetDock(track,Dock.Top);layout.Children.Add(track);
                layout.Children.Add(grid);
                Root=new Border { Background=CreateBrush("#F6F5FF"),Child=layout,Visibility=Visibility.Collapsed,Focusable=true };
                KeyboardNavigation.SetIsTabStop(Root,false);
                InputMethod.SetIsInputMethodEnabled(Root,false);
                AutomationProperties.SetName(Root,"群聊待发送");
                AutomationProperties.SetAutomationId(undo,"group-send-undo");
                AutomationProperties.SetAutomationId(release,"group-send-now");
                AutomationProperties.SetAutomationId(seconds,"group-send-seconds");
                AutomationProperties.SetAutomationId(summary,"group-send-summary");
                timer=new DispatcherTimer(DispatcherPriority.Background,owner.Dispatcher){Interval=TimeSpan.FromMilliseconds(100)};
                timer.Tick+=delegate {
                    var active=pending;
                    if (active==null || active.Expire()) return;
                    Paint(active);
                };
                undo.Click+=delegate { Undo(); };
                release.Click+=delegate { if(pending!=null)pending.Release(); };
                Root.GotKeyboardFocus+=delegate {
                    if (Waiting) pending.SyncEnter(Keyboard.IsKeyDown(Key.Enter));
                };
                Root.PreviewKeyUp+=delegate(object sender,KeyEventArgs args) {
                    if (Waiting && args.Key==Key.Enter) pending.SyncEnter(false);
                };
                Root.PreviewKeyDown+=delegate(object sender,KeyEventArgs args) {
                    if (!Waiting || args.Handled || args.Key!=Key.Enter ||
                        !(Root.IsKeyboardFocused || release.IsKeyboardFocused)) return;
                    // Consume even repeats so the button's native Enter handler cannot bypass the guard.
                    args.Handled=true;
                    if (owner.IsActive && owner._currentView==TaskGroupView)
                        pending.PressEnter(args.IsRepeat,Keyboard.Modifiers!=ModifierKeys.None);
                };
                owner.PreviewKeyDown+=delegate(object sender,KeyEventArgs args) {
                    if (!Waiting || args.Handled || args.IsRepeat || owner._currentView!=TaskGroupView) return;
                    if ((args.Key==Key.Escape && Keyboard.Modifiers==ModifierKeys.None) ||
                        (args.Key==Key.Z && Keyboard.Modifiers==ModifierKeys.Control)) {
                        args.Handled=true;
                        Undo();
                    }
                };
                owner.Closing+=delegate(object sender,System.ComponentModel.CancelEventArgs args) {
                    if (!Waiting && !Registering) return;
                    args.Cancel=true;
                    if (Waiting) {
                        Undo();
                        owner.ShowBanner("已撤回待发群消息，草稿保留在原群。关闭窗口会丢弃未保存的草稿。",false);
                    }
                    else owner.ShowBanner("群消息正在登记，请在登记结束后关闭窗口。",true);
                };
            }

            internal void Undo()
            {
                if (pending!=null) pending.Undo();
            }

            private void Paint(GroupSendHold hold)
            {
                seconds.Text=Math.Ceiling(hold.Remaining).ToString("0")+" 秒";
                meter.Width=track.ActualWidth * hold.Remaining / hold.Seconds;
            }

            internal async Task<bool> Confirm(GroupSendFiles files,int duration,string group,string[] names,bool quoted)
            {
                int fileCount=files.Count;
                if (Waiting || Registering) throw new InvalidOperationException("请先处理上一条群消息。");
                string who=names.Length==0 ? "仅发给 Dot 管理员" : String.Join("、",names)+"   ·   Dot 自动同步";
                string content=(fileCount>0?"   ·   "+fileCount+" 个附件":"")+(quoted?"   ·   含引用":"");
                title.Text="待发送"+(names.Length>0?"给 "+names.Length+" 位成员":"")+content+"   ·   "+group;
                title.ToolTip=title.Text;
                summary.Text=who;
                summary.ToolTip=who;
                var hold=pending=new GroupSendHold(duration,true);
                try {
                    Root.Visibility=Visibility.Visible;
                    if (owner.IsActive && owner._currentView==TaskGroupView) Root.Focus();
                    if (fileCount!=0) {
                        release.IsEnabled=false;
                        seconds.Text="核对";
                        meter.Width=0;
                        string ready=title.Text;
                        title.Text="正在核对附件，核对后开始 "+duration+" 秒倒计时";
                        using (var token=new System.Threading.CancellationTokenSource()) {
                            var check=files.IdentifyAsync(token.Token);
                            if (await Task.WhenAny(check,hold.Decision)==hold.Decision) token.Cancel();
                            try { await check; }
                            catch(OperationCanceledException) { if (!token.IsCancellationRequested) throw; return false; }
                        }
                        if (hold.Decision.IsCompleted) return false;
                        title.Text=ready;
                        release.IsEnabled=true;
                    }
                    hold.StartCountdown();
                    Paint(hold);
                    timer.Start();
                    Registering=await hold.Decision;
                    return Registering;
                }
                finally {
                    timer.Stop();
                    release.IsEnabled=true;
                    Root.Visibility=Visibility.Collapsed;
                    pending=null;
                    title.Text=summary.Text="";
                    title.ToolTip=summary.ToolTip=null;
                }
            }
        }
    }
}
