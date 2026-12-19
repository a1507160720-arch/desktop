using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    // Layout is independent of roster and message state. All sizes are device-independent.
    internal sealed class GroupPaneLayout
    {
        internal const double MinFeed=330, MinMembers=158, MinFiles=196;
        internal readonly bool Inline, CanDock;
        internal readonly double Members, Files, MaxMembers, MaxFiles;
        internal GroupPaneLayout(double width, bool? filesRequested, double? preferredMembers, double? preferredFiles)
        {
            CanDock=width>=MinMembers+MinFeed+MinFiles;
            Inline=CanDock && (filesRequested ?? width>=870);
            double available=width-MinFeed;
            MaxMembers=Math.Max(MinMembers,Math.Min(315,Math.Min(width*.34,available-(Inline?MinFiles:0))));
            Members=Math.Max(MinMembers,Math.Min(MaxMembers,preferredMembers ?? (width<870?196:228)));
            MaxFiles=Inline?Math.Max(MinFiles,Math.Min(445,Math.Min(width*.43,available-Members))):0;
            Files=Inline?Math.Max(MinFiles,Math.Min(MaxFiles,preferredFiles ?? (width<1040?226:272))):0;
        }
    }

    public partial class MainWindow
    {
        private static void BindGroupPanes(Grid layout, ColumnDefinition leftColumn, ColumnDefinition rightColumn,
            FrameworkElement right, GridSplitter leftGrip, GridSplitter rightGrip, FrameworkElement badge, Button toggle, Button expanded)
        {
            bool? requested=null;
            double? preferredLeft=null,preferredRight=null;
            Action arrange=delegate {
                var panes=new GroupPaneLayout(layout.ActualWidth,requested,preferredLeft,preferredRight);
                leftColumn.MinWidth=GroupPaneLayout.MinMembers;
                leftColumn.MaxWidth=panes.MaxMembers;
                leftColumn.Width=new GridLength(panes.Members);
                rightColumn.MinWidth=panes.Inline?GroupPaneLayout.MinFiles:0;
                rightColumn.MaxWidth=panes.MaxFiles;
                rightColumn.Width=new GridLength(panes.Files);
                right.Visibility=rightGrip.Visibility=panes.Inline?Visibility.Visible:Visibility.Collapsed;
                badge.Visibility=layout.ActualWidth-panes.Members-panes.Files<355?Visibility.Collapsed:Visibility.Visible;
                toggle.Background=CreateBrush(panes.Inline?WorkspacePalette.Selected:WorkspacePalette.Paper);
                toggle.BorderBrush=CreateBrush(panes.Inline?WorkspacePalette.Selected:WorkspacePalette.Line);
                toggle.ToolTip=panes.Inline?"收起群聊文件":panes.CanDock?"显示群聊文件":"打开群聊文件";
                AutomationProperties.SetName(toggle,(string)toggle.ToolTip);
            };
            leftGrip.DragCompleted+=delegate { preferredLeft=leftColumn.ActualWidth; arrange(); };
            rightGrip.DragCompleted+=delegate { preferredRight=rightColumn.ActualWidth; arrange(); };
            layout.SizeChanged+=delegate { arrange(); };
            toggle.Click+=delegate {
                if (layout.ActualWidth<GroupPaneLayout.MinMembers+GroupPaneLayout.MinFiles+GroupPaneLayout.MinFeed)
                {
                    expanded.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    return;
                }
                requested=right.Visibility!=Visibility.Visible;
                arrange();
            };
        }

        private static FrameworkElement GroupWelcome(bool selected)
        {
            var body=new StackPanel { Margin=new Thickness(15,25,15,16), MaxWidth=345, HorizontalAlignment=HorizontalAlignment.Center };
            var symbol=new Border { Background=CreateBrush(WorkspacePalette.Selected),CornerRadius=new CornerRadius(14),
                Width=48,Height=48,HorizontalAlignment=HorizontalAlignment.Center,Child=WorkspaceIcon("群聊",WorkspacePalette.Accent,25) };
            body.Children.Add(symbol);
            var headline=FollowText(selected?"开始这场群聊":"选择一个群聊",WorkspacePalette.Ink);
            headline.FontSize=17;
            headline.TextAlignment=TextAlignment.Center;
            headline.FontWeight=FontWeights.SemiBold;
            headline.Margin=new Thickness(0,13,0,5);
            body.Children.Add(headline);
            var explanation=FollowText(selected?"输入 @ 选择队友，或在左侧添加新的 bot。":"从左侧选择工作，查看该群的成员、消息和文件。",WorkspacePalette.Muted);
            explanation.TextAlignment=TextAlignment.Center;
            body.Children.Add(explanation);
            return body;
        }

        private static Style GroupChannelStyle()
        {
            var row=new FrameworkElementFactory(typeof(Border),"Channel");
            row.SetValue(Border.CornerRadiusProperty,new CornerRadius(7));
            row.SetValue(Border.BackgroundProperty,Brushes.Transparent);
            row.SetValue(Border.PaddingProperty,new Thickness(7,5,6,5));
            row.SetValue(Border.BorderThicknessProperty,new Thickness(1));
            row.SetValue(Border.BorderBrushProperty,Brushes.Transparent);
            var content=new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);
            row.AppendChild(content);
            var template=new ControlTemplate(typeof(ListBoxItem)) { VisualTree=row };
            var hover=new Trigger { Property=UIElement.IsMouseOverProperty, Value=true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty,CreateBrush("#EEEDF6"),"Channel"));
            template.Triggers.Add(hover);
            var selected=new Trigger { Property=ListBoxItem.IsSelectedProperty,Value=true };
            selected.Setters.Add(new Setter(Border.BackgroundProperty,CreateBrush("#E5DFFF"),"Channel"));
            selected.Setters.Add(new Setter(Control.ForegroundProperty,CreateBrush(WorkspacePalette.AccentText)));
            selected.Setters.Add(new Setter(Control.FontWeightProperty,FontWeights.SemiBold));
            template.Triggers.Add(selected);
            var focus=new Trigger { Property=UIElement.IsKeyboardFocusedProperty, Value=true };
            focus.Setters.Add(new Setter(Border.BorderBrushProperty,CreateBrush(WorkspacePalette.Accent),"Channel"));
            template.Triggers.Add(focus);
            var items=new Style(typeof(ListBoxItem));
            items.Setters.Add(new Setter(Control.TemplateProperty,template));
            items.Setters.Add(new Setter(FrameworkElement.CursorProperty,Cursors.Hand));
            items.Setters.Add(new Setter(FrameworkElement.ToolTipProperty,new System.Windows.Data.Binding("Title")));
            items.Setters.Add(new Setter(FrameworkElement.MinHeightProperty,33.0));
            items.Setters.Add(new Setter(FrameworkElement.MarginProperty,new Thickness(0,1,0,1)));
            items.Setters.Add(new Setter(Control.ForegroundProperty,CreateBrush(WorkspacePalette.Ink)));
            items.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty,HorizontalAlignment.Stretch));
            items.Setters.Add(new Setter(AutomationProperties.NameProperty,new System.Windows.Data.Binding("Title")));
            return items;
        }
    }
}
