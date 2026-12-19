using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private sealed class GroupKnowledgeCard
        {
            internal Border Root;
            internal Button Manage;
            internal Button[] Sections;
            internal Action<TaskKnowledge,string> Update;
            internal Action Loaded;
            internal Action<string,string> Open;
            internal KnowledgeCardDrag Drag;
            internal KnowledgeItem[] Items=new KnowledgeItem[0];
        }

        private Button KnowledgeLink(KnowledgeItem entry,Action open,int? sent=null)
        {
            var file=entry.File;
            var card=TaskGroupButton("",WorkspacePalette.Surface,WorkspacePalette.Line,WorkspacePalette.Ink);
            card.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            card.Margin=new Thickness(0,4,0,2);
            card.Padding=new Thickness(7,6,7,6);
            var body=new DockPanel();
            string kind,color;
            var icon=BuildDocumentFileIcon(file.Name,false,out kind,out color,galleryIcon:true);
            icon.Width=26;icon.Height=32;
            icon.Margin=new Thickness(0,0,7,0);
            DockPanel.SetDock(icon,Dock.Left);body.Children.Add(icon);
            var info=new StackPanel();
            var name=FollowCompact(file.Name,12);
            name.FontWeight=FontWeights.SemiBold;
            info.Children.Add(name);
            string detail=sent.HasValue ? "发送时 v"+sent.Value+"   ·   最新 v"+file.Version :
                "v"+file.Version+"   ·   "+entry.Updated.ToString("MM-dd HH:mm");
            info.Children.Add(FollowCompact(entry.Issue==null ? detail : "文件待核对",11,WorkspacePalette.Muted));
            if(sent.HasValue)info.Children.Add(FollowCompact(entry.Format+"   ·   "+KnowledgeFormats.Size(entry.Bytes)+"   ·   "+entry.Updated.ToString("MM-dd HH:mm"),11,WorkspacePalette.Muted));
            body.Children.Add(info);
            card.Content=body;
            card.ToolTip=file.Name+"\n"+entry.Kind+" · "+entry.Format+" · "+KnowledgeFormats.Size(entry.Bytes)+" · v"+file.Version+
                "\n"+(entry.Issue ?? "打开知识库查看、更新或恢复历史版本");
            AutomationProperties.SetName(card,"打开知识文件 "+file.Name+" · 最新 v"+file.Version);
            card.Click+=delegate{open();};
            return card;
        }

        private GroupKnowledgeCard BuildGroupKnowledgeCard()
        {
            var card=new GroupKnowledgeCard();
            var stack=new StackPanel();
            var header=new DockPanel();
            var count=FollowCompact("",11,WorkspacePalette.Muted);
            DockPanel.SetDock(count,Dock.Right);header.Children.Add(count);
            var title=FollowCompact("任务知识库",13,WorkspacePalette.Ink);
            title.FontWeight=FontWeights.SemiBold;header.Children.Add(title);stack.Children.Add(header);
            var sections=new WrapPanel { Margin=new Thickness(0,5,0,1) };
            stack.Children.Add(sections);
            var labels=new[]{"术语表","硬规则","参考文档"};
            card.Sections=labels.Select(x=>{
                var button=TaskGroupButton(x,WorkspacePalette.Paper,WorkspacePalette.Line,WorkspacePalette.Muted);
                button.Padding=new Thickness(5,3,5,3);button.MinHeight=25;button.FontSize=11;
                button.Margin=new Thickness(0,2,3,2);
                AutomationProperties.SetName(button,"知识库 · "+x);
                sections.Children.Add(button);
                return button;
            }).ToArray();
            var recent=new StackPanel();
            stack.Children.Add(recent);
            card.Manage=TaskGroupButton("管理知识库",WorkspacePalette.Selected,WorkspacePalette.Selected,WorkspacePalette.AccentText);
            card.Manage.Margin=new Thickness(0,7,0,0);
            stack.Children.Add(card.Manage);
            card.Root=TaskGroupCard(stack,WorkspacePalette.Paper);
            card.Root.BorderBrush=CreateBrush(WorkspacePalette.Line);
            card.Root.Margin=new Thickness(3,7,3,10);
            int generation=0;
            card.Update=async (kb,work)=>{
                int request=++generation;
                recent.Children.Clear();
                card.Items=new KnowledgeItem[0];
                card.Manage.IsEnabled=work!=null;
                count.Text="";
                card.Root.ToolTip=null;
                var totals=new int[3];
                for(int i=0;i<labels.Length;i++){
                    card.Sections[i].Content=labels[i];card.Sections[i].IsEnabled=work!=null;
                }
                if(work!=null){
                    try{
                        var data=await System.Threading.Tasks.Task.Run(()=>{
                            string stamp;
                            var entries=kb.Library(work,false);
                            var content=kb.Edit(work,out stamp);
                            return new {entries,content,stamp};
                        });
                        if(request!=generation)return;
                        var files=card.Items=data.entries;
                        string version=data.stamp;
                        var snapshot=data.content;
                        totals[0]=snapshot.Facts.Count;
                        totals[1]=snapshot.Rules.Length;
                        totals[2]=files.Length>0 ? files.Count(f=>f.Kind=="参考文档") : snapshot.Documents.Length;
                        count.Text=files.Length>0?files.Length+" 份":(version=="-"?"":"本机");
                        foreach(var item in files.Take(2)){
                            var doc=item;
                            var link=KnowledgeLink(item,()=>{if(card.Open!=null)card.Open(work,doc.File.Id);});
                            if(doc.Issue==null && card.Drag!=null)card.Drag.Bind(link,work,doc.File);
                            recent.Children.Add(link);
                        }
                        if(files.Length==0 && totals.All(n=>n==0))
                            recent.Children.Add(FollowCompact("从本群文件或本机添加",11,WorkspacePalette.Muted));
                    } catch(Exception e) {
                        if(request!=generation)return;
                        count.Text="待核对";card.Root.ToolTip=e.Message;
                    }
                }
                for(int i=0;i<labels.Length;i++){
                    var button=card.Sections[i];button.IsEnabled=work!=null;
                    button.Content=labels[i]+" "+totals[i];
                    button.ToolTip=labels[i]+(i==2?" · 文档份数":" · 条目数");
                }
                if(work!=null && card.Loaded!=null)card.Loaded();
            };
            return card;
        }
    }
}
