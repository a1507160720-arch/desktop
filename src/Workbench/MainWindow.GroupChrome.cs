using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    // Only a collapsed T3code workspace moves its navigation into the header.
    // The released space is reserved for the group list and feed, not auto-opening files.
    internal static class WorkspaceLayout
    {
        internal const double RailWidth = 204;
        internal static bool InHeader(bool groupView, bool expanded) { return groupView && !expanded; }
    }

    // Width is the actual group viewport in DIP. Explicit splitter sizes take priority.
    internal sealed class GroupPaneLayout
    {
        internal const double MinFeed=330, MinMembers=158, MinFiles=196;
        internal const double AutoFilesWidth=870;
        internal readonly bool Inline, CanDock;
        internal readonly double Members, Files, MaxMembers, MaxFiles;

        internal GroupPaneLayout(double width, bool? filesRequested, double? preferredMembers,
            double? preferredFiles, bool navigationInHeader=false)
        {
            double referenceWidth=width-(navigationInHeader?WorkspaceLayout.RailWidth:0);
            bool wide=referenceWidth>=AutoFilesWidth;
            CanDock=width>=MinMembers+MinFeed+MinFiles;
            Inline=CanDock && (filesRequested ?? wide);
            double available=width-MinFeed;
            double normal=wide?228:196;
            double target=navigationInHeader?normal+128:normal;
            double limit=navigationInHeader?Math.Min(460,width*.4):Math.Min(315,width*.34);
            MaxMembers=Math.Max(MinMembers,Math.Min(limit,available-(Inline?MinFiles:0)));
            Members=Math.Max(MinMembers,Math.Min(MaxMembers,preferredMembers ?? target));
            MaxFiles=Inline?Math.Max(MinFiles,Math.Min(445,Math.Min(width*.43,available-Members))):0;
            Files=Inline?Math.Max(MinFiles,Math.Min(MaxFiles,preferredFiles ?? (referenceWidth<1040?226:272))):0;
        }
    }

    public partial class MainWindow
    {
        private void BindGroupPanes(Grid layout, ColumnDefinition leftColumn, ColumnDefinition rightColumn,
            FrameworkElement right, GridSplitter leftGrip, GridSplitter rightGrip, FrameworkElement badge, Button toggle, Button expanded)
        {
            bool? requested=null;
            double? preferredRail=null,preferredHeader=null,preferredRight=null;
            GroupPaneLayout panes=null;
            Action arrange=delegate {
                if (layout.ActualWidth<=0) return;
                bool header=GroupNavigationInHeader;
                panes=new GroupPaneLayout(layout.ActualWidth,requested,header?preferredHeader:preferredRail,preferredRight,header);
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
            leftGrip.DragCompleted+=delegate {
                if(GroupNavigationInHeader) preferredHeader=leftColumn.ActualWidth;
                else preferredRail=leftColumn.ActualWidth;
                arrange();
            };
            rightGrip.DragCompleted+=delegate { preferredRight=rightColumn.ActualWidth; arrange(); };
            layout.Loaded+=delegate { arrange(); };
            layout.SizeChanged+=delegate { arrange(); };
            toggle.Click+=delegate {
                if (panes==null || !panes.CanDock)
                {
                    expanded.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    return;
                }
                requested=right.Visibility!=Visibility.Visible;
                arrange();
            };
        }

        // Keep all three actions keyboard-accessible, including on a manually narrowed rail.
        private static Grid GroupMembersHeader(TextBlock title, Button bindings, Button manage, Button add)
        {
            var header=new Grid { Margin=new Thickness(14,9,10,7) };
            header.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
            header.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition());
            for(int i=0;i<3;i++) header.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
            title.VerticalAlignment=VerticalAlignment.Center;
            title.TextTrimming=TextTrimming.CharacterEllipsis;
            header.Children.Add(title);
            header.Children.Add(bindings);
            Grid.SetColumn(manage,2);
            Grid.SetColumn(add,3);
            header.Children.Add(manage);
            header.Children.Add(add);
            Action<bool> place = inline => {
                Grid.SetRow(bindings,inline?0:1);
                Grid.SetColumn(bindings,inline?1:0);
                Grid.SetColumnSpan(bindings,inline?1:4);
                bindings.Margin=inline ? new Thickness(3,0,3,0) : new Thickness(0,4,0,0);
            };
            place(false);
            header.SizeChanged+=delegate(object sender,SizeChangedEventArgs e) {
                if(e.WidthChanged) place(e.NewSize.Width>=244);
            };
            return header;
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
            // A recycling list can retain the previous, wider extent after a rail resize.
            // Bound each row to the visible viewport so its badge stays left of the scrollbar.
            items.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Left));
            items.Setters.Add(new Setter(FrameworkElement.WidthProperty,new System.Windows.Data.Binding("ActualWidth") {
                RelativeSource=new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor,
                    typeof(ScrollContentPresenter),1), FallbackValue=Double.NaN }));
            items.Setters.Add(new Setter(FrameworkElement.MinHeightProperty,33.0));
            items.Setters.Add(new Setter(FrameworkElement.MarginProperty,new Thickness(0,1,0,1)));
            items.Setters.Add(new Setter(Control.ForegroundProperty,CreateBrush(WorkspacePalette.Ink)));
            items.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty,HorizontalAlignment.Stretch));
            items.Setters.Add(new Setter(AutomationProperties.NameProperty,new System.Windows.Data.Binding("Title")));
            return items;
        }
    }
}
