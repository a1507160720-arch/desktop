using System;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private MonitorSidebar _monitorSidebar;
        private FrameworkElement BuildT3MonitorLauncher()
        {
            _monitorSidebar=new MonitorSidebar(this);
            return _monitorSidebar.Launcher;
        }

        // Receives one group's projected rows. Opening the panel never marks replies read.
        private sealed class MonitorSidebar
        {
            internal readonly Button Launcher;
            private readonly Popup panel;
            private readonly StackPanel rows=new StackPanel();
            private readonly ScrollViewer scroll;
            private readonly DockPanel top=new DockPanel();
            private readonly TextBlock heading=FollowCompact("群监控",14);
            private string group;

            internal MonitorSidebar(MainWindow owner)
            {
                Launcher=owner.TaskGroupButton("群监控",WorkspacePalette.Rail,WorkspacePalette.Rail,NavInk);
                Launcher.VerticalAlignment=VerticalAlignment.Top;
                Launcher.Margin=new Thickness(0,5,0,0);
                Launcher.HorizontalContentAlignment=HorizontalAlignment.Left;
                Launcher.ToolTip="查看当前群的监控记录与设置";
                AutomationProperties.SetAutomationId(Launcher,"t3-monitor-sidebar");
                var layout=new DockPanel();
                DockPanel.SetDock(top,Dock.Top);
                layout.Children.Add(top);
                heading.VerticalAlignment=VerticalAlignment.Center;
                heading.TextTrimming=TextTrimming.CharacterEllipsis;
                top.Children.Add(heading);
                scroll=new ScrollViewer{Content=rows,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,Margin=new Thickness(0,8,0,0)};
                layout.Children.Add(scroll);
                var surface=new Border{Child=layout,Padding=new Thickness(12),Background=CreateBrush(WorkspacePalette.Paper),
                    BorderBrush=CreateBrush(WorkspacePalette.Line),BorderThickness=new Thickness(1)};
                panel=new Popup{PlacementTarget=Launcher,Placement=PlacementMode.Right,StaysOpen=false,Child=surface};
                panel.Opened+=delegate{surface.Width=Math.Min(520,owner.ActualWidth*.65);
                    surface.Height=Math.Min(640,owner.ActualHeight*.72);};
                surface.PreviewKeyDown+=(s,e)=>{if(e.Key==System.Windows.Input.Key.Escape){Close();Launcher.Focus();e.Handled=true;}};
                Launcher.Click+=delegate{
                    if(owner._currentView!=TaskGroupView) {
                        owner.SwitchView(TaskGroupView);
                        owner.UpdateLayout();
                    }
                    panel.IsOpen=true;
                };
                owner.Deactivated+=delegate{Close();};
                Reset();
            }
            internal void PlaceLauncher(bool inHeader)
            {
                var placement = inHeader ? PlacementMode.Bottom : PlacementMode.Right;
                if (panel.Placement != placement) Close();
                panel.Placement = placement;
                Launcher.Background = CreateBrush(inHeader ? WorkspacePalette.Surface : WorkspacePalette.Rail);
                Launcher.BorderBrush = CreateBrush(inHeader ? WorkspacePalette.Line : WorkspacePalette.Rail);
                Launcher.Foreground = CreateBrush(inHeader ? WorkspacePalette.Ink : NavInk);
                Launcher.Height = inHeader ? 30 : Double.NaN;
                Launcher.Margin = new Thickness(0,inHeader ? 0 : 5,0,0);
                Launcher.Cursor = System.Windows.Input.Cursors.Hand;
            }
            internal void SetSettings(Button settings)
            {
                DockPanel.SetDock(settings,Dock.Right);
                top.Children.Insert(0,settings);
            }
            internal void Close(){panel.IsOpen=false;}
            internal void Reset()
            {
                Close();
                group=null;
                Launcher.Content="群监控";
                heading.Text="群监控";
                rows.Children.Clear();
                rows.Children.Add(FollowCompact("请先选择群聊，等待记录加载。",12));
            }
            internal int Update(string work,string title,IEnumerable<MonitorFold> sections)
            {
                if(group!=work)scroll.ScrollToTop();
                group=work;
                heading.Text=title;
                rows.Children.Clear();
                int unread=0;
                foreach(var section in sections.OrderByDescending(f=>f.Section.CreatedAt)){
                    rows.Children.Add(section);
                    unread+=section.Pending;
                }
                if(rows.Children.Count==0)rows.Children.Add(FollowCompact("本群暂无监控记录",12));
                Launcher.Content=unread==0?"群监控":"群监控  ·  "+TaskGroupUnreadPickerRow.Format(unread)+" 未读";
                return unread;
            }
            internal bool Reveal(FrameworkElement anchor)
            {
                if(!RevealMonitorParent(anchor)){Close();return false;}
                panel.IsOpen=true;
                anchor.Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(()=>{
                    if(panel.IsOpen && anchor.IsLoaded && rows.IsAncestorOf(anchor))anchor.BringIntoView();
                }));
                return true;
            }
        }
    }
}
