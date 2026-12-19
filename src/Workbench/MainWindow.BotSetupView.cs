using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        // Rebuilding this panel never touches a binding. The session owns navigation and saving.
        private sealed class BotSetupView
        {
            private readonly MainWindow owner;
            internal readonly Window Dialog;
            internal readonly ComboBox Work, Threads, Templates;
            internal readonly TextBox Name, Duties, Search, Link;
            internal readonly CheckBox Join;
            internal readonly RadioButton DefaultThread, PickThread;
            internal readonly Button CreateTab, ManageTab, Apply, Cancel, Remove, SaveTemplate, RemoveTemplate, GoManage;
            internal readonly TextBlock RailHeading, Heading, Subtitle, Hint, Warning, Binding, EmptyText, Count, NameCount, TemplateStatus, LinkHeading, LinkExample;
            internal readonly StackPanel Choices, Form, RoleFields, BindingModes, ThreadList, BoundDetails, Empty, Body, LinkFields;
            internal readonly Border Portrait, TargetCard;
            internal readonly ScrollViewer Details, RailScroll;
            internal readonly Grid Layout;
            internal readonly Dictionary<BotChoice,Button> Tiles = new Dictionary<BotChoice,Button>();

            internal BotSetupView(MainWindow owner, TaskGroupUnreadPickerRow[] works)
            {
                this.owner=owner;
                Dialog = new Window { ShowInTaskbar=false, FontFamily=owner.FontFamily, FontSize=13,
                    Width=Math.Min(794,SystemParameters.WorkArea.Width-16), Height=Math.Min(614,SystemParameters.WorkArea.Height-20),
                    MinHeight=390, MinWidth=610, Background=Brushes.White, UseLayoutRounding=true, SnapsToDevicePixels=true,
                    WindowStartupLocation=WindowStartupLocation.CenterOwner };
                Layout = new Grid { Background=Brushes.White };
                Dialog.Content=Layout;
                Layout.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
                Layout.RowDefinitions.Add(new RowDefinition());
                Layout.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
                var top=new DockPanel { Margin=new Thickness(18,13,20,13) };
                var tabs=new StackPanel { Orientation=Orientation.Horizontal };
                CreateTab=Tab("新建 bot","新建");
                ManageTab=Tab("管理成员","成员");
                tabs.Children.Add(CreateTab);
                tabs.Children.Add(ManageTab);
                var tabFrame=new Border { Background=CreateBrush("#F1F2F7"),CornerRadius=new CornerRadius(9),Padding=new Thickness(3),Child=tabs };
                DockPanel.SetDock(tabFrame,Dock.Left);
                top.Children.Add(tabFrame);
                var scope=new Grid { Margin=new Thickness(18,0,0,0), MaxWidth=335, HorizontalAlignment=HorizontalAlignment.Right };
                scope.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
                scope.ColumnDefinitions.Add(new ColumnDefinition());
                var scopeTitle=FollowCompact("所属工作",12,WorkspacePalette.Muted);
                scopeTitle.VerticalAlignment=VerticalAlignment.Center;
                scopeTitle.Margin=new Thickness(0,0,9,0);
                scope.Children.Add(scopeTitle);
                Work=SelectField("bot 所属工作");
                Work.ItemsSource=works;
                Work.DisplayMemberPath="Name";
                Work.MinWidth=180;
                Work.Width=245;
                var workField=new Grid();
                workField.Children.Add(Work);
                var prompt=FollowCompact("选择工作…",12.5,WorkspacePalette.Muted);
                prompt.Margin=new Thickness(11,0,24,0);
                prompt.VerticalAlignment=VerticalAlignment.Center;
                prompt.IsHitTestVisible=false;
                Work.SelectionChanged+=delegate { prompt.Visibility=Work.SelectedItem==null?Visibility.Visible:Visibility.Collapsed; };
                workField.Children.Add(prompt);
                Grid.SetColumn(workField,1);
                scope.Children.Add(workField);
                top.Children.Add(scope);
                Layout.Children.Add(new Border { BorderBrush=CreateBrush(WorkspacePalette.Line),BorderThickness=new Thickness(0,0,0,1),Child=top });

                var center=new Grid();
                Grid.SetRow(center,1);
                Layout.Children.Add(center);
                var rail=new ColumnDefinition { Width=new GridLength(209) };
                center.ColumnDefinitions.Add(rail);
                center.ColumnDefinitions.Add(new ColumnDefinition());
                Layout.SizeChanged += delegate {
                    rail.Width=new GridLength(Layout.ActualWidth<700?175:209);
                    Work.Width=Math.Min(260,Math.Max(180,Layout.ActualWidth-425));
                };
                Choices=new StackPanel { Margin=new Thickness(9,0,9,10) };
                var railBody=new DockPanel();
                RailHeading=FollowCompact("智能体",12,WorkspacePalette.Muted);
                RailHeading.FontWeight=FontWeights.SemiBold;
                RailHeading.Margin=new Thickness(21,20,8,10);
                DockPanel.SetDock(RailHeading,Dock.Top);
                railBody.Children.Add(RailHeading);
                RailScroll=new ScrollViewer { Content=Choices, VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled };
                AutomationProperties.SetName(RailScroll,"智能体选择");
                railBody.Children.Add(RailScroll);
                center.Children.Add(new Border { Background=CreateBrush(WorkspacePalette.Surface), BorderBrush=CreateBrush(WorkspacePalette.Line),
                    BorderThickness=new Thickness(0,0,1,0), Child=railBody });

                Body=new StackPanel { Margin=new Thickness(24,20,24,14) };
                Details=new ScrollViewer { Content=Body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto, HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled };
                Grid.SetColumn(Details,1);
                center.Children.Add(Details);
                var intro=new DockPanel { Margin=new Thickness(0,0,0,18) };
                Portrait=new Border { Width=45, Height=45, Margin=new Thickness(0,0,12,0), Background=CreateBrush(WorkspacePalette.Surface), CornerRadius=new CornerRadius(12) };
                DockPanel.SetDock(Portrait,Dock.Left);
                intro.Children.Add(Portrait);
                var summary=new StackPanel { VerticalAlignment=VerticalAlignment.Center };
                Heading=FollowCompact("",19,WorkspacePalette.Ink);
                Heading.FontWeight=FontWeights.SemiBold;
                Subtitle=FollowText("",WorkspacePalette.Muted);
                Subtitle.FontSize=12;
                Subtitle.Margin=new Thickness(0,3,0,0);
                summary.Children.Add(Heading);
                summary.Children.Add(Subtitle);
                intro.Children.Add(summary);
                Body.Children.Add(intro);

                Empty=new StackPanel { Visibility=Visibility.Collapsed };
                EmptyText=FollowText("",WorkspacePalette.Muted);
                GoManage=WorkspaceAction("前往管理成员","前往管理成员");
                GoManage.HorizontalAlignment=HorizontalAlignment.Left;
                GoManage.Margin=new Thickness(0,14,0,0);
                Empty.Children.Add(new Border { Background=CreateBrush(WorkspacePalette.Surface),Padding=new Thickness(16),CornerRadius=new CornerRadius(10),Child=EmptyText });
                Empty.Children.Add(GoManage);
                Body.Children.Add(Empty);

                Form=new StackPanel();
                Body.Children.Add(Form);
                RoleFields=new StackPanel();
                Form.Children.Add(RoleFields);
                RoleFields.Children.Add(FieldHeading("角色模板"));
                var templatesBar=new DockPanel();
                RemoveTemplate=SmallAction("移除","移除个人模板",WorkspacePalette.Red);
                SaveTemplate=SmallAction("保存为模板","保存为个人模板",WorkspacePalette.AccentText);
                foreach (var b in new[]{RemoveTemplate,SaveTemplate}) { DockPanel.SetDock(b,Dock.Right); templatesBar.Children.Add(b); }
                Templates=SelectField("角色模板");
                templatesBar.Children.Add(Templates);
                RoleFields.Children.Add(templatesBar);
                TemplateStatus=FollowText("",WorkspacePalette.Green);
                TemplateStatus.Visibility=Visibility.Collapsed;
                TemplateStatus.FontSize=12;
                TemplateStatus.Margin=new Thickness(0,5,0,0);
                RoleFields.Children.Add(TemplateStatus);
                RoleFields.Margin=new Thickness(0,0,0,15);

                NameCount=FollowCompact("",11,WorkspacePalette.Muted);
                Form.Children.Add(Caption("bot 名称",NameCount));
                Name=Entry("bot 名称",20,35);
                Form.Children.Add(WorkspacePlaceholder(Name,"填写群聊中显示的名字"));
                Count=FollowCompact("",11,WorkspacePalette.Muted);
                BindingModes=new StackPanel { Margin=new Thickness(0,15,0,0) };
                Form.Children.Add(BindingModes);
                BindingModes.Children.Add(Caption("角色职责",Count));
                Duties=Entry("角色职责",500,79);
                Duties.AcceptsReturn=true;
                Duties.TextWrapping=TextWrapping.Wrap;
                Duties.VerticalContentAlignment=VerticalAlignment.Top;
                Duties.VerticalScrollBarVisibility=ScrollBarVisibility.Auto;
                BindingModes.Children.Add(WorkspacePlaceholder(Duties,"写下要它负责的事、工作方式和交付要求。每次交办都会附上这段职责。"));
                var modeTitle=FieldHeading("Codex 对话");
                modeTitle.Margin=new Thickness(0,15,0,8);
                BindingModes.Children.Add(modeTitle);
                var modes=new WrapPanel();
                DefaultThread=new RadioButton { Content="自动新建并绑定对话", GroupName="CodexBinding", Margin=new Thickness(0,0,22,5), IsChecked=true };
                PickThread=new RadioButton { Content="选择已有对话", GroupName="CodexBinding", Margin=new Thickness(0,0,0,5) };
                foreach (var radio in new[]{DefaultThread,PickThread})
                {
                    radio.Cursor=Cursors.Hand;
                    radio.VerticalContentAlignment=VerticalAlignment.Center;
                    radio.Foreground=CreateBrush(WorkspacePalette.Ink);
                    modes.Children.Add(radio);
                }
                BindingModes.Children.Add(modes);
                ThreadList=new StackPanel { Margin=new Thickness(0,4,0,0) };
                Search=Entry("搜索 Codex 对话",400,34);
                Threads=SelectField("绑定独立 Codex 对话");
                Threads.Margin=new Thickness(0,6,0,0);
                ThreadList.Children.Add(WorkspacePlaceholder(Search,"搜索对话标题、编号或链接"));
                ThreadList.Children.Add(Threads);
                BindingModes.Children.Add(ThreadList);

                LinkFields=new StackPanel { Margin=new Thickness(0,16,0,10) };
                LinkHeading=FieldHeading("绑定对话");
                LinkFields.Children.Add(LinkHeading);
                Link=Entry("独立对话链接或编号",512,35);
                LinkFields.Children.Add(Link);
                LinkExample=FollowText("",WorkspacePalette.Muted);
                LinkExample.FontSize=12;
                LinkExample.Margin=new Thickness(0,6,0,0);
                LinkFields.Children.Add(LinkExample);
                Form.Children.Add(LinkFields);
                BoundDetails=new StackPanel { Margin=new Thickness(0,16,0,0) };
                BoundDetails.Children.Add(FieldHeading("当前绑定"));
                Binding=FollowText("",WorkspacePalette.Ink);
                Binding.FontSize=12;
                TargetCard=new Border { Background=CreateBrush(WorkspacePalette.Surface), Padding=new Thickness(12),
                    CornerRadius=new CornerRadius(8), Child=Binding };
                BoundDetails.Children.Add(TargetCard);
                Form.Children.Add(BoundDetails);
                Hint=FollowText("",WorkspacePalette.Muted);
                Hint.FontSize=12; Hint.Margin=new Thickness(0,5,0,0);
                Form.Children.Add(Hint);

                var footer=new StackPanel { Margin=new Thickness(20,12,20,13) };
                Warning=FollowText("",WorkspacePalette.Red);
                Warning.FontSize=12;
                Warning.MaxHeight=55;
                Warning.Margin=new Thickness(0,0,0,7);
                Warning.TextWrapping=TextWrapping.Wrap;
                Warning.TextTrimming=TextTrimming.CharacterEllipsis;
                footer.Children.Add(Warning);
                var buttons=new DockPanel { LastChildFill=false };
                Join=new CheckBox { Content="加入 T3code 群聊",IsChecked=true,VerticalContentAlignment=VerticalAlignment.Center,
                    VerticalAlignment=VerticalAlignment.Center,Foreground=CreateBrush(WorkspacePalette.Ink),Cursor=Cursors.Hand };
                DockPanel.SetDock(Join,Dock.Left);
                buttons.Children.Add(Join);
                Apply=WorkspaceAction("创建并加入","提交 bot",true);
                Cancel=WorkspaceAction("取消","取消");
                Remove=WorkspaceAction("删除 bot","删除 bot");
                Remove.Foreground=CreateBrush(WorkspacePalette.Red);
                Cancel.IsCancel=true;
                foreach (var b in new[]{Apply,Cancel,Remove})
                {
                    b.Margin=new Thickness(8,0,0,0);
                    DockPanel.SetDock(b,Dock.Right);
                    buttons.Children.Add(b);
                }
                footer.Children.Add(buttons);
                var bar=new Border { Child=footer,BorderThickness=new Thickness(0,1,0,0),BorderBrush=CreateBrush(WorkspacePalette.Line) };
                Grid.SetRow(bar,2);
                Layout.Children.Add(bar);
            }

            private Button Tab(string label,string icon)
            {
                var button=owner.TaskGroupButton("","#F1F2F7","#F1F2F7",WorkspacePalette.Muted);
                button.Content=WorkspaceLabel(icon,label,WorkspacePalette.Muted);
                button.Cursor=Cursors.Hand;
                button.Padding=new Thickness(11,5,11,5);
                button.FontWeight=FontWeights.SemiBold;
                button.MinHeight=30;
                AutomationProperties.SetName(button,label);
                return button;
            }

            private static ComboBox SelectField(string caption)
            {
                var field=new ComboBox { MinHeight=35,MaxDropDownHeight=305,VerticalContentAlignment=VerticalAlignment.Center,
                    Background=Brushes.White, Padding=new Thickness(9,5,9,5) };
                AutomationProperties.SetName(field,caption);
                return field;
            }

            private static TextBox Entry(string caption,int limit,double height)
            {
                var box=new TextBox { MaxLength=limit,Padding=new Thickness(9,7,9,7),Height=height,Foreground=CreateBrush(WorkspacePalette.Ink),
                    VerticalContentAlignment=VerticalAlignment.Center,SelectionBrush=CreateBrush("#9383EA") };
                AutomationProperties.SetName(box,caption);
                return box;
            }

            private static UIElement Caption(string text,TextBlock count)
            {
                var bar=new DockPanel();
                DockPanel.SetDock(count,Dock.Right); bar.Children.Add(count);
                bar.Children.Add(FieldHeading(text));
                return bar;
            }

            private Button SmallAction(string text,string caption,string ink)
            {
                var button=owner.TaskGroupButton(text,WorkspacePalette.Paper,WorkspacePalette.Line,ink);
                button.Margin=new Thickness(7,0,0,0);
                button.Padding=new Thickness(8,3,8,3);
                button.Cursor=Cursors.Hand;
                button.FontSize=12;
                AutomationProperties.SetName(button,caption);
                return button;
            }

            internal void Message(string text)
            {
                Warning.Text=text ?? "";
                Warning.ToolTip=Warning.Text;
                Warning.Visibility=String.IsNullOrWhiteSpace(text)?Visibility.Collapsed:Visibility.Visible;
            }

            internal void SwitchTab(bool manage)
            {
                Dialog.Title=manage ? "AI 队友 · 管理成员" : "AI 队友 · 新建 bot";
                RailHeading.Text=manage ? "本工作成员" : "选择智能体";
                foreach (var button in new[]{CreateTab,ManageTab})
                {
                    bool active=(button==ManageTab)==manage;
                    button.Background=CreateBrush(active?"#FFFFFF":"#F1F2F7");
                    button.BorderBrush=CreateBrush(active?WorkspacePalette.Line:"#F1F2F7");
                    button.Foreground=CreateBrush(active?WorkspacePalette.AccentText:WorkspacePalette.Muted);
                    AutomationProperties.SetItemStatus(button,active?"当前视图":"");
                }
            }

            internal static string MemberState(BotChoice item)
            {
                if (item.Primary) return "主对话";
                if (!item.CanConfigure) return "缺少绑定";
                if (item.Changed) return "绑定待确认";
                if (item.Existing==null) return "默认成员";
                if (item.Agent.Multiple) return item.Existing.Joined?"已加入":"未加入";
                return item.Existing.Joined && !String.Equals(item.Existing.Name,item.Agent.Provider,StringComparison.OrdinalIgnoreCase)
                    ? "自定名称" : "默认名称";
            }

            internal void ShowChoices(IEnumerable<BotChoice> items, bool manage, Action<BotChoice> choose,bool preview=false)
            {
                RailScroll.ScrollToTop();
                Choices.Children.Clear();
                Tiles.Clear();
                foreach (var item in items)
                {
                    var row=owner.TaskGroupButton("",WorkspacePalette.Surface,WorkspacePalette.Surface,WorkspacePalette.Ink);
                    row.HorizontalContentAlignment=HorizontalAlignment.Stretch;
                    row.Margin=new Thickness(0,0,0,4);
                    row.Padding=new Thickness(9,8,8,8);
                    row.Cursor=Cursors.Hand;
                    var panel=new DockPanel();
                    var avatar=TaskGroupAvatar(item.Agent.Provider,30);
                    avatar.Margin=new Thickness(0,0,9,0);
                    DockPanel.SetDock(avatar,Dock.Left);
                    panel.Children.Add(avatar);
                    var text=new StackPanel { VerticalAlignment=VerticalAlignment.Center };
                    var title=FollowCompact(item.Caption,13,WorkspacePalette.Ink);
                    title.FontWeight=FontWeights.SemiBold;
                    text.Children.Add(title);
                    var state=preview ? item.Agent.Description : manage ? item.Agent.Provider+" · "+MemberState(item)
                        : item.Occupied ? "已配置" : item.CanConfigure ? item.Agent.Description : "尚未绑定";
                    var description=FollowCompact(state,11.5,WorkspacePalette.Muted);
                    description.Margin=new Thickness(0,2,0,0);
                    text.Children.Add(description);
                    panel.Children.Add(text);
                    row.Content=panel;
                    row.ToolTip=item.Caption+" · "+state;
                    AutomationProperties.SetName(row,(manage?"成员 ":"智能体 ")+item.Caption);
                    AutomationProperties.SetAutomationId(row,(manage?"bot-member-":"bot-agent-")+(manage?item.Key:item.Agent.Provider));
                    row.Click+=delegate { choose(item); };
                    Tiles.Add(item,row);
                    Choices.Children.Add(row);
                }
            }

            internal void Highlight(BotChoice choice)
            {
                foreach (var item in Tiles)
                {
                    bool active=item.Key==choice;
                    item.Value.Background=CreateBrush(active?WorkspacePalette.Selected:WorkspacePalette.Surface);
                    item.Value.BorderBrush=CreateBrush(active?"#DAD4FF":WorkspacePalette.Surface);
                    AutomationProperties.SetItemStatus(item.Value,active?"已选中":"");
                }
            }
        }
    }
}
