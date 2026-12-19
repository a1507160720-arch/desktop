using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DailyWorkDesk
{
    internal static class WorkspacePalette
    {
        internal const string Rail="#26223E", RailHover="#393353", RailText="#EDECF7", RailMuted="#BBB8D3";
        internal const string Accent="#6046CA", Selected="#ECE9FF", AccentText="#4C36AC";
        internal const string Paper="#FFFFFF", Surface="#F7F8FC", Line="#E4E5EF", Ink="#212237", Muted="#63677D";
        internal const string Green="#06745C", Red="#B32638";
    }

    public partial class MainWindow
    {
        private static Viewbox WorkspaceIcon(string key, string color, double size=17)
        {
            string data;
            switch (key)
            {
                case "展开": data="M9,5 L16,12 L9,19"; break;
                case "收起": data="M5,9 L12,16 L19,9"; break;
                case "项目看板": data="M3,4 H21 V20 H3 Z M9,4 V20 M15,4 V20 M5.5,8 H6.5 M11.5,8 H12.5 M17.5,8 H18.5"; break;
                case "待处理": data="M3,13 L6,5 H18 L21,13 V19 H3 Z M3,13 H8 L10,16 H14 L16,13 H21"; break;
                case "文件记录": data="M3,6 Q3,4 5,4 H10 L12,7 H19 Q21,7 21,9 V18 Q21,20 19,20 H5 Q3,20 3,18 Z M3,10 H21"; break;
                case "群聊": case "T3code": data="M10,3 L6,21 M18,3 L14,21 M4,9 H21 M3,15 H20"; break;
                case "成员": data="M14,8 A4,4 0 1 1 6,8 A4,4 0 1 1 14,8 M2,20 V18 Q2,14 10,14 Q18,14 18,18 V20 M17,5 Q23,8 17,11 M19,14 Q22,15 22,19"; break;
                case "智能体": data="M6,7 H18 Q21,7 21,10 V17 Q21,20 18,20 H6 Q3,20 3,17 V10 Q3,7 6,7 Z M12,7 V3 M10,3 H14 M8,12 V15 M16,12 V15"; break;
                case "新建": data="M12,4 V20 M4,12 H20"; break;
                case "搜索": data="M17,10 A7,7 0 1 1 3,10 A7,7 0 1 1 17,10 M15,15 L21,21"; break;
                case "模板": data="M3,4 H10 V10 H3 Z M14,4 H21 V10 H14 Z M3,14 H10 V20 H3 Z M14,14 H21 V20 H14 Z"; break;
                case "工作流": data="M3,5 H9 V11 H3 Z M15,13 H21 V19 H15 Z M9,8 H18 V13 M6,11 V16 H15"; break;
                case "确认": data="M4,12 L10,18 L20,6"; break;
                case "编辑": data="M4,15 L16,3 L21,8 L9,20 L3,21 Z M13,6 L18,11"; break;
                default: data="M5,5 H19 Q21,5 21,7 V16 Q21,18 19,18 H11 L6,21 V18 H5 Q3,18 3,16 V7 Q3,5 5,5 Z"; break;
            }
            var drawing=new Canvas { Width=24,Height=24 };
            drawing.Children.Add(new Path { Data=Geometry.Parse(data), Stroke=CreateBrush(color), StrokeThickness=1.8,
                StrokeStartLineCap=PenLineCap.Round, StrokeEndLineCap=PenLineCap.Round, StrokeLineJoin=PenLineJoin.Round });
            return new Viewbox { Child=drawing,Width=size,Height=size,VerticalAlignment=VerticalAlignment.Center,IsHitTestVisible=false };
        }

        private static StackPanel WorkspaceLabel(string icon,string caption,string color)
        {
            var row=new StackPanel { Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center };
            var symbol=WorkspaceIcon(icon,color);
            symbol.Margin=new Thickness(0,0,9,0);
            row.Children.Add(symbol);
            row.Children.Add(new TextBlock { Text=caption, VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis });
            return row;
        }

        private static FrameworkElement WorkspaceBrand()
        {
            var label=new StackPanel { Orientation=Orientation.Horizontal, VerticalAlignment=VerticalAlignment.Center };
            var logo=new Grid { Width=31,Height=31,Margin=new Thickness(0,0,10,0) };
            logo.Children.Add(new Border { Background=CreateBrush("#755BE6"),CornerRadius=new CornerRadius(9) });
            var strokes=new Canvas { Width=22,Height=22 };
            strokes.Children.Add(new Path { Data=Geometry.Parse("M3,5 H9 V9 H3 Z M12,5 H19 V9 H12 Z M3,12 H9 V17 H3 Z"),
                Fill=Brushes.White });
            strokes.Children.Add(new Path { Data=Geometry.Parse("M12,14 L15,17 L20,11"), Stroke=CreateBrush("#B4F6E0"),
                StrokeThickness=2.1, StrokeLineJoin=PenLineJoin.Round, StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round });
            logo.Children.Add(strokes);
            label.Children.Add(logo);
            label.Children.Add(new TextBlock { Text="T3code",FontSize=17,FontWeight=FontWeights.SemiBold,
                Foreground=Brushes.White, VerticalAlignment=VerticalAlignment.Center });
            return label;
        }

        private static TextBlock WorkspaceSection(string caption)
        {
            var title=FollowCompact(caption,11.5,WorkspacePalette.RailMuted);
            title.FontWeight=FontWeights.SemiBold;
            title.Margin=new Thickness(11,15,0,6);
            return title;
        }

        private static TextBlock FieldHeading(string text)
        {
            var heading=FollowCompact(text,12.5,WorkspacePalette.Ink);
            heading.Margin=new Thickness(0,0,0,6);
            heading.FontWeight=FontWeights.SemiBold;
            return heading;
        }

        private static UIElement WorkspacePlaceholder(TextBox field,string hint)
        {
            var wrap=new Grid();
            wrap.Children.Add(field);
            var ghost=FollowText(hint,"#777C91");
            ghost.FontSize=12.5;
            ghost.Margin=new Thickness(field.Padding.Left+2,field.Padding.Top+1,12,5);
            ghost.Visibility=field.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
            ghost.VerticalAlignment=VerticalAlignment.Top;
            ghost.IsHitTestVisible=false;
            field.TextChanged+=delegate { ghost.Visibility=field.Text.Length==0?Visibility.Visible:Visibility.Collapsed; };
            wrap.Children.Add(ghost);
            return wrap;
        }

        private static Button WorkspaceAction(string caption,string accessible,bool primary=false)
        {
            var button=MakeActionButton(caption,primary?WorkspacePalette.Accent:WorkspacePalette.Paper,
                primary?WorkspacePalette.Paper:WorkspacePalette.Ink,primary?WorkspacePalette.Accent:WorkspacePalette.Line);
            button.FontWeight=FontWeights.SemiBold;
            button.MinWidth=72;
            button.Height=35;
            button.Padding=new Thickness(14,0,14,0);
            AutomationProperties.SetName(button,accessible);
            return button;
        }
    }
}
