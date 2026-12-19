using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private sealed partial class KnowledgeBrowser
        {
            private void WireImports()
            {
                add.Click+=delegate{
                    var menu=new ContextMenu{PlacementTarget=add};
                    Action<string,Action> append=(label,action)=>{
                        var entry=new MenuItem{Header=label};
                        entry.Click+=delegate{Guard(action);};
                        menu.Items.Add(entry);
                    };
                    append("导入本地文件…",ChooseLocal);
                    append("从群聊文件添加…",ChooseGroup);
                    menu.Items.Add(new Separator());
                    append("新建 Markdown、CSV 或 TXT…",NewText);
                    if(items.All(x=>x.Kind!="术语表"))append("新建核心术语表",()=>CreateText(TaskKnowledge.TermsName));
                    if(items.All(x=>x.Kind!="硬规则"))append("新建写作硬规则",()=>CreateText(TaskKnowledge.RulesName));
                    menu.IsOpen=true;
                };
                fromGroup.Click+=delegate{Guard(ChooseGroup);};
                side.DragOver+=(sender,e)=>{
                    e.Effects=!Busy && !Dirty && (e.Data.GetDataPresent(NamedAttachmentDragFormat,false) ||
                        e.Data.GetDataPresent(DataFormats.FileDrop,false)) ? DragDropEffects.Copy:DragDropEffects.None;
                    e.Handled=true;
                };
                side.Drop+=(sender,e)=>{
                    e.Handled=true;
                    if(Dirty || Busy)return;
                    Guard(()=>{
                        var named=e.Data.GetData(NamedAttachmentDragFormat,false) as RequestFileDraft;
                        if(named!=null){
                            var match=groupFiles().FirstOrDefault(f=>f.Name==named.Name && f.Path==named.SourcePath);
                            if(match==null)throw new InvalidDataException("未在本群找到此文件，未添加。");
                            Collect(match);return;
                        }
                        var paths=e.Data.GetData(DataFormats.FileDrop,false) as string[];
                        if(paths!=null)ImportLocal(paths);
                    });
                };
                update.Click+=delegate{Guard(()=>{
                    if(current==null || Dirty || Busy || Historical)return;
                    var prior=current;
                    var extension=Path.GetExtension(prior.Name);
                    var dialog=new OpenFileDialog{Title="为「"+prior.Name+"」选择新版",Filter="同格式文件|*"+extension};
                    if(dialog.ShowDialog(Window)!=true || current!=prior)return;
                    if(!String.Equals(Path.GetExtension(dialog.FileName),extension,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("更新文件需要使用相同的扩展名。");
                    if(!Confirm("用「"+Path.GetFileName(dialog.FileName)+"」更新「"+prior.Name+"」？\n保留 v"+prior.Version+" 以供查看和恢复，不会发送给群成员。","确认更新文件"))return;
                    Publish(kb.ImportKnowledgeFile(work,prior.Name,dialog.FileName,prior.Version),prior.Version);
                });};
            }

            private void ChooseLocal()
            {
                var picker=new OpenFileDialog{Title="导入知识文件",Filter=KnowledgeFormats.Picker,Multiselect=true};
                if(picker.ShowDialog(Window)==true)ImportLocal(picker.FileNames);
            }
            private void ImportLocal(string[] paths)
            {
                int before=items.Length,processed=0;
                foreach(var path in paths){
                    ImportOne(Path.GetFileName(path),path,false);
                    processed++;
                }
                if(processed>1)Tell("已核对 "+processed+" 份，新增 "+(items.Length-before)+" 份。没有发送到群聊。");
            }
            private void ImportOne(string name,string path,bool fromChat)
            {
                if(Dirty || Busy)return;
                if(!KnowledgeFormats.Supported(name))throw new InvalidDataException("不支持此文件名或格式："+name);
                var existing=items.FirstOrDefault(x=>String.Equals(x.File.Name,name,StringComparison.OrdinalIgnoreCase));
                int expected=existing==null?0:existing.File.Version;
                if(expected>0){
                    if(!Confirm("知识库已有「"+name+"」v"+expected+"。\n将所选文件作为它的新版本？旧版和原帖会保留。","同名文件"))return;
                }else if(fromChat && !Confirm("将「"+name+"」保存到本任务知识库？\n保留原群聊附件，不会发送消息。","加入任务知识库"))return;
                Publish(kb.ImportKnowledgeFile(work,name,path,expected),expected);
            }

            internal void Collect(TaskGroupFile entry)
            {
                Guard(()=>{
                    if(!groupFiles().Any(f=>f.Name==entry.Name && f.Path==entry.Path && f.Occurrence==entry.Occurrence))
                        throw new InvalidDataException("本群文件已经变化，请重新选择。");
                    ImportOne(entry.Name,entry.Path,true);
                });
            }

            private Window Picker(string title,double width,double height)
            {
                return new Window { Owner=Window,Title=title,Width=width,Height=height,MinWidth=360,MinHeight=Math.Min(height,320),
                    ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.CenterOwner,FontFamily=Window.FontFamily,
                    Background=CreateBrush(CanvasColor),Foreground=CreateBrush(Ink) };
            }
            private void ChooseGroup()
            {
                var entries=groupFiles();
                if(entries.Length==0){Tell("本群还没有可导入的本地文档或图片。可先导入本机文件。");return;}
                var picker=Picker("从群聊文件添加",560,505);
                var panel=new DockPanel{Margin=new Thickness(18)};
                picker.Content=panel;
                var filter=Input("查找群聊文件");
                DockIn(panel,Field(filter,"搜索本群文件名、发送者或日期"),Dock.Top);
                var note=Label("仅显示本群可用的文档和图片。单击文件后确认添加。",12);
                note.Margin=new Thickness(0,9,0,8);DockIn(panel,note,Dock.Top);
                var choices=new StackPanel();
                var scroller=new ScrollViewer{Content=choices,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
                panel.Children.Add(scroller);
                TaskGroupFile chosen=null;
                Action draw=()=>{
                    choices.Children.Clear();scroller.ScrollToTop();
                    var q=filter.Text.Trim();
                    foreach(var f in entries){
                        string sub=f.Member+"   ·   "+TaskGroupFileTime(f.At).ToLocalTime().ToString("yyyy-MM-dd HH:mm")+"   ·   "+f.Size;
                        if((f.Name+" "+sub).IndexOf(q,StringComparison.OrdinalIgnoreCase)<0)continue;
                        var item=ActionButton("");item.HorizontalContentAlignment=HorizontalAlignment.Stretch;
                        var body=new StackPanel();
                        body.Children.Add(Label(f.Name,13,Ink));body.Children.Add(Label(sub,11.5));
                        item.Content=body;item.Margin=new Thickness(0,3,6,3);item.ToolTip=f.Name;
                        AutomationProperties.SetName(item,"选择本群文件 "+f.Name);
                        item.Click+=delegate{chosen=f;picker.DialogResult=true;};
                        choices.Children.Add(item);
                    }
                    if(choices.Children.Count==0)choices.Children.Add(Label("没有匹配的群聊文件。",13));
                };
                filter.TextChanged+=delegate{draw();};draw();
                if(picker.ShowDialog()==true && chosen!=null)Collect(chosen);
            }

            private void NewText()
            {
                var dialog=Picker("新建知识文件",435,190);
                var body=new StackPanel{Margin=new Thickness(18)};
                dialog.Content=body;
                body.Children.Add(Label("文件名（.md、.csv、.txt）",13));
                var input=Input("知识文件名");
                input.MaxLength=100;input.Text="新建文档.md";
                var entry=Frame(input,Panel,Line);entry.Margin=new Thickness(0,8,0,15);body.Children.Add(entry);
                var ok=ActionButton("创建并编辑",true);ok.IsDefault=true;ok.HorizontalAlignment=HorizontalAlignment.Right;
                ok.Click+=delegate{dialog.DialogResult=true;};body.Children.Add(ok);
                dialog.Loaded+=delegate{input.Focus();input.Select(0,4);};
                if(dialog.ShowDialog()==true)CreateText(input.Text.Trim());
            }
            private void CreateText(string name)
            {
                var file=kb.SaveKnowledgeFile(work,name,KnowledgeFormats.NewText(name),0);
                Publish(file,0);editing=true;Render();editor.Focus();editor.CaretIndex=editor.Text.Length;
            }
        }
    }
}
