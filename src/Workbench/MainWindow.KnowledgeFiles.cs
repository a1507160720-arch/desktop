using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using FileEntry=DailyWorkDesk.TaskKnowledge.KnowledgeFile;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private KnowledgeBrowser _openKnowledgeBrowser;
        private void ShowFileKnowledge(TaskKnowledge kb,string work,string title,int section,
            Func<FileEntry,RequestFileDraft,string[],Task<GroupPost>> dispatch,
            KnowledgeCardDrag drag,Func<FileEntry,string> sendState,IEnumerable<TaskGroupMember> roster,
            string selectedId,Func<TaskGroupFile[]> groupFiles,TaskGroupFile collect,Action changed)
        {
            if(_openKnowledgeBrowser!=null){
                var prior=_openKnowledgeBrowser.Window;
                prior.Close();
                if(prior.IsVisible){prior.Activate();return;}
            }
            var browser=new KnowledgeBrowser(this,title,kb,work,dispatch,drag,sendState,roster,groupFiles);
            _openKnowledgeBrowser=browser;
            browser.Changed=changed;
            System.ComponentModel.CancelEventHandler closeWithOwner=(o,e)=>{
                if(e.Cancel)return;
                browser.Window.Close();
                if(browser.Window.IsVisible)e.Cancel=true;
            };
            Closing+=closeWithOwner;
            browser.Window.Closed+=delegate{
                Closing-=closeWithOwner;
                _openKnowledgeBrowser=null;
                changed();
            };
            // Leave the composer visible as a drop target, including on small displays.
            var screenOrigin=PresentationSource.FromVisual(this).CompositionTarget.TransformFromDevice.Transform(PointToScreen(new Point()));
            browser.Window.WindowStartupLocation=WindowStartupLocation.Manual;
            browser.Window.Top=screenOrigin.Y+12;
            browser.Window.Width=Math.Max(browser.Window.MinWidth,Math.Min(browser.Window.Width,ActualWidth-24));
            browser.Window.Height=Math.Max(browser.Window.MinHeight,Math.Min(browser.Window.Height,ActualHeight-205));
            browser.Window.Left=screenOrigin.X+Math.Max(0,(ActualWidth-browser.Window.Width)/2);
            browser.Window.Owner=this;
            browser.Start(section,selectedId);
            if(collect!=null)browser.Window.ContentRendered+=delegate{browser.Collect(collect);};
            browser.Window.Show();
        }

        private sealed partial class KnowledgeBrowser
        {
            private readonly TaskKnowledge kb;
            private readonly string work;
            private readonly Func<FileEntry,RequestFileDraft,string[],Task<GroupPost>> dispatch;
            private readonly KnowledgeCardDrag drag;
            internal Action Changed;
            private readonly Func<FileEntry,string> sendState;
            private readonly IEnumerable<TaskGroupMember> roster;
            private readonly Func<TaskGroupFile[]> groupFiles;
            private KnowledgeItem[] items=new KnowledgeItem[0];
            private FileEntry current,latest;
            private string saved="",kind="全部";
            private string format;
            private bool editing,busy,loading,closed;
            private int renderId;
            private bool Dirty { get { return current!=null && editor.Text!=saved; } }
            private bool Historical { get { return current!=null && latest.Version!=current.Version; } }
            private bool Busy { get { return busy || loading; } }
            private readonly DispatcherTimer timer=new DispatcherTimer { Interval=TimeSpan.FromSeconds(2) };
            private readonly DispatcherTimer debounce=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(180) };
            private readonly Dictionary<string,Tuple<FileEntry,string>> working=new Dictionary<string,Tuple<FileEntry,string>>();
            private DateTime poll=DateTime.MinValue;

            internal KnowledgeBrowser(MainWindow parent,string title,TaskKnowledge store,string id,
                Func<FileEntry,RequestFileDraft,string[],Task<GroupPost>> submit,KnowledgeCardDrag cardDrag,
                Func<FileEntry,string> status,IEnumerable<TaskGroupMember> members,Func<TaskGroupFile[]> sourceFiles)
                :this(parent,title)
            {
                kb=store;work=id;dispatch=submit;drag=cardDrag;sendState=status;roster=members;groupFiles=sourceFiles;
                search.TextChanged+=delegate{if(!Busy)Filter(null);};
                formats.Click+=delegate{
                    if(Busy || Dirty)return;
                    var menu=new ContextMenu{PlacementTarget=formats};
                    foreach(var value in new[]{(string)null}.Concat(items.Select(x=>x.Format).Distinct().OrderBy(x=>x))){
                        var choice=new MenuItem{Header=value??"全部格式",IsChecked=value==format};
                        choice.Click+=delegate{if(!Busy && !Dirty){format=value;Filter(null);}};
                        menu.Items.Add(choice);
                    }
                    menu.IsOpen=true;
                };
                find.TextChanged+=delegate{if(!Busy){debounce.Stop();debounce.Start();}};
                debounce.Tick+=delegate{debounce.Stop();if(!Busy)Render();};
                editor.TextChanged+=delegate{if(!Busy)EnableControls();};
                source.Click+=delegate{editing=true;Render();editor.Focus();};
                visual.Click+=delegate{editing=false;Render();};
                reload.Click+=delegate{if(!Dirty && !Busy)Guard(()=>Refresh(current==null?null:current.Id,false));};
                reset.Click+=delegate{
                    if(!Dirty || !Confirm("放弃尚未发布的更改，恢复到本次打开的内容？","撤销编辑"))return;
                    editor.Text=saved;Render();Tell("已恢复，版本未变。");
                };
                save.Click+=delegate{if(!Busy && Dirty && !Historical)Guard(()=>Publish(kb.SaveKnowledgeFile(work,current.Name,editor.Text,current.Version),current.Version));};
                restore.Click+=delegate{if(!Dirty && !Busy && Historical)Guard(()=>{
                    if(Confirm("将「"+current.Name+"」的 v"+current.Version+" 内容作为新版本发布？\n现有历史和已发送的附件会保留。","恢复历史版本"))
                        Publish(kb.RestoreKnowledgeFile(work,current,latest.Version),latest.Version);
                });};
                history.Click+=delegate{Guard(History);};
                open.Click+=delegate{Guard(OpenLocal);};
                send.Click+=async delegate{
                    if(current==null || Dirty || Busy)return;
                    var entry=current;
                    var wanted=owner.PickKnowledgeRecipients(Window,entry.Name,entry.Version,roster);
                    if(wanted==null || current!=entry || Dirty || Busy)return;
                    busy=true;EnableControls();Tell("正在登记…");
                    try{
                        var post=await dispatch(entry,kb.PinKnowledgeAttachment(work,entry),wanted);
                        Receipt();
                        Tell(post.Deliveries.All(x=>x.State.StartsWith("已登记",StringComparison.Ordinal))
                            ?"已登记，请在原群查看回复。":"部分投递待核对，请勿重复发送。");
                    }catch(Exception ex){Tell("发送未完成："+ex.Message,true);}
                    finally{busy=false;EnableControls();}
                };
                WireImports();
                timer.Tick+=delegate{if(!Busy && Window.IsEnabled)Guard(PollCopies);};
                Window.Loaded+=delegate{timer.Start();};
                Window.Closing+=(o,e)=>{if(busy || (Dirty && !Confirm("关闭将放弃未发布的文本。确认关闭？","未发布的编辑")))e.Cancel=true;};
                Window.Closed+=delegate{closed=true;timer.Stop();debounce.Stop();renderId++;};
            }

            private bool Confirm(string text,string title)
            {
                return MessageBox.Show(Window,text,title,MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes;
            }
            private void Tell(string text,bool error=false)
            {
                state.Text=text;state.ToolTip=text;state.Foreground=CreateBrush(error?"#FFB2BE":Quiet);
            }
            private void Guard(Action action)
            {
                try { action(); }
                catch(Exception ex){
                    if(!(ex is IOException || ex is InvalidDataException || ex is ArgumentException || ex is UnauthorizedAccessException ||
                        ex is InvalidOperationException || ex is NotSupportedException || ex is System.ComponentModel.Win32Exception ||
                        ex is System.Security.SecurityException || ex is FormatException || ex is System.Runtime.InteropServices.COMException))throw;
                    Tell(ex.Message,true);
                }
            }
            internal void Start(int section,string id)
            {
                EnableControls();
                Guard(()=>{
                    kb.MigrateExistingSnapshot(work);
                    kind=section>=0 && section<3 ? Categories[section+1] : "全部";
                    Refresh(id,false);
                    foreach(var pair in kb.KnowledgeWorkingCopies(work))working[pair.Item1.Id]=pair;
                });
            }
            private void Refresh(string id,bool clear)
            {
                loading=true;
                try{
                    items=kb.Library(work,true);
                    if(clear){search.Clear();kind="全部";}
                    if(clear || !items.Any(x=>x.Format==format))format=null;
                } finally {loading=false;}
                Filter(id);
            }

            private void Filter(string id)
            {
                if(Dirty || Busy)return;
                formats.Content=(format??"全部格式")+"  ▾";
                var matches=items.Where(x=>(format==null || x.Format==format)
                    && (String.IsNullOrWhiteSpace(search.Text) || x.Contains(search.Text))).ToList();
                foreach(var pair in facets){
                    var key=pair.Key;
                    pair.Value.Content=key+" "+matches.Count(x=>key=="全部" || x.Kind==key);
                    pair.Value.Background=CreateBrush(key==kind?"#355582":Panel);
                    pair.Value.BorderBrush=CreateBrush(key==kind?"#6796E0":Line);
                }
                var shown=matches.Where(x=>kind=="全部" || x.Kind==kind).ToArray();
                var active=shown.FirstOrDefault(x=>x.File.Id==(id ?? (current==null?null:current.Id))) ?? shown.FirstOrDefault();
                count.Text="任务文件  "+shown.Length;
                list.Children.Clear();
                foreach(var item in shown)list.Children.Add(FileCard(item,active==item));
                if(shown.Length==0){
                    var none=Label(items.Length==0?"本群尚无知识文件":"未找到匹配文件",12);none.Margin=new Thickness(4,10,0,4);
                    list.Children.Add(none);
                }
                files.ScrollToTop();
                Guard(()=>Select(active,active==null?null:active.File));
            }

            private void Select(KnowledgeItem item,FileEntry file)
            {
                if(Dirty || busy)return;
                loading=true;
                try{
                    var selected=file==null || item.File==file ? item : kb.Describe(work,file,true);
                    current=file;latest=item==null?null:item.File;
                    saved=selected==null ? "" : selected.Text??"";
                    editor.Text=saved;saved=editor.Text;
                    editing=false;find.Clear();
                    heading.Text=file==null?"任务知识库":file.Name;
                    heading.ToolTip=heading.Text;
                    summary.Text=selected==null?"文件仅保存在当前任务": "v"+file.Version+
                        (Historical?" · 历史版本（只读）":"")+"   |   "+KnowledgeFormats.Size(selected.Bytes)+
                        "   |   "+selected.Updated.ToString("yyyy-MM-dd HH:mm")+" 更新   |   "+selected.Kind;
                    foreach(var row in list.Children.OfType<Button>()){
                        bool match=current!=null && (string)row.Tag==current.Id;
                        row.Background=CreateBrush(match?Active:Panel);
                        row.BorderBrush=CreateBrush(match?"#80A6FF":Panel);
                        if(match)row.Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(()=>{
                            if(!closed && current==file && row.IsLoaded)row.BringIntoView();
                        }));
                    }
                    if(selected!=null && selected.Issue!=null){
                        current=null;latest=null;
                        Tell(selected.Issue,true);
                    } else Tell(Historical?"历史版本只读。可恢复为新版，或分享当前查看的版本。":"保存不会自动群发。需要分享时，请点击「发送到群聊」。");
                    Receipt();
                } finally {loading=false; EnableControls(); Render();}
            }

            private void Receipt()
            {
                poll=DateTime.UtcNow;
                receipt.Text=current==null?"":sendState(current);
                receipt.ToolTip=receipt.Text;
                receipt.Visibility=String.IsNullOrEmpty(receipt.Text) || receipt.Text=="尚未发送"?Visibility.Collapsed:Visibility.Visible;
            }
            private void EnableControls()
            {
                bool exists=current!=null, clean=!Dirty && !Busy, editable=exists && KnowledgeFormats.Text(current.Name);
                side.IsEnabled=clean;
                send.IsEnabled=history.IsEnabled=exists && clean;
                reload.IsEnabled=clean;
                open.IsEnabled=update.IsEnabled=exists && !Historical && clean;
                open.ToolTip=editable?"在默认编辑器打开，知识库窗口开启时会检查本地更改":"打开独立副本。修改后请用「更新文件」选择该副本。";
                source.IsEnabled=editable && !Busy;
                visual.IsEnabled=exists && !Busy;
                find.IsEnabled=exists && !editing && !Busy && (editable || KnowledgeFormats.Format(current.Name)=="Word" || KnowledgeFormats.Format(current.Name)=="Excel" || KnowledgeFormats.Format(current.Name)=="PPT");
                save.IsEnabled=editable && !Historical && Dirty && !Busy;
                editor.IsReadOnly=Historical || Busy;
                save.Content=editable && !Historical?"保存并发布 v"+(latest.Version+(Dirty?1:0)):"保存并发布";
                save.Visibility=editable && !Historical ? Visibility.Visible:Visibility.Collapsed;
                reset.Visibility=Dirty ? Visibility.Visible:Visibility.Collapsed;
                restore.Visibility=Historical ? Visibility.Visible:Visibility.Collapsed;
                restore.IsEnabled=clean;
                history.Content=exists?"版本历史 ("+latest.Version+")":"版本历史";
                if(Dirty)Tell("有未发布的编辑。保存或撤销后可切换文件。");
            }

            private void Publish(FileEntry file,int previous)
            {
                saved=editor.Text;
                Refresh(file.Id,true);
                if(Changed!=null)Changed();
                Tell(previous==file.Version?"内容相同，仍为 v"+file.Version+"。":
                    file.Name+" 已"+(previous==0?"添加":"更新")+"至 v"+file.Version+"，没有发送到群聊。");
            }
            private void History()
            {
                if(current==null || Busy || Dirty)return;
                var menu=new ContextMenu{PlacementTarget=history};
                var versions=kb.KnowledgeVersions(work,current);
                if(versions[0].Version!=latest.Version)throw new InvalidDataException("文件已更新，请先刷新。");
                var item=items.Single(x=>x.File.Id==current.Id);
                foreach(var f in versions){
                    var entry=f;
                    var stamp=kb.Describe(work,f,false);
                    var option=new MenuItem { Header="v"+entry.Version+"    "+stamp.Updated.ToString("yyyy-MM-dd HH:mm")+
                        "    "+KnowledgeFormats.Size(stamp.Bytes)+(entry.Version==latest.Version?" · 当前":""),IsChecked=current.Version==entry.Version };
                    option.Click+=delegate {Guard(()=>Select(item,entry));};
                    menu.Items.Add(option);
                }
                menu.IsOpen=true;
            }
            private void OpenLocal()
            {
                if(current==null || Busy || Dirty || Historical)return;
                bool text=KnowledgeFormats.Text(current.Name);
                string path=text?kb.OpenKnowledgeWorkingCopy(work,current):kb.OpenReferenceCopy(work,current);
                if(text)working[current.Id]=Tuple.Create(current,path);
                Process.Start(new ProcessStartInfo(path){UseShellExecute=true});
                Tell(text?"本地保存后将同步为新版本。":"已打开独立副本，如有更改请通过「更新文件」导入。");
            }
            private void PollCopies()
            {
                bool changed=false;
                foreach(var pair in working.Values.ToArray()){
                    var old=pair.Item1;
                    if(!File.Exists(pair.Item2))continue;
                    var body=TaskKnowledge.ReadWorkingText(pair.Item2);
                    if(body==kb.ReadKnowledgeFile(work,old))continue;
                    if(Dirty || Historical){Tell("发现外部修改，请先处理草稿或返回当前版本。",true);continue;}
                    var f=kb.SaveKnowledgeFile(work,old.Name,body,old.Version);
                    kb.AdvanceKnowledgeWorkingCopy(work,f);
                    working[old.Id]=Tuple.Create(f,pair.Item2);
                    changed=true;
                }
                if(changed){Refresh(current==null?null:current.Id,false);if(Changed!=null)Changed();Tell("本地编辑已更新，旧版已保留。");}
                if(current!=null && (DateTime.UtcNow-poll).TotalSeconds>=15)Receipt();
            }
        }

        private string[] PickKnowledgeRecipients(Window owner,string name,int version,IEnumerable<TaskGroupMember> roster)
        {
            var dialog=new Window{Owner=owner,Title="发送知识文件",Width=445,SizeToContent=SizeToContent.Height,ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.CenterOwner};
            var pane=new StackPanel{Margin=new Thickness(17)};dialog.Content=new ScrollViewer{Content=pane,MaxHeight=560,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
            pane.Children.Add(new TextBlock{Text=name+" · v"+version,FontSize=17,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
            pane.Children.Add(new TextBlock{Text="Dot 管理员自动同步此文件，可勾选其他收件人。",Margin=new Thickness(0,5,0,9)});
            var checks=roster.Where(m=>m.Available && !m.IsAdministrator).Select(m=>new CheckBox {
                Tag=m.Key, Content=new TextBlock { Text=m.Name,TextWrapping=TextWrapping.Wrap },
                ToolTip=m.Detail, Margin=new Thickness(0,4,0,4)
            }).ToArray();
            var all=new CheckBox{Content="全员（已绑定成员）",Margin=new Thickness(0,4,0,9)};pane.Children.Add(all);
            foreach(var c in checks)pane.Children.Add(c);
            var yes=new Button{Content="仅发送给 Dot 管理员",Margin=new Thickness(0,12,0,0),IsEnabled=TaskGroupAudience.Ready(roster)};pane.Children.Add(yes);
            all.Checked+=delegate{foreach(var c in checks.Where(x=>x.IsEnabled))c.IsChecked=true;};all.Unchecked+=delegate{foreach(var c in checks)c.IsChecked=false;};
            Action caption=()=>yes.Content=checks.Any(x=>x.IsChecked==true)?"发送给所选成员和 Dot 管理员":"仅发送给 Dot 管理员";
            foreach(var c in checks){c.Checked+=delegate{caption();};c.Unchecked+=delegate{caption();};}
            yes.Click+=delegate{dialog.DialogResult=true;};return dialog.ShowDialog()==true?checks.Where(c=>c.IsChecked==true).Select(c=>(string)c.Tag).ToArray():null;
        }
    }
}
