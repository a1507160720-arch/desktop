using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private ComposerState GroupDraftComposer(GroupRecipientsBar audience,List<CheckBox> options,
            Func<GroupHandoffPreview> quote,Func<bool> ready)
        {
            var composer=new ComposerState { IsTaskGroup=true,GroupRecipients=audience.Root,
                CanSubmit=()=>audience.Fits && ready() && TaskGroupAudience.CanSend(quote(),options.Any(o=>o.IsChecked==true)) };
            composer.GroupSendText=()=>{
                var source=quote();
                audience.Update(options,GroupReplyExchange.DraftLength(composer.Body.Text,source,composer.Files.Count!=0),
                    source!=null,source!=null && source.OtherReplies.Length==0,source!=null && source.AdminReview);
                return composer.Sending ? (_groupSendStrip.Registering ? "正在登记…" : "待发送") : audience.SendText;
            };
            return composer;
        }

        private static ControlTemplate GroupChoiceTemplate()
        {
            var template=new ControlTemplate(typeof(CheckBox));
            var shell=new FrameworkElementFactory(typeof(Border),"Chip");
            shell.SetValue(Border.CornerRadiusProperty,new CornerRadius(9));
            shell.SetValue(Border.BorderThicknessProperty,new Thickness(1));
            shell.SetValue(Border.BorderBrushProperty,CreateBrush("#D9DBEA"));
            shell.SetValue(Border.BackgroundProperty,CreateBrush("#FFFFFF"));
            shell.SetValue(Border.PaddingProperty,new Thickness(10,5,10,5));
            var content=new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(ContentPresenter.VerticalAlignmentProperty,VerticalAlignment.Center);
            content.SetValue(ContentPresenter.HorizontalAlignmentProperty,HorizontalAlignment.Center);
            shell.AppendChild(content);
            template.VisualTree=shell;
            Action<DependencyProperty,string,string> mark=(property,background,border)=>{
                var trigger=new Trigger { Property=property, Value=true };
                if (background!=null)trigger.Setters.Add(new Setter(Border.BackgroundProperty,CreateBrush(background),"Chip"));
                trigger.Setters.Add(new Setter(Border.BorderBrushProperty,CreateBrush(border),"Chip"));
                template.Triggers.Add(trigger);
            };
            mark(UIElement.IsMouseOverProperty,"#F6F5FF","#A392E0");
            mark(ToggleButton.IsCheckedProperty,"#EDE9FF","#896FDD");
            mark(UIElement.IsKeyboardFocusedProperty,null,"#4928B9");
            return template;
        }

        private sealed class GroupRecipientChoice : CheckBox
        {
            internal string Caption, Description;
        }

        private static CheckBox GroupMemberOption(TaskGroupMember member)
        {
            return GroupMemberOption(member,RecipientCaption(member));
        }

        private static CheckBox GroupMemberOption(TaskGroupMember member, string caption)
        {
            if (member.IsAdministrator) throw new InvalidOperationException("群管理员不需要手动选择。");
            var label=new DockPanel { LastChildFill=true,VerticalAlignment=VerticalAlignment.Center,MaxWidth=184 };
            var avatar=TaskGroupAvatar(member.Provider,20);
            avatar.Margin=new Thickness(0,0,7,0);
            DockPanel.SetDock(avatar,Dock.Left);
            label.Children.Add(avatar);
            var mark=FollowCompact("",13,WorkspacePalette.Muted);
            mark.MinWidth=17;
            mark.HorizontalAlignment=HorizontalAlignment.Center;
            mark.VerticalAlignment=VerticalAlignment.Center;
            mark.TextAlignment=TextAlignment.Center;
            var badge=new Border { Height=18,CornerRadius=new CornerRadius(9),Margin=new Thickness(8,0,0,0),
                Child=mark,VerticalAlignment=VerticalAlignment.Center };
            DockPanel.SetDock(badge,Dock.Right);
            label.Children.Add(badge);
            var name=FollowCompact(caption,12.5,WorkspacePalette.Ink);
            name.FontWeight=FontWeights.SemiBold;
            name.VerticalAlignment=VerticalAlignment.Center;
            name.TextTrimming=TextTrimming.CharacterEllipsis;
            label.Children.Add(name);
            var option = new GroupRecipientChoice { Caption=caption,Description=member.Name+" · "+member.Detail,
                Content=label,Template=GroupChoiceTemplate(),Tag=member.Key,IsChecked=false,
                MinHeight=38,MinWidth=93,Margin=new Thickness(0,2,7,4),
                Cursor=member.Available?Cursors.Hand:Cursors.Arrow,IsEnabled=member.Available,Opacity=member.Available?1:.61,
                VerticalContentAlignment=VerticalAlignment.Center,ToolTip=member.Name+"\n"+member.Detail };
            AutomationProperties.SetName(option,member.IsRole ? "选择队友 "+member.Name : "选择 "+member.Key);
            AutomationProperties.SetAutomationId(option,"group-recipient-"+member.Key);
            AutomationProperties.SetHelpText(option,option.Description);
            ToolTipService.SetShowOnDisabled(option,true);
            Action draw=delegate {
                bool chosen=option.IsChecked==true;
                name.Foreground=CreateBrush(chosen?WorkspacePalette.AccentText:WorkspacePalette.Ink);
                bool mentioned=chosen && Equals(option.DataContext,"mention");
                mark.Text=chosen ? (mentioned ? "@" : "✓") : member.Available ? "+" : "!";
                mark.Foreground=CreateBrush(chosen ? "#FFFFFF" : member.Available ? "#686D83" : "#955514");
                mark.FontSize=chosen?11:14;
                mark.FontWeight=FontWeights.SemiBold;
                badge.Background=CreateBrush(chosen?WorkspacePalette.Accent:"#F0F1F6");
            };
            option.Checked+=delegate {draw();};
            option.Unchecked+=delegate {draw();};
            option.DataContextChanged+=delegate {draw();};
            draw();
            return option;
        }

        // The group name is already shown above the conversation. Reserve space for the
        // individual bot name; the full label and binding type are available in the tooltip.
        private static string RecipientCaption(TaskGroupMember member)
        {
            if (!member.Named && !String.IsNullOrEmpty(member.Name) && member.Name.EndsWith("-"+member.Provider,StringComparison.Ordinal))
                return member.Provider+" · 主";
            return member.Name;
        }

        private sealed class GroupRecipientsBar
        {
            internal readonly DockPanel Root;
            internal readonly WrapPanel Choices=new WrapPanel();
            internal readonly ScrollViewer Viewport;
            internal readonly Button Clear;
            private readonly Button duration;
            private readonly TextBlock summary, lengthHint;
            private readonly Border direct;
            private readonly MainWindow owner;
            private int seconds;
            internal int Seconds {get {return seconds;}}
            internal string SendText="仅发 Dot";
            internal bool Fits {get;private set;}

            internal GroupRecipientsBar(MainWindow parent)
            {
                owner=parent;
                Root=new DockPanel {Margin=new Thickness(0,0,0,3)};
                AutomationProperties.SetName(Root,"群聊收件人");
                var strip=new DockPanel {Margin=new Thickness(0,0,0,2)};
                DockPanel.SetDock(strip,Dock.Top);Root.Children.Add(strip);
                duration=parent.TaskGroupButton("",WorkspacePalette.Surface,WorkspacePalette.Surface,WorkspacePalette.Muted);
                duration.FontSize=11.5;
                duration.MinHeight=28;
                duration.Padding=new Thickness(8,2,7,2);
                duration.Cursor=Cursors.Hand;
                AutomationProperties.SetAutomationId(duration,"group-undo-duration");
                ToolTipService.SetShowOnDisabled(duration,true);
                DockPanel.SetDock(duration,Dock.Right);strip.Children.Add(duration);
                Clear=parent.TaskGroupButton("清除手选",WorkspacePalette.Paper,WorkspacePalette.Paper,WorkspacePalette.AccentText);
                Clear.MinHeight=28;
                Clear.FontSize=11.5;
                Clear.Padding=new Thickness(7,2,7,2);
                Clear.Margin=new Thickness(0,0,3,0);
                Clear.Cursor=Cursors.Hand;
                Clear.ToolTip="只清除手动选择。正文中已确认的 @ 仍会收件。";
                AutomationProperties.SetAutomationId(Clear,"group-clear-manual");
                DockPanel.SetDock(Clear,Dock.Right);strip.Children.Add(Clear);
                lengthHint=FollowCompact("",11.5,"#A14B0E");
                lengthHint.Margin=new Thickness(5,0,5,0);
                lengthHint.VerticalAlignment=VerticalAlignment.Center;
                lengthHint.ToolTip="包括引用和来源说明。超出时请精简正文或摘录。";
                AutomationProperties.SetAutomationId(lengthHint,"group-length-hint");
                DockPanel.SetDock(lengthHint,Dock.Right);
                strip.Children.Add(lengthHint);
                var dot=FollowCompact("✓  管理员 Dot",12,"#315A83");
                dot.FontWeight=FontWeights.SemiBold;
                direct=new Border{CornerRadius=new CornerRadius(7),Background=CreateBrush("#EDF4FF"),
                    BorderBrush=CreateBrush("#C5D8ED"),BorderThickness=new Thickness(1),Child=dot,
                    Padding=new Thickness(8,3,8,3),Margin=new Thickness(0,0,8,0),VerticalAlignment=VerticalAlignment.Center,
                    Visibility=Visibility.Collapsed,ToolTip="默认发给管理员 Dot。点选或 @ 其他成员可一同分析。"};
                AutomationProperties.SetAutomationId(direct,"group-quote-admin");
                DockPanel.SetDock(direct,Dock.Left);strip.Children.Add(direct);
                summary=FollowCompact("选择回复成员",12,WorkspacePalette.Muted);
                summary.VerticalAlignment=VerticalAlignment.Center;
                summary.TextTrimming=TextTrimming.CharacterEllipsis;
                AutomationProperties.SetAutomationId(summary,"group-recipient-summary");
                AutomationProperties.SetLiveSetting(summary,AutomationLiveSetting.Polite);
                strip.Children.Add(summary);
                Viewport=new ScrollViewer {MaxHeight=94,Content=Choices,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Focusable=false};
                Root.Children.Add(Viewport);
                seconds=GroupSendPolicy.DefaultSeconds;
                try {seconds=GroupSendPolicy.Read(owner._services.DataDirectory);}
                catch (Exception e) {SettingsError(e);}
                UpdateDelay();
                duration.Click+=delegate {OpenDelay();};
            }

            private void SettingsError(Exception ex)
            {
                if (!(ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException ||
                    ex is ArgumentException || ex is InvalidOperationException)) throw ex;
                owner.ShowBanner("无法读写撤回时间，继续使用 "+seconds+" 秒。"+ex.Message,true);
            }

            private void UpdateDelay()
            {
                duration.Content="撤回 "+seconds+" 秒  ▾";
                duration.ToolTip="发送后 "+seconds+" 秒内可撤回，点击调整。仅影响 T3code 普通群消息。";
                AutomationProperties.SetName(duration,"设置群聊撤回时间，当前 "+seconds+" 秒");
            }

            private void OpenDelay()
            {
                var menu=new ContextMenu {PlacementTarget=duration,Placement=PlacementMode.Top,MinWidth=170};
                foreach (var value in GroupSendPolicy.Durations) {
                    var item=new MenuItem {Header=value+" 秒"+(value==GroupSendPolicy.DefaultSeconds?"  ·  默认":""),
                        IsChecked=value==seconds,MinHeight=34};
                    item.Click+=delegate {
                        if (!duration.IsEnabled || owner._services.UsesDemoData) return;
                        try {
                            seconds=GroupSendPolicy.Set(owner._services.DataDirectory,value);
                            UpdateDelay();
                        } catch(Exception ex) {SettingsError(ex);}
                    };
                    menu.Items.Add(item);
                }
                menu.IsOpen=true;
            }

            internal void Update(IList<CheckBox> choices,long length,bool quoted,bool soloQuote=false,bool adminOnly=false)
            {
                Fits=length<=GroupSendPolicy.BodyLimit;
                lengthHint.Visibility=quoted || length>=GroupSendPolicy.BodyLimit*.8 ? Visibility.Visible : Visibility.Collapsed;
                lengthHint.Text=Fits ? length+" / "+GroupSendPolicy.BodyLimit : "超出 "+(length-GroupSendPolicy.BodyLimit)+" 字";
                var chosen=choices.OfType<GroupRecipientChoice>().Where(c=>c.IsChecked==true).ToArray();
                int n=chosen.Length;
                Clear.Visibility=chosen.Any(c=>!Equals(c.DataContext,"mention"))?Visibility.Visible:Visibility.Collapsed;
                int available=choices.Count(c=>c.IsEnabled || c.IsChecked==true);
                direct.Visibility=soloQuote ? Visibility.Visible : Visibility.Collapsed;
                bool needReviewer=quoted && !soloQuote && n==0;
                string state=adminOnly ? (n==0?"仅交给 Dot 核对":"请移除其他成员") :
                    needReviewer ? "请选择下一轮互评成员" : soloQuote && n==0 ? "默认仅发 Dot  ·  可添加成员" : available==0 ? "仅 Dot 管理员" :
                    n==0 ? "选择回复成员  ·  可多选" : n==1 ? "已选 1 位成员" : "已选 "+n+" 位  ·  分别回复";
                if (n!=0) state+="   "+String.Join("、",chosen.Select(c=>c.Caption));
                if (state!=summary.Text) {
                    summary.Text=state;
                    summary.Foreground=CreateBrush(n==0?WorkspacePalette.Muted:WorkspacePalette.AccentText);
                    summary.FontWeight=n==0?FontWeights.Normal:FontWeights.SemiBold;
                }
                summary.ToolTip=needReviewer ? "互评需要选择下一轮成员。" : n==0 ? "不选其他成员时仅发给 Dot。" :
                    String.Join("\n",chosen.Select(c=>c.Description))+"\nDot 管理员自动同步";
                SendText=!Fits?"请精简内容":needReviewer?"请选择成员":adminOnly && n!=0?"请核对成员":n==0?"仅发 Dot":"发送给 "+n+" 位";
            }
        }
    }
}
