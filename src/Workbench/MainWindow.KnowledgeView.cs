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
        private sealed partial class KnowledgeBrowser
        {
            private const string CanvasColor="#101827", Panel="#1B283B", Line="#35445D", Ink="#F3F6FF",
                Quiet="#ACBCD4", Blue="#336EE6", Active="#253B5D", Mint="#8EE2C2";
            private readonly MainWindow owner;
            internal readonly Window Window;
            private readonly DockPanel side=new DockPanel(),main=new DockPanel();
            private readonly StackPanel list=new StackPanel(), content=new StackPanel();
            private readonly ScrollViewer files=new ScrollViewer(), preview=new ScrollViewer();
            private readonly Grid detail=new Grid();
            private readonly WrapPanel filters=new WrapPanel(), actions=new WrapPanel();
            private readonly TextBlock heading=Label("任务知识库",20,Ink), summary=Label("",12), result=Label("",12),
                state=Label("",12), receipt=Label("",11), caption=Label("",15,Ink), count=Label("",12);
            private readonly TextBox search=Input("搜索知识文件"),find=Input("搜索当前知识文件"),editor=Input("知识文件源文本");
            private readonly Button add,fromGroup,send,update,open,history,visual,source,save,restore,reset,reload;
            private readonly Button formats;
            private readonly Dictionary<string,Button> facets=new Dictionary<string,Button>();
            private static readonly string[] Categories={"全部","术语表","硬规则","参考文档"};

            private static TextBlock Label(string text,double size,string color=Quiet)
            {
                return new TextBlock { Text=text,FontSize=size,Foreground=CreateBrush(color),
                    TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center };
            }
            private static TextBox Input(string title)
            {
                var box=new TextBox{Background=Brushes.Transparent,Foreground=CreateBrush(Ink),CaretBrush=CreateBrush(Ink),
                    SelectionBrush=CreateBrush(Blue),BorderThickness=new Thickness(0),FontSize=13,MaxLength=220,
                    Padding=new Thickness(4,5,3,5),VerticalContentAlignment=VerticalAlignment.Center,ToolTip=title};
                AutomationProperties.SetName(box,title);
                return box;
            }
            private static Border Frame(UIElement child,string bg,string edge,int radius=8)
            {
                return new Border{Background=CreateBrush(bg),BorderBrush=CreateBrush(edge),BorderThickness=new Thickness(1),
                    CornerRadius=new CornerRadius(radius),Child=child};
            }
            private static void DockIn(DockPanel container,UIElement item,Dock dock)
            {
                DockPanel.SetDock(item,dock);container.Children.Add(item);
            }
            private Button ActionButton(string text,bool primary=false)
            {
                var b=owner.TaskGroupButton(text,primary?Blue:"#213047",primary?Blue:Line,Ink);
                b.Padding=new Thickness(10,5,10,5);
                b.MinHeight=32;b.FontSize=12.5;b.Cursor=Cursors.Hand;
                return b;
            }
            private static Border Field(TextBox box,string hint)
            {
                var grid=new Grid();
                grid.Children.Add(box);
                var label=Label(hint,12.5);
                label.Margin=new Thickness(5,0,2,0);label.IsHitTestVisible=false;
                grid.Children.Add(label);
                box.TextChanged+=delegate{label.Visibility=box.Text.Length==0?Visibility.Visible:Visibility.Collapsed;};
                var row=new DockPanel();
                var icon=WorkspaceIcon("搜索",Quiet,15);icon.Margin=new Thickness(9,0,0,0);
                DockIn(row,icon,Dock.Left);row.Children.Add(grid);
                var border=Frame(row,"#1C293C","#41516B");
                box.IsKeyboardFocusWithinChanged+=delegate{border.BorderBrush=CreateBrush(box.IsKeyboardFocusWithin?"#71A6FF":"#41516B");};
                border.MinHeight=34;return border;
            }

            private KnowledgeBrowser(MainWindow parent,string title)
            {
                owner=parent;
                var root=new Grid { Background=CreateBrush(CanvasColor),UseLayoutRounding=true };
                if(!SystemParameters.HighContrast)
                    using(var style=typeof(MainWindow).Assembly.GetManifestResourceStream("DailyWorkDesk.KnowledgeChrome.xaml"))
                        root.Resources.MergedDictionaries.Add((ResourceDictionary)System.Windows.Markup.XamlReader.Load(style));
                root.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(274)});
                root.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
                Window=new Window {Title="任务知识库 · "+title,Width=Math.Min(1210,SystemParameters.WorkArea.Width-24),
                    Height=Math.Min(754,SystemParameters.WorkArea.Height-32),MinWidth=780,MinHeight=510,Content=root,
                    ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.CenterOwner,Background=CreateBrush(CanvasColor),
                    FontFamily=new FontFamily("Microsoft YaHei UI"),Foreground=CreateBrush(Ink)};
                var rail=new Border { Background=CreateBrush(Panel),BorderBrush=CreateBrush(Line),BorderThickness=new Thickness(0,0,1,0),
                    Padding=new Thickness(15,18,13,8),Child=side };
                root.Children.Add(rail);
                Grid.SetColumn(main,1);root.Children.Add(main);
                add=ActionButton("＋  新建 / 导入文件",true);add.FontSize=14;add.MinHeight=38;add.FontWeight=FontWeights.SemiBold;
                DockIn(side,add,Dock.Top);
                fromGroup=ActionButton("从群聊文件添加");fromGroup.Margin=new Thickness(0,8,0,0);
                fromGroup.ToolTip="选择本群已归档的文件，保存一份独立副本";
                DockIn(side,fromGroup,Dock.Top);
                var hint=Label("也可拖入文档、表格或图片",11.5);
                hint.Margin=new Thickness(0,9,0,12);hint.HorizontalAlignment=HorizontalAlignment.Center;
                DockIn(side,hint,Dock.Top);side.AllowDrop=true;
                DockIn(side,Field(search,"文件名、类型或文本内容"),Dock.Top);
                filters.Margin=new Thickness(0,6,0,9);
                foreach(var category in Categories){
                    var key=category;
                    var b=ActionButton(key);b.MinHeight=26;b.Padding=new Thickness(8,2,8,2);
                    b.FontSize=11.5;b.Margin=new Thickness(0,5,5,0);
                    b.Click+=delegate{if(!Busy && !Dirty){kind=key;Filter(null);}};
                    facets.Add(key,b);filters.Children.Add(b);
                }
                DockIn(side,filters,Dock.Top);
                var line=new Border {Height=1,Background=CreateBrush(Line)};
                DockIn(side,line,Dock.Top);
                var sub=new DockPanel{Margin=new Thickness(0,10,0,7)};
                formats=ActionButton("全部格式  ▾");
                formats.MinHeight=26;formats.Padding=new Thickness(8,2,8,2);formats.FontSize=11.5;
                AutomationProperties.SetName(formats,"按文件格式筛选");
                DockIn(sub,formats,Dock.Right);sub.Children.Add(count);DockIn(side,sub,Dock.Top);
                files.Content=list;files.VerticalScrollBarVisibility=ScrollBarVisibility.Auto;
                files.HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled;
                side.Children.Add(files);

                var footer=new DockPanel{LastChildFill=true};
                save=ActionButton("保存并发布",true);reset=ActionButton("撤销编辑");restore=ActionButton("恢复此版本",true);
                foreach(var b in new[]{save,reset,restore}){b.Margin=new Thickness(7,0,0,0);DockIn(footer,b,Dock.Right);}
                var info=new StackPanel {VerticalAlignment=VerticalAlignment.Center};
                state.TextWrapping=TextWrapping.Wrap;state.MaxHeight=52;state.LineHeight=17;
                info.Children.Add(state);info.Children.Add(receipt);footer.Children.Add(info);
                var foot=new Border {Child=footer,Background=CreateBrush(Panel),Padding=new Thickness(18,11,18,11),
                    BorderThickness=new Thickness(0,1,0,0),BorderBrush=CreateBrush(Line)};
                DockIn(main,foot,Dock.Bottom);
                var header=new StackPanel {Margin=new Thickness(19,18,19,0)};
                var titleRow=new DockPanel();
                send=ActionButton("发送到群聊",true);update=ActionButton("更新文件");open=ActionButton("本地打开");
                update.BorderBrush=CreateBrush("#518BEB");update.Foreground=CreateBrush("#CBE0FF");
                history=ActionButton("版本历史");
                foreach(var b in new[]{send,update,open,history}){
                    b.Margin=new Thickness(0,0,6,5);actions.Children.Add(b);
                }
                var labels=new StackPanel();
                heading.FontWeight=FontWeights.SemiBold;
                summary.Margin=new Thickness(0,5,0,0);
                summary.TextWrapping=TextWrapping.Wrap;
                labels.Children.Add(heading);labels.Children.Add(summary);
                labels.Margin=new Thickness(0,0,8,8);
                DockIn(titleRow,actions,Dock.Right);titleRow.Children.Add(labels);header.Children.Add(titleRow);
                var divider=new Border {Height=1,Margin=new Thickness(0,10,0,15),Background=CreateBrush(Line)};
                header.Children.Add(divider);
                var toolbar=new DockPanel();
                var choices=new StackPanel{Orientation=Orientation.Horizontal};
                visual=ActionButton("可视化视图");source=ActionButton("源文件");reload=ActionButton("刷新");
                foreach(var b in new[]{reload,visual,source}){b.Margin=new Thickness(5,0,0,0);choices.Children.Add(b);}
                DockIn(toolbar,choices,Dock.Right);
                var field=Field(find,"搜索当前文件内容");field.MaxWidth=285;
                toolbar.Children.Add(field);header.Children.Add(toolbar);
                DockIn(main,header,Dock.Top);
                var area=new DockPanel();
                var bar=new DockPanel {Margin=new Thickness(17,14,17,14)};
                DockIn(bar,result,Dock.Right);
                caption.FontWeight=FontWeights.SemiBold;bar.Children.Add(caption);
                DockIn(area,bar,Dock.Top);
                DockIn(area,new Border{Height=1,Background=CreateBrush(Line)},Dock.Top);
                editor.MaxLength=0;editor.AcceptsReturn=true;editor.AcceptsTab=true;editor.VerticalContentAlignment=VerticalAlignment.Top;
                editor.TextWrapping=TextWrapping.Wrap;editor.VerticalScrollBarVisibility=ScrollBarVisibility.Auto;
                editor.FontFamily=new FontFamily("Consolas, Microsoft YaHei UI");editor.Padding=new Thickness(16,12,16,12);
                content.Margin=new Thickness(18,0,18,14);
                preview.Content=content;preview.VerticalScrollBarVisibility=ScrollBarVisibility.Auto;
                preview.HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled;
                detail.Children.Add(preview);detail.Children.Add(editor);area.Children.Add(detail);
                var frame=Frame(area,Panel,Line,10);frame.Margin=new Thickness(19,15,19,16);
                main.Children.Add(frame);
                Action fit=()=>{
                    bool small=root.ActualWidth<1130;
                    DockPanel.SetDock(actions,small?Dock.Bottom:Dock.Right);
                    root.ColumnDefinitions[0].Width=new GridLength(root.ActualWidth<940 ? 238:274);
                    field.Width=Math.Max(130,Math.Min(280,root.ActualWidth-root.ColumnDefinitions[0].Width.Value-308));
                    field.HorizontalAlignment=HorizontalAlignment.Left;
                    // DockPanel reserves a row for wrapped controls on narrow windows.
                    actions.MaxWidth=small ? Math.Max(420,root.ActualWidth-root.ColumnDefinitions[0].Width.Value-44) : 507;
                };
                root.SizeChanged+=delegate{fit();};
                Window.PreviewKeyDown+=(sender,e)=>{
                    if(e.Key==Key.Escape && !Busy){e.Handled=true;Window.Close();}
                    else if(e.Key==Key.F && Keyboard.Modifiers==ModifierKeys.Control && find.IsEnabled){
                        e.Handled=true;find.Focus();find.SelectAll();
                    }
                };
            }

            private Button FileCard(KnowledgeItem item,bool selected)
            {
                var f=item.File;
                var card=ActionButton("");
                card.Padding=new Thickness(9,9,7,9);card.Margin=new Thickness(0,0,3,4);
                card.Background=CreateBrush(selected?Active:Panel);
                card.BorderBrush=CreateBrush(selected?"#80A6FF":Panel);
                card.BorderThickness=new Thickness(selected?3:1,1,1,1);
                card.HorizontalContentAlignment=HorizontalAlignment.Stretch;
                var row=new DockPanel();string type,color;
                var icon=BuildDocumentFileIcon(f.Name,false,out type,out color,galleryIcon:true);
                icon.Width=29;icon.Height=34;icon.VerticalAlignment=VerticalAlignment.Top;
                icon.Margin=new Thickness(0,1,9,0);DockIn(row,icon,Dock.Left);
                var body=new StackPanel();
                var name=Label(f.Name,13,Ink);name.FontWeight=FontWeights.SemiBold;
                name.TextWrapping=TextWrapping.Wrap;name.LineHeight=18;name.MaxHeight=36;
                body.Children.Add(name);
                var stamp=Label(item.Issue!=null?"文件待核对":"v"+f.Version+"  ·  "+KnowledgeFormats.Size(item.Bytes)+"  ·  "+DateLabel(item.Updated),11);
                stamp.Margin=new Thickness(0,3,0,5);body.Children.Add(stamp);
                var tags=new WrapPanel();
                tags.Children.Add(Tag(item.Kind,item.Kind=="术语表"?0:item.Kind=="硬规则"?1:2));
                body.Children.Add(tags);
                row.Children.Add(body);card.Content=row;
                card.ToolTip=f.Name+"\n"+item.Format+" · v"+f.Version+" · "+item.Updated.ToString("yyyy-MM-dd HH:mm:ss");
                AutomationProperties.SetName(card,"知识文件 "+f.Name+" v"+f.Version);
                card.Click+=delegate{if(!Dirty && !Busy)Guard(()=>Select(item,item.File));};
                if(item.Issue==null && drag!=null)drag.Bind(card,work,f);
                card.Tag=f.Id;
                return card;
            }
            private static string DateLabel(DateTime dt)
            {
                return dt.Year==DateTime.Today.Year?dt.ToString("MM-dd HH:mm"):dt.ToString("yyyy-MM-dd");
            }
            private static Border Tag(string value,int tone)
            {
                var fill=new[]{"#254468","#4E412F","#39365C","#1D4744","#582F40"};
                var fg=new[]{"#AFD6FF","#FFDA91","#DDC7FF","#93ECCC","#FFB8C2"};
                var label=Label(value,11,fg[tone]);
                label.Margin=new Thickness(6,2,6,2);label.TextWrapping=TextWrapping.Wrap;label.MaxWidth=235;
                var tag=Frame(label,fill[tone],fill[tone],6);tag.Margin=new Thickness(0,0,5,0);
                return tag;
            }
        }
    }
}
