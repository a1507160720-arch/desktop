using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private Action<bool> _openWorkBots;

        private FrameworkElement BuildBotShortcut()
        {
            var panel=new StackPanel { Margin=new Thickness(0,7,0,0) };
            panel.Children.Add(WorkspaceSection("AI 队友"));
            foreach (bool manage in new[]{false,true})
            {
                string label=manage?"管理成员":"新建 bot";
                var button=TaskGroupButton("",manage?WorkspacePalette.Rail:"#EDE9FF",manage?WorkspacePalette.Rail:"#EDE9FF",
                    manage?WorkspacePalette.RailText:WorkspacePalette.AccentText);
                button.Content=WorkspaceLabel(manage?"成员":"新建",label,manage?WorkspacePalette.RailText:WorkspacePalette.AccentText);
                button.Cursor=Cursors.Hand;
                button.IsEnabled=!_services.UsesDemoData;
                button.MinHeight=35;
                button.FontWeight=manage?FontWeights.Normal:FontWeights.SemiBold;
                button.HorizontalContentAlignment=HorizontalAlignment.Left;
                button.Margin=new Thickness(2,0,2,4);
                button.Padding=new Thickness(10,5,7,5);
                button.ToolTip=manage?"编辑本工作的 bot、职责与绑定":"从空白或角色模板创建 bot";
                AutomationProperties.SetName(button,label);
                button.Click+=delegate {
                    if (_currentView!=TaskGroupView) { _groupInitialWorkId=_followWorkId; SwitchView(TaskGroupView); }
                    if (_openWorkBots!=null && _currentView==TaskGroupView) _openWorkBots(manage);
                };
                panel.Children.Add(button);
            }
            return panel;
        }

        private static bool BotDataError(Exception e)
        {
            return e is IOException || e is InvalidDataException || e is UnauthorizedAccessException ||
                e is InvalidOperationException || e is ArgumentException || e is FormatException || e is OverflowException ||
                e is System.ComponentModel.Win32Exception || e is TimeoutException;
        }

        private sealed class BotEditResult
        {
            internal string WorkId;
            internal WorkBot Saved;
            internal bool Provisioned;
        }

        private Window BuildBotEditor(IEnumerable<TaskGroupUnreadPickerRow> works,string current,bool manage=false,string initial=null)
        {
            var rows=works.ToArray();
            var view=new BotSetupView(this,rows);
            var editor=new BotSetupController(view,_services.BotWorkspace,_services.BotTemplates);
            editor.Start(rows,current,manage,initial);
            return view.Dialog;
        }

        private BotEditResult EditWorkBot(IEnumerable<TaskGroupUnreadPickerRow> works,string current,bool manage)
        {
            var dialog=BuildBotEditor(works,current,manage);
            dialog.Owner=this;
            return dialog.ShowDialog()==true?(BotEditResult)dialog.Tag:null;
        }

        private sealed class BotSetupController
        {
            private sealed class Draft
            {
                internal string Name, Duties, Query, Thread, Template, Revision, Link;
                internal bool Join, UseDefault;
            }

            private readonly BotSetupView v;
            private readonly IBotWorkspace workspace;
            private readonly IBotTemplates library;
            private readonly Dictionary<string,Draft> drafts=new Dictionary<string,Draft>();
            private BotTemplateSet catalog;
            private BotWorkspaceSnapshot snapshot;
            private BotChoice choice;
            private List<RoleThread> available;
            private int generation;
            private bool manage, loading, writing, libraryAvailable;
            private string threadHint, templateError, pendingProvider;

            internal BotSetupController(BotSetupView view, IBotWorkspace workspace, IBotTemplates library)
            {
                v=view;
                this.workspace=workspace;
                this.library=library;
                v.Work.SelectionChanged+=delegate { OpenWork(pendingProvider); pendingProvider=null; };
                v.CreateTab.Click+=delegate { if (manage) ChangeMode(false,null); };
                v.ManageTab.Click+=delegate { if (!manage) ChangeMode(true,null); };
                v.GoManage.Click+=delegate {
                    if (choice!=null && choice.Primary) ChangeMode(false,choice.Agent.Provider);
                    else ChangeMode(true,choice==null?null:choice.Key);
                };
                v.Name.TextChanged+=delegate { Changed(); };
                v.Link.TextChanged+=delegate { Changed(); };
                v.Duties.TextChanged+=delegate { Changed(); };
                v.Join.Click+=delegate { Changed(); };
                v.Templates.SelectionChanged+=delegate { ApplyTemplate(); };
                v.SaveTemplate.Click+=delegate { ChangeLibrary(false); };
                v.RemoveTemplate.Click+=delegate { ChangeLibrary(true); };
                v.Threads.SelectionChanged+=delegate { if (!loading) { UpdateThreadHint(); Update(); } };
                v.DefaultThread.Click+=delegate { LoadThreads(null); };
                v.PickThread.Click+=delegate { LoadThreads(null); };
                v.Search.TextChanged+=delegate { if (!loading) FilterThreads(null); };
                v.Apply.Click+=delegate { Commit(false); };
                v.Remove.Click+=delegate { Commit(true); };
                v.Dialog.Closing+=(sender,args)=>{ if (writing) args.Cancel=true; };
                v.Dialog.Closed+=delegate { generation++; };
            }

            internal void Start(TaskGroupUnreadPickerRow[] rows,string current,bool managing,string initial)
            {
                manage=managing;
                try { catalog=library.Read(); libraryAvailable=true; }
                catch (Exception ex) {
                    if (!BotDataError(ex)) throw;
                    catalog=BotTemplateSet.Empty();
                    templateError="无法载入个人模板，已保留原文件。"+ex.Message;
                }
                var row=rows.SingleOrDefault(r=>r.WorkId==current);
                if (row==null && rows.Length==1) row=rows[0];
                loading=true;
                v.Work.SelectedItem=row;
                loading=false;
                OpenWork(initial);
            }

            private void OpenWork(string initial)
            {
                if (loading || writing) return;
                Remember();
                Reset();
                snapshot=null;
                v.Message(null);
                var row=v.Work.SelectedItem as TaskGroupUnreadPickerRow;
                v.Work.ToolTip=row==null?"请选择 bot 所属工作":row.Name;
                if (row!=null)
                {
                    try { snapshot=workspace.Open(row.WorkId,row.Name); }
                    catch (Exception ex) {
                        if (!BotDataError(ex)) throw;
                        v.Message("读取成员失败。"+ex.Message);
                    }
                }
                ChangeMode(manage,initial);
            }

            private void ChangeMode(bool managing,string initial)
            {
                if (writing) return;
                Remember();
                bool missing=snapshot==null;
                Reset();
                manage=managing;
                v.SwitchTab(manage);
                var items=missing ? new List<BotChoice>() : manage ? snapshot.Manage : snapshot.Create;
                if (missing && !manage && v.Work.SelectedItem==null && v.Work.Items.Count>0)
                {
                    var preview=workspace.Catalog.Select(a=>new BotChoice { Agent=a,Caption=a.Provider });
                    v.ShowChoices(preview,false,agent=>{
                        pendingProvider=agent.Agent.Provider;
                        v.Highlight(agent);
                        v.Work.Focus();
                        v.Work.IsDropDownOpen=true;
                    },true);
                }
                else v.ShowChoices(items,manage,Select);
                if (items.Count==0)
                {
                    v.Portrait.Child=WorkspaceIcon("智能体",WorkspacePalette.Accent,24);
                    v.Heading.Text=missing ? v.Work.SelectedItem==null ? "请先选择工作" : "暂时无法读取成员" : "暂无成员";
                    v.Subtitle.Text=v.Work.Items.Count==0?"先在项目看板创建工作，再来添加 AI 队友。":
                        missing?"选择所属工作后，就能查看该群可用的智能体和绑定。":"在「新建 bot」里为这个群添加智能体。";
                    v.Apply.Visibility=v.Form.Visibility=v.Empty.Visibility=v.Join.Visibility=v.Remove.Visibility=Visibility.Collapsed;
                    v.Apply.IsEnabled=false;
                    return;
                }
                Select(items.FirstOrDefault(c=>initial!=null && (manage?c.Key:c.Agent.Provider)==initial) ?? items.First());
            }

            private void Reset()
            {
                generation++;
                choice=null;
                available=null;
                threadHint=null;
            }

            private string DraftKey()
            {
                return snapshot.Roster.WorkId+"|"+(manage?"manage|":"new|")+(choice.Key ?? choice.Agent.Provider);
            }

            private void Remember()
            {
                if (choice==null || !choice.CanConfigure || snapshot==null) return;
                var selected=v.Threads.SelectedItem as RoleThread;
                var template=v.Templates.SelectedItem as BotRoleTemplate;
                drafts[DraftKey()]=new Draft { Revision=snapshot.Roster.Revision, Name=v.Name.Text, Duties=v.Duties.Text,
                    Join=v.Join.IsChecked==true, UseDefault=v.DefaultThread.IsChecked==true,
                    Template=template==null?null:template.Id, Thread=selected==null?null:selected.Id, Query=v.Search.Text, Link=v.Link.Text };
            }

            private void Select(BotChoice next)
            {
                if (writing || next==choice) return;
                Remember();
                Reset();
                choice=next;
                var agent=choice.Agent;
                var bot=choice.Existing;
                Draft draft;
                if (!drafts.TryGetValue(DraftKey(),out draft) || draft.Revision!=snapshot.Roster.Revision) draft=null;
                loading=true;
                v.Message(null);
                v.Highlight(choice);
                v.Details.ScrollToTop();
                v.Portrait.Child=TaskGroupAvatar(agent.Provider,36);
                v.Heading.Text=manage?choice.Caption:agent.Provider;
                v.Heading.ToolTip=v.Heading.Text;
                v.Subtitle.Text=choice.Primary ? agent.Provider+" · 工作主对话" : manage ? agent.Provider+" · "+agent.Description+" · "+BotSetupView.MemberState(choice) :
                    agent.Independent ? "每位队友独立工作，拥有自己的对话和职责。" :
                    agent.Kind==BotBindingKind.Local ? "每群一位 Dot 管理员，自动同步群消息。" : "同一群聊可添加多位 "+agent.Provider+" 成员，每位绑定不同的对话。";
                v.Form.Visibility=choice.CanConfigure?Visibility.Visible:Visibility.Collapsed;
                v.Empty.Visibility=choice.CanConfigure?Visibility.Collapsed:Visibility.Visible;
                v.EmptyText.Text=choice.Primary ? "主对话沿用「任务名-模型名」。"+Environment.NewLine+choice.TargetLabel :
                    choice.Occupied?"本群已有 "+agent.Provider+" 管理员，可在「管理成员」中调整名称。":
                    "这个工作还没有可用的 "+agent.Provider+" 专属对话。请先在工作绑定中完成设置。";
                v.GoManage.Content=choice.Primary?"添加 "+agent.Provider+" 成员":"前往管理成员";
                AutomationProperties.SetName(v.GoManage,(string)v.GoManage.Content);
                v.GoManage.Visibility=choice.Primary || choice.Occupied?Visibility.Visible:Visibility.Collapsed;
                v.Join.Visibility=v.Form.Visibility;
                v.Join.Content=agent.Multiple?"加入 T3code 群聊":"在群聊中使用此名称";
                v.Apply.Visibility=v.Form.Visibility;
                v.Remove.Visibility=bot==null?Visibility.Collapsed:Visibility.Visible;
                v.Remove.Content=agent.Kind==BotBindingKind.Local?"恢复默认名称":"删除 bot";
                AutomationProperties.SetName(v.Remove,(string)v.Remove.Content);
                v.RoleFields.Visibility=v.BindingModes.Visibility=agent.Independent?Visibility.Visible:Visibility.Collapsed;
                v.LinkFields.Visibility=agent.Linked?Visibility.Visible:Visibility.Collapsed;
                bool buddy=agent.Provider=="WorkBuddy";
                v.LinkHeading.Text=buddy?"WorkBuddy 对话链接或会话编号":agent.Provider+" 原对话链接";
                v.LinkExample.Text=buddy?"可填 workbuddy://chat/… 或本机同一工作目录的会话编号。":
                    agent.Provider=="DeepSeek"?"从 DeepSeek 对话页复制 https://chat.deepseek.com/a/chat/s/…":
                    "从 Gemini 对话页复制 https://gemini.google.com/app/…";
                v.Link.Text=agent.Linked ? (draft==null ? choice.TargetLabel ?? "" : draft.Link) : "";
                v.BoundDetails.Visibility=agent.Multiple?Visibility.Collapsed:Visibility.Visible;
                v.Binding.Text=choice.TargetLabel ?? "";
                v.Binding.ToolTip=v.Binding.Text;
                v.Name.Text=draft!=null?draft.Name:bot==null?"":bot.Name;
                v.Duties.Text=draft!=null?draft.Duties:bot==null?"":bot.Role ?? "";
                v.Join.IsChecked=draft!=null?draft.Join:bot==null || bot.Joined;
                v.DefaultThread.Content=choice.CanProvision?"自动新建并绑定对话":"保留当前对话";
                v.PickThread.Content=choice.CanProvision?"选择已有对话":"改绑已有对话";
                v.DefaultThread.IsChecked=draft==null || draft.UseDefault;
                v.PickThread.IsChecked=v.DefaultThread.IsChecked!=true;
                v.Threads.ItemsSource=null;
                v.Search.Text=draft==null?"":draft.Query;
                v.ThreadList.Visibility=Visibility.Collapsed;
                RefreshTemplates(draft==null?null:draft.Template);
                TemplateMessage(templateError,templateError!=null);
                loading=false;
                if (agent.Independent) LoadThreads(draft==null?null:draft.Thread);
                else Update();
            }

            private readonly Dictionary<string,List<BotRoleTemplate>> detached=new Dictionary<string,List<BotRoleTemplate>>();

            private void RefreshTemplates(string id)
            {
                bool prior=loading;
                loading=true;
                var items=catalog.Choices().ToList();
                if (choice.Existing!=null) items[0].Name="沿用当前职责";
                string scope=DraftKey()+"|"+snapshot.Roster.Revision;
                List<BotRoleTemplate> temporary;
                if (!detached.TryGetValue(scope,out temporary)) detached[scope]=temporary=new List<BotRoleTemplate>();
                if (id!=null && items.All(t=>t.Id!=id) && temporary.All(t=>t.Id!=id))
                {
                    // A removed preset stays editable here without overwriting the original blank draft.
                    id="draft-"+id;
                    temporary.Insert(0,new BotRoleTemplate { Id=id,Name=v.Name.Text,Duties=v.Duties.Text });
                }
                items.InsertRange(1,temporary);
                v.Templates.ItemsSource=items;
                v.Templates.SelectedItem=items.FirstOrDefault(t=>t.Id==id) ?? items[0];
                loading=prior;
            }

            private void TemplateMessage(string text,bool error)
            {
                v.TemplateStatus.Text=text ?? "";
                v.TemplateStatus.Visibility=String.IsNullOrEmpty(text)?Visibility.Collapsed:Visibility.Visible;
                v.TemplateStatus.Foreground=CreateBrush(error?WorkspacePalette.Red:WorkspacePalette.Green);
            }

            // Switching templates keeps unsaved text per work, member and preset for this dialog only.
            private readonly Dictionary<string,string[]> edits=new Dictionary<string,string[]>();
            private string TemplateKey(BotRoleTemplate template)
            {
                return DraftKey()+"|"+snapshot.Roster.Revision+"|"+template.Id;
            }

            private void ApplyTemplate()
            {
                if (loading || writing || choice==null || !choice.Agent.Independent) return;
                var selected=v.Templates.SelectedItem as BotRoleTemplate;
                if (selected==null) return;
                var bot=choice.Existing;
                string[] edit;
                edits.TryGetValue(TemplateKey(selected),out edit);
                loading=true;
                if (bot==null) v.Name.Text=edit!=null ? edit[0] : selected.Name;
                v.Duties.Text=edit!=null ? edit[1] : selected.Blank && bot!=null ? bot.Role : selected.Duties;
                loading=false;
                TemplateMessage(templateError,templateError!=null);
                Update();
            }

            private bool Confirm(string text,string title)
            {
                return MessageBox.Show(v.Dialog,text,title,MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes;
            }

            private void ChangeLibrary(bool remove)
            {
                if (writing || loading || !libraryAvailable || choice==null || !choice.Agent.Independent) return;
                var selected=v.Templates.SelectedItem as BotRoleTemplate;
                try {
                    if (remove)
                    {
                        if (selected==null || !selected.IsPersonal ||
                            !Confirm("从个人模板中移除「"+selected.Name+"」？已创建的成员和当前表单都会保留。","移除个人模板")) return;
                        RemovePersonal(selected);
                        return;
                    }
                    else
                    {
                        string name=v.Name.Text.Trim();
                        if (catalog.Personal.Any(t=>String.Equals(t.Name,name,StringComparison.OrdinalIgnoreCase)) &&
                            !Confirm("用当前名称和职责更新个人模板「"+name+"」？已创建的成员不受影响。","更新个人模板")) return;
                        catalog=library.Save(catalog,name,v.Duties.Text);
                        RefreshTemplates(catalog.Personal.First().Id);
                        TemplateMessage("已保存到个人模板。其他工作也能使用这份名称和职责。",false);
                    }
                    Changed();
                } catch (Exception ex) {
                    if (!BotDataError(ex)) throw;
                    TemplateMessage(ex.Message,true);
                }
            }

            internal void RemovePersonal(BotRoleTemplate selected)
            {
                catalog=library.Remove(catalog,selected.Id);
                RefreshTemplates(selected.Id);
                TemplateMessage("已移除个人模板，当前文字已保留为临时草稿。",false);
                Changed();
            }

            private void Changed()
            {
                if (loading || writing || choice==null) return;
                var preset=v.Templates.SelectedItem as BotRoleTemplate;
                if (choice.Agent.Independent && preset!=null)
                    edits[TemplateKey(preset)]=new[]{v.Name.Text,v.Duties.Text};
                Update();
            }

            private BotSetup Input()
            {
                var mode=choice.Agent.Independent && v.PickThread.IsChecked==true ? BotConversation.Pick : choice.DefaultConversation;
                return new BotSetup { Name=v.Name.Text, Duties=choice.Agent.Independent ? v.Duties.Text : null,
                    Join=v.Join.IsChecked==true, Conversation=mode, Link=choice.Agent.Linked?v.Link.Text:null,
                    Thread=mode==BotConversation.Pick ? v.Threads.SelectedItem as RoleThread : null };
            }

            private void Update()
            {
                if (loading || writing || choice==null) return;
                var input=Input();
                var error=input.Validate(snapshot,choice);
                v.Count.Text=v.Duties.Text.Length+" / 500";
                v.NameCount.Text=v.Name.Text.Length+" / 20";
                var preset=v.Templates.SelectedItem as BotRoleTemplate;
                v.RemoveTemplate.Visibility=preset!=null && preset.IsPersonal?Visibility.Visible:Visibility.Collapsed;
                v.SaveTemplate.IsEnabled=libraryAvailable && !String.IsNullOrWhiteSpace(input.Name) && !String.IsNullOrWhiteSpace(input.Duties);
                bool rebind=choice.Existing!=null && (input.Thread!=null && choice.Existing.ThreadId!=input.Thread.Id ||
                    choice.Agent.Linked && error==null && choice.Existing.Target!=BotTargets.Normalize(choice.Agent.Provider,input.Link));
                v.Apply.Content=choice.Changed?"确认新绑定":rebind?"确认换绑":
                    (manage || !choice.Agent.Multiple)?"保存设置":input.Join?"创建并加入":"创建 bot";
                v.Apply.IsEnabled=error==null;
                v.Apply.ToolTip=error;
                v.Hint.Text=choice.Changed ? "该工作的绑定已变更。保存后将使用上方的新绑定。" :
                    rebind ? "将更换此成员的对话，之前的消息仍留在原对话。" :
                    choice.Agent.Linked ? (input.Join?"保存后可以在群聊中 @ 这位成员。主对话保持不变。":"仅保存绑定，暂不加入群聊。") :
                    input.Provision ? "保存时才会新建空白对话，不会自动发送消息。" :
                    input.Conversation==BotConversation.Keep ? "当前对话 · "+(choice.Existing.ThreadTitle ?? choice.Existing.Name)+" · "+choice.Existing.ThreadId.Substring(0,8) :
                    choice.Agent.Independent ? threadHint ?? "" :
                    !input.Join?"群聊仍显示默认名称，已保存的名称可在「管理成员」中启用。" :
                    choice.Agent.Kind==BotBindingKind.Local?"每群一位 Dot 管理员，自动同步群消息。修改名称不影响管理员身份。" :
                    "此成员沿用工作绑定，更改群内名称不会新建对话。";
                v.Hint.ToolTip=input.Conversation==BotConversation.Keep ? choice.Existing.ThreadId : v.Hint.Text;
                bool incomplete=String.IsNullOrWhiteSpace(input.Name) || (choice.Agent.Linked && String.IsNullOrWhiteSpace(input.Link)) || (choice.Agent.Independent && String.IsNullOrWhiteSpace(input.Duties));
                v.Message(!choice.CanConfigure || incomplete || (input.Conversation==BotConversation.Pick && input.Thread==null) ? null:error);
            }

            private async void LoadThreads(string restored)
            {
                if (writing || loading || choice==null || !choice.Agent.Independent) return;
                int request=++generation;
                available=null;
                bool useDefault=v.DefaultThread.IsChecked==true;
                loading=true;
                v.Threads.ItemsSource=null;
                v.Threads.ToolTip=null;
                v.Threads.IsEnabled=false;
                v.ThreadList.Visibility=useDefault ? Visibility.Collapsed : Visibility.Visible;
                loading=false;
                threadHint="正在读取本机可用对话…";
                Update();
                if (useDefault) return;
                var context=snapshot;
                var item=choice;
                try {
                    var threads=await Task.Run(()=>workspace.Available(context,item));
                    if (request!=generation) return;
                    available=threads;
                    FilterThreads(restored);
                } catch (Exception ex) {
                    if (!BotDataError(ex)) throw;
                    if (request!=generation) return;
                    threadHint="读取对话失败。"+ex.Message;
                    Update();
                }
            }

            private void FilterThreads(string restoreId)
            {
                if (available==null || writing) return;
                var selected=v.Threads.SelectedItem as RoleThread;
                string id=restoreId ?? (selected==null?null:selected.Id);
                var query=v.Search.Text.Trim();
                var matches=available.Where(t=>t.Id.IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0 ||
                    (t.Title ?? "").IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0 ||
                    query.IndexOf(t.Id,StringComparison.OrdinalIgnoreCase)>=0).ToArray();
                loading=true;
                v.Threads.ItemsSource=matches;
                v.Threads.IsEnabled=matches.Length>0;
                v.Threads.SelectedItem=matches.SingleOrDefault(t=>t.Id==id);
                loading=false;
                UpdateThreadHint();
                Update();
            }

            private void UpdateThreadHint()
            {
                if (available==null) return;
                var selected=v.Threads.SelectedItem as RoleThread;
                v.Threads.ToolTip=selected==null?null:selected.Title+Environment.NewLine+selected.Id;
                threadHint=selected!=null?"当前所选对话 · "+selected.Id.Substring(0,8) :
                    available.Count==0?"没有可选的独立对话。已被其他成员占用的对话不会列出。" :
                    v.Threads.Items.Count==0?"没有匹配的对话，请更换搜索词。":"请选择对话。已排除其他成员占用的对话。";
            }

            private async void Commit(bool deleting)
            {
                if (writing || loading || choice==null) return;
                var input=Input();
                if (deleting) {
                    bool admin=choice.Agent.Kind==BotBindingKind.Local;
                    if (choice.Existing==null || !Confirm(admin ? "恢复 Dot 默认名称？管理员和群聊历史会保留。" :
                        "删除「"+choice.Caption+"」？原对话和历史消息会保留。",admin ? "恢复默认名称" : "删除 bot")) return;
                } else {
                    var error=input.Validate(snapshot,choice);
                    if (error!=null) { v.Message(error); return; }
                }
                var context=snapshot;
                var item=choice;
                writing=true;
                v.Layout.IsEnabled=false;
                v.Message(null);
                v.Apply.Content=deleting?"正在删除…":input.Provision?"正在创建…":"正在保存…";
                try {
                    WorkBot saved=null;
                    if (deleting) await Task.Run(()=>workspace.Remove(context,item));
                    else saved=await Task.Run(()=>workspace.Save(context,item,input));
                    v.Dialog.Tag=new BotEditResult { WorkId=context.Roster.WorkId, Saved=saved, Provisioned=!deleting && input.Provision };
                    writing=false;
                    v.Dialog.DialogResult=true;
                } catch (Exception ex) {
                    if (!BotDataError(ex)) throw;
                    writing=false;
                    v.Layout.IsEnabled=true;
                    Update();
                    v.Message(ex.Message);
                }
            }
        }
    }
}
