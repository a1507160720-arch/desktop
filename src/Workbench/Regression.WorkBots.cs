using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DailyWorkDesk
{
    internal static partial class Regression
    {
        private static void BotReject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new Exception("Expected validation failure.");
        }

        private static void CheckBotTemplateContract(string path, IBotWorkspace workspace, WorkEvent work)
        {
            var snapshot=workspace.Open(work.WorkId,work.Title);
            var other=workspace.Open(work.WorkId,work.Title);
            var create=snapshot.Create.Single(c=>c.Agent.Independent);
            Assert(snapshot.Manage.Count(c=>c.Agent.Independent)==2 && snapshot.Create.All(c=>c.Existing==null) &&
                create.CanProvision && create.Binding==null && create.Key==null && snapshot.Create.Count==5,"provider catalogue leaked instances");
            var occupied=snapshot.Create.Single(c=>c.Agent.Provider=="Dot");
            Assert(occupied.Occupied && !occupied.CanConfigure && !occupied.CanProvision,"occupied alias");
            BotReject(()=>workspace.Save(snapshot,occupied,new BotSetup { Name="覆盖现有成员",Join=true }));
            BotReject(()=>workspace.Remove(snapshot,occupied));
            BotReject(()=>workspace.Remove(other,snapshot.Manage.First()));
            BotReject(()=>workspace.Available(snapshot,occupied));
            BotReject(()=>workspace.Save(snapshot,create,new BotSetup { Name="独立复核", Duties="禁止重名", Conversation=BotConversation.New }));
            var bound=snapshot.Manage.Single(c=>c.Key=="Dot");
            BotReject(()=>workspace.Save(snapshot,bound,new BotSetup { Name="禁止改路由", Duties="注意", Conversation=BotConversation.New }));
            BotReject(()=>workspace.Save(snapshot,bound,new BotSetup { Name="禁止改路由", Thread=new RoleThread() }));
            var directory=Path.Combine(path,"templates");
            IBotTemplates templates=new WorkBotTemplates(directory);
            var original=templates.Read();
            Assert(!Directory.Exists(directory) && original.Choices().Count()==6 && original.Personal.Length==0,"unexpected template write or seed");
            var next=templates.Save(original,"审校","核对内容");
            var saved=new WorkBotTemplates(directory).Read();
            Assert(saved.Personal.Single().Name=="审校" && saved.Personal.Single().Duties=="核对内容","template persistence");
            var file=Path.Combine(directory,"bot-role-templates-v1.json");
            var raw=File.ReadAllText(file);
            Assert(!raw.Contains(work.WorkId) && !raw.Contains("ThreadId") && !raw.Contains("Binding") && !raw.Contains("Joined"),"saved routing in a template");
            BotReject(()=>templates.Save(original,"并行","不覆盖"));
            BotReject(()=>templates.Remove(next,"terms"));
            BotReject(()=>templates.Save(next,"违规",""));
            BotReject(()=>templates.Save(next,"违规",new string('长',501)));
            var updated=templates.Save(next,"审校","检查来源");
            Assert(updated.Personal.Single().Id==next.Personal.Single().Id && updated.Personal.Single().Duties=="检查来源","update must preserve identity");
            var removed=templates.Remove(updated,updated.Personal.Single().Id);
            Assert(removed.Personal.Length==0 && removed.Choices().Count()==6,"built-ins modified");
            File.WriteAllText(file,"{");
            BotReject(()=>templates.Read());
            BotReject(()=>templates.Save(removed,"新建","不覆盖损坏文件"));
            Assert(File.ReadAllText(file)=="{" && workspace.Open(work.WorkId,work.Title).Roster.Revision==snapshot.Roster.Revision,"unexpected bot write");
        }

        private static void CheckBotWorkspacePersistence(AppServices services)
        {
            var workspace=services.BotWorkspace;
            var w=services.Conversation.Work("work-1");
            var id=Guid.NewGuid().ToString("D");
            var bots=services.Bots;
            bots.SaveRole(bots.Read(w.WorkId),null,"审稿",true,id,"检查资料","独立原对话");
            var before=workspace.Open(w.WorkId,w.Title);
            var role=before.Manage.Single(c=>c.Agent.Independent);
            Assert(role.DefaultConversation==BotConversation.Keep,"edit must keep the original thread");
            BotReject(()=>workspace.Save(before,role,new BotSetup { Name="审稿",Duties="检查",Conversation=BotConversation.New }));
            BotReject(()=>workspace.Save(before,role,new BotSetup { Name="审稿",Duties="检查",Conversation=BotConversation.Keep,Thread=new RoleThread{Id=id} }));
            var edited=workspace.Save(before,role,new BotSetup { Name="审稿人", Duties="独立核对", Join=false,Conversation=BotConversation.Keep });
            Assert(edited.ThreadId==id && edited.Key==role.Key && edited.BindingKey==role.Binding && !edited.Joined &&
                edited.ThreadTitle=="独立原对话" && edited.Role=="独立核对","metadata edit rebound a target");
            BotReject(()=>workspace.Remove(before,role));
            var changed=workspace.Open(w.WorkId,w.Title);
            workspace.Remove(changed,changed.Manage.Single(c=>c.Key==role.Key));
            var fresh=workspace.Open(w.WorkId,w.Title);
            var onlyDot=fresh.Create.Single(c=>c.Agent.Provider=="Dot");
            Assert(onlyDot.Occupied && !onlyDot.CanConfigure,"Dot remains unique even without an alias");
            BotReject(()=>workspace.Save(fresh,onlyDot,new BotSetup { Name="重复成员",Join=true }));
            var dot=workspace.Save(fresh,fresh.Manage.Single(c=>c.Key=="Dot"),new BotSetup { Name="消息助手",Join=true });
            Assert(dot.Member=="Dot" && dot.Key=="Dot" && dot.Joined,"bound member creation failed");
            var joined=workspace.Open(w.WorkId,w.Title);
            Assert(joined.Create.Single(c=>c.Agent.Provider=="Dot").Occupied && joined.Manage.Count(c=>c.Caption=="消息助手")==1,
                "alias re-entered the creation catalogue");
            workspace.Remove(joined,joined.Manage.Single(c=>c.Key=="Dot"));
            Assert(bots.Read(w.WorkId).Bots.Length==0,"isolated cleanup failed");
        }

        private static void CheckNativeBotCreation(string path,string cli)
        {
            if (!File.Exists(cli) || !Path.IsPathRooted(cli)) throw new InvalidDataException("Missing native Codex CLI.");
            var home=Path.Combine(path,"native-home");
            var data=Path.Combine(path,"native-data");
            Directory.CreateDirectory(home);
            var old=Environment.GetEnvironmentVariable("CODEX_HOME");
            var sqlite=Environment.GetEnvironmentVariable("CODEX_SQLITE_HOME");
            try
            {
                Environment.SetEnvironmentVariable("CODEX_HOME",home);
                Environment.SetEnvironmentVariable("CODEX_SQLITE_HOME",home);
                var store=new WorkStore(data);
                var item=Sample(0);
                store.ImportEvent(item,null);
                var w=item.WorkId;
                var config=new CoordinationRoute { CodexExe=cli, ThreadId=Guid.NewGuid().ToString("D"), ThreadTitle="工作台助手" };
                File.WriteAllText(Path.Combine(data,"coordination-route.json"),new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(config));
                var coord=new Coordination(store);
                var bots=new WorkBots(data,null,coord.CheckRoleThread);
                var initial=bots.Read(w);
                BotReject(()=>bots.CreateRole(initial,"Codex",true,"整理",coord));
                BotReject(()=>bots.CreateRole(initial,"整理",true," ",coord));
                var first=bots.CreateRole(initial,"资料整理",true,"整理",coord);
                var live=bots.Read(w);
                BotReject(()=>bots.CreateRole(live,"资料整理",true,"核对",coord));
                BotReject(()=>bots.CreateRole(initial,"资料校对",true,"核对",coord));
                Assert(first.ThreadTitle==item.Title+" · 资料整理" && first.Joined &&
                    coord.AvailableRoleThreads(w,first.Key).Any(t=>t.Id==first.ThreadId),"durable native empty thread missing from editor");
                bots.Remove(live,first.Key);
                coord.SetCodexBinding(w,first.ThreadId,first.ThreadTitle);
                var folder=Path.Combine(data,"task-bots-v1");
                var didFail=false;
                using (File.Open(Path.Combine(folder,"roster.lock"),FileMode.OpenOrCreate,FileAccess.Write,FileShare.None))
                {
                    try { bots.CreateRole(bots.Read(w),"资料校对",false,"校对",coord); }
                    catch (IOException) { didFail=true; }
                }
                Assert(didFail && !bots.Read(w).Roles.Any(),"binding failure must not create a member");
                var pending=new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<RoleThread>(
                    File.ReadAllText(Directory.GetFiles(folder,"creating-*.json").Single()));
                bots=new WorkBots(data,null,coord.CheckRoleThread);
                var second=bots.CreateRole(bots.Read(w),"资料校对",false,"校对",coord);
                Assert(second.ThreadId==pending.Id,"retry must recover the previous thread");
                var fresh=new WorkBots(data,null).Read(w).Roles.Single();
                Assert(fresh.ThreadId==second.ThreadId && fresh.ThreadId!=first.ThreadId && !fresh.Joined &&
                    coord.CodexRouteFor(w).ThreadId==first.ThreadId,"primary preserved on auto-create");
                Assert(Directory.GetFiles(Path.Combine(data,"task-bots-v1"),"creating-*").Length==0,"dangling native receipt");
                Console.WriteLine("PASS native new thread, independent readback, existing primary, editor lookup, interrupted save recovery, no messages");
            }
            finally
            {
                Environment.SetEnvironmentVariable("CODEX_HOME",old);
                Environment.SetEnvironmentVariable("CODEX_SQLITE_HOME",sqlite);
            }
        }

        private static int RunWorkBots()
        {
            var path = Path.Combine(Path.GetTempPath(),"DwdBots-" + Guid.NewGuid().ToString("N"));
            CheckConversationBots(path);
            string native=Environment.GetEnvironmentVariable("DWD_NATIVE_BOT_TEST_CLI");
            if (!String.IsNullOrWhiteSpace(native)) CheckNativeBotCreation(path,native);
            var store = new WorkStore(path);
            var work = Sample(0);
            store.ImportEvent(work,null);
            store.ImportEvent(Sample(1),null);
            var w = work.WorkId;
            const string member = "Dot";
            string target = "task-dot:" + w;
            Func<string,string,string> lookup = (key,m) => m == member ? target : null;
            var bots = new WorkBots(path,lookup);
            var key1 = WorkBotRoster.Fingerprint(w,member,target);
            var start = bots.Read(w);
            BotReject(() => bots.Save(start,"Gemini","助手",true,null));
            BotReject(() => bots.Save(start,member,"Codex",true,key1));
            bots.Save(start,member,"资料助手",true,key1);
            BotReject(() => bots.Remove(start,member));
            bots = new WorkBots(path,lookup);
            var live = bots.Read(w);
            Assert(live.Find(member).Joined && bots.Read("work-other").Bots.Length == 0,"restart and work isolation");
            var post = WorkGroupLedger.Create(w,"验收",new[]{member,member},m=>target);
            BotReject(() => bots.VerifyAndLabel(bots.Read("work-other"),post));
            bots.VerifyAndLabel(live,post);
            var route = post.Deliveries.Single();
            Assert(route.Member == member && route.BotName == "资料助手" && route.Target == target,"canonical, unique target");
            var ledger = new WorkGroupLedger(path);
            ledger.Save(post);
            target += "-changed";
            BotReject(() => bots.Save(live,member,"更名",true,key1));
            BotReject(() => bots.VerifyAndLabel(live,WorkGroupLedger.Create(w,"验收",new[]{member},m=>target)));
            target = "task-dot:" + w;
            var config = new CoordinationRoute { ThreadId=Guid.NewGuid().ToString("D"),ThreadTitle="助手",
                CodexExe=Path.Combine(path,"codex.exe"), WorkRoutes=new System.Collections.Generic.Dictionary<string,WorkAssistantRoute>() };
            config.WorkRoutes[w] = new WorkAssistantRoute { CodexThreadId=Guid.NewGuid().ToString("D"), CodexThreadTitle="主对话" };
            File.WriteAllText(Path.Combine(path,"coordination-route.json"),new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(config));
            var coord = new Coordination(store);
            bots = new WorkBots(path,lookup,coord.CheckRoleThread);
            var first = Guid.NewGuid().ToString("D");
            BotReject(() => bots.SaveRole(live,null,"资料分析",true,config.ThreadId,"整理资料"));
            BotReject(() => bots.SaveRole(live,null,"资料分析",true,config.WorkRoutes[w].CodexThreadId,"整理资料"));
            bots.SaveRole(live,null,"资料分析",true,first,"整理资料","用于检索的原生对话");
            BotReject(()=>CodexDotDesktopWorker.Configure(store,first,"唤醒"));
            BotReject(()=>coord.SetCodexBinding(w,first,"主对话"));
            BotReject(() => bots.SaveRole(bots.Read(w),null,"复核",true,first,"核对证据"));
            BotReject(() => bots.SaveRole(bots.Read("work-other"),null,"复核",true,first,"核对证据"));
            bots.SaveRole(bots.Read(w),null,"独立复核",true,Guid.NewGuid().ToString("D"),"核对证据");
            live = new WorkBots(path,lookup).Read(w);
            var keys = live.Roles.Select(b=>b.Key).ToArray();
            var group = WorkGroupLedger.Create(w,"检查",new[]{keys[0],keys[1],keys[0]},m=>null,live);
            bots.VerifyAndLabel(live,group);
            Assert(group.Deliveries.Length == 2,"unique roles");
            var roster = TaskGroupMember.ListFor(w,"论文初稿内容补全与完善",live,m => m == "Dot" ? target :
                m == "Codex" ? "codex://threads/" + config.WorkRoutes[w].CodexThreadId : null);
            Assert(roster.Count == 4 && roster.Single(m => m.Key == "Codex").Name == "论文初稿内容补全与完善-Codex" &&
                roster.Single(m => m.Key == "Dot").Name == "资料助手","named and default members");
            Assert(TaskGroupMember.Match(roster,"codex").Count() == 3 &&
                TaskGroupMember.Match(roster,"独立").Single().Key == keys[1],"group mention match by name and provider");
            var collision = new WorkBotRoster { WorkId=w, Bots = new[] {
                new WorkBot { Member="Codex", Id="alias1", Joined=true, Name="A-Codex" },
                new WorkBot { Member="Codex", Id="alias2", Joined=true, Name="Codex助手" }
            } };
            var same = TaskGroupMember.ListFor(w,"A",collision,m => m == "Codex" ? "main" : null);
            Assert(same.Select(m => m.Name).Distinct().Count() == 3 && TaskGroupMember.Match(same,"Codex").First().Key == "Codex",
                "same label and provider prefix disambiguation");
            TaskGroupMember.CheckTargets(roster,group);
            BotReject(() => TaskGroupMember.CheckTargets(roster,WorkGroupLedger.Create(w,"核对",new[]{member},m=>target+"-other")));
            BotReject(() => TaskGroupMember.ListFor("another","另一群聊",live,m=>null));
            foreach (var row in group.Deliveries)
            {
                var ticket = coord.RegisterRole(group,row,"群聊检查",new RequestFileDraft[0]);
                if (ticket.ThreadId==first) Assert(coord.RouteForTicket(ticket).ThreadTitle=="用于检索的原生对话","native title for steering");
                row.Ticket=ticket.Id;
                row.State="已登记";
                Assert(ticket.ThreadId==live.Find(row.Key).ThreadId && coord.RouteForTicket(ticket).ThreadId==ticket.ThreadId &&
                    ticket.Request.SharedWorkContext.Contains(row.BotRole) && ticket.Request.Body==group.Body,"role routing and instruction");
            }
            ledger.Save(group);
            Assert(ledger.Read(w).Single(p=>p.Id==group.Id).Deliveries.Select(d=>d.Ticket).Distinct().Count()==2,"separate role tickets");
            foreach (var row in group.Deliveries)
            {
                coord.RecordDesktopAttempt(row.Ticket);
                coord.Acknowledge(row.Ticket,Coordination.Accepted,"接手");
                coord.Acknowledge(row.Ticket,Coordination.Resolved,"完成"+row.BotName);
            }
            var queue = new DispatchQueue(store);
            var timeline = new SharedConversation(store,coord,queue).Timeline(w,saveReplyFiles:false);
            var scoped = WorkGroupLedger.ReadScopedTickets(w,group.Deliveries.Select(d=>d.Ticket),queue,coord);
            foreach (var row in group.Deliveries)
            {
                var request = scoped.Single(r=>r.Id==row.Ticket);
                var reply = timeline.Single(r=>r.Author=="Codex" && r.Text.Contains("完成"+row.BotName));
                Assert(WorkGroupLedger.MayDisplayReply(group,row,request,reply) &&
                    !WorkGroupLedger.Belongs(group.Deliveries.Single(d=>d.Key!=row.Key),reply),"role receipt isolation");
                var preview=ledger.PreviewReplyHandoff(w,group.Id,reply.Id,id=>timeline,t=>scoped.Single(r=>r.Id==t));
                Assert(preview.SourceKey==row.Key && preview.SourceTicket==row.Ticket,"named source identity");
                var selected=TaskGroupAudience.Recipients(roster,new[]{"Dot","Dot"});
                Assert(selected.SequenceEqual(new[]{"Dot"}) && TaskGroupAudience.Recipients(roster,new string[0]).SequenceEqual(selected),"single implicit administrator");
                BotReject(()=>TaskGroupAudience.Recipients(roster.Where(m=>!m.IsAdministrator).ToList(),selected));
                BotReject(()=>TaskGroupAudience.Recipients(roster,new[]{"missing-worker"}));
                BotReject(()=>ledger.PreviewReplyHandoff(w,group.Id,reply.Id,id=>timeline.Concat(new[]{reply}),t=>request));
                BotReject(()=>ledger.PreviewWorkBuddyHandoff(w,group.Id,reply.Id,id=>timeline,t=>request));
                var other=group.Deliveries.Single(d=>d.Key!=row.Key);
                preview.Excerpt=reply.Text.Substring(0,2);
                var analysis=ledger.CreateHandoff(w,"请复核",TaskGroupAudience.Recipients(roster,new[]{other.Key}),
                    m=>target,preview,id=>timeline,t=>request,live);
                Assert(analysis.SourcePostId==group.Id && analysis.SourceReplyId==reply.Id && analysis.SourceTicket==row.Ticket &&
                    analysis.Deliveries.Select(d=>d.Key).SequenceEqual(new[]{other.Key,"Dot"}) &&
                    analysis.Body.EndsWith(preview.Excerpt,StringComparison.Ordinal) && !analysis.Body.Contains(preview.SourceText),
                    "manual excerpt, targeted fan-out, no extra dispatch");
                BotReject(()=>ledger.CreateHandoff(w,new string('a',WorkGroupLedger.MessageLimit),selected,m=>target,preview,id=>timeline,t=>request,live));
                preview.Excerpt="这句不在原回复中";
                BotReject(()=>ledger.CreateHandoff(w,"请复核",selected,m=>target,preview,id=>timeline,t=>request,live));
                preview.Excerpt=null;preview.SourceTicket=other.Ticket;
                BotReject(()=>ledger.CreateHandoff(w,"请复核",selected,m=>target,preview,id=>timeline,t=>request,live));
            }
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(Program.LoadWorkbenchChrome());
            System.Threading.SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(app.Dispatcher));
            using (var services = new AppServices(store,startPolling:false))
            {
                var window = new MainWindow(services);
                CheckBotTemplateContract(path,services.BotWorkspace,work);
                CheckBotWorkspacePersistence(services);
                CheckWorkbenchChrome();
                window.CheckBotLayout(bots,work,path);
                CheckSidebarTemplate(window);
                window.Close();
            }
            app.Shutdown();
            bots.SaveRole(live,keys[0],"资料分析",true,Guid.NewGuid().ToString("D"),"整理资料");
            Assert(coord.RouteForTicket(coord.Get(group.Deliveries[0].Ticket))==null &&
                coord.RouteForTicket(coord.Get(group.Deliveries[1].Ticket))!=null,"no fallback or cross routing on rebind");
            foreach(var k in keys) bots.Remove(bots.Read(w),k);
            live=bots.Read(w);
            bots.Save(live,member,"新名称",false,key1);
            var next = bots.Read(w);
            Assert(next.Bots.Length == 1 && !next.Find(member).Joined,"leave group");
            bots.Remove(next,member);
            Assert(bots.Read(w).Bots.Length == 0 && ledger.Read(w).Single(p=>p.Id==post.Id).Deliveries.Single().BotName == "资料助手","history snapshot");
            Console.WriteLine("PASS work bots: template library, agent vs. member boundary, scoped drafts, occupied targets, bindings, persistence, stale writes, history, unique routing, isolation, native layouts, named member rows, mentions, keyboard, drafts " + path);
            return 0;
        }
    }

    public partial class MainWindow
    {
        internal void CheckGroupNavigationLayout(FrameworkElement surface)
        {
            foreach(double width in new double[]{735,869,870,1039,1040,1500})
            foreach(bool? preference in new bool?[]{null,true,false})
            {
                var normal=new GroupPaneLayout(width,preference,null,null,false);
                var compact=new GroupPaneLayout(width+WorkspaceLayout.RailWidth,preference,null,null,true);
                if(compact.Inline!=normal.Inline || compact.Files<normal.Files || compact.Members<=normal.Members ||
                    (compact.Members+compact.Files)-(normal.Members+normal.Files)>WorkspaceLayout.RailWidth)
                    throw new Exception("Reclaimed space must benefit the list without shrinking chat or changing files.");
            }
            if(!WorkspaceLayout.InHeader(true,false) || WorkspaceLayout.InHeader(true,true) ||
                WorkspaceLayout.InHeader(false,false) || WorkspaceLayout.InHeader(false,true))
                throw new Exception("Only a collapsed T3code workspace uses the header.");
            // An unshown ContentControl builds its visual children on the first layout pass.
            Action arrange=delegate {
                surface.Measure(new Size(940,575));
                surface.Arrange(new Rect(0,0,940,575));
                surface.UpdateLayout();
            };
            arrange();
            var editor=GroupBotControls<TextBox>(surface).Single(x=>AutomationProperties.GetName(x)=="群聊消息正文");
            var picker=GroupBotControls<ListBox>(surface).Single(x=>AutomationProperties.GetName(x)=="群聊任务");
            var picked=picker.SelectedItem;
            var before=editor.Text;
            var marker=_monitorSidebar.Launcher;
            var splitter=GroupBotControls<GridSplitter>(surface).Single(g=>AutomationProperties.GetName(g)=="调整群聊与成员区域高度");
            foreach(bool expanded in new[]{true,false})
            {
                SetWorkspaceExpanded(expanded);
                arrange();
                var group=(Grid)_taskGroup;
                if(group.TranslatePoint(new Point(),surface).X!=(expanded?WorkspaceLayout.RailWidth:0) ||
                    editor.Text!=before || picker.SelectedItem!=picked || _monitorSidebar.Launcher!=marker ||
                    marker.ActualWidth<40 || _workspaceToggle.ActualWidth<20 || splitter.ActualWidth<150 ||
                    !surface.IsAncestorOf(editor) || !surface.IsAncestorOf(picker))
                    throw new Exception("Navigation layout changed the active group, composer or monitor launcher.");
            }
        }

        internal void CheckBotLayout(IWorkBots bots, WorkEvent work, string path)
        {
            RenderBotPanel((FrameworkElement)Content,1200,740,Path.Combine(path,"board.png"));
            _groupInitialWorkId = work.WorkId;
            SwitchView(TaskGroupView);
            var surface = (FrameworkElement)Content;
            RenderBotPanel(surface, 1200, 740, Path.Combine(path,"group.png"));
            RenderBotPanel(surface, 940, 575, Path.Combine(path,"small.png"));
            CheckGroupNavigationLayout(surface);
            foreach (double width in new double[]{722,760,870,990,1420})
            foreach (bool? requested in new bool?[]{null,true,false})
            {
                var bounds=new GroupPaneLayout(width,requested,500,450);
                if ((bounds.Files>0)!=(requested ?? width>=870) || width-bounds.Files-bounds.Members<GroupPaneLayout.MinFeed-1)
                    throw new Exception("File panel clips the message area.");
            }
            var filesToggle=GroupBotControls<Button>(surface).Single(b=>AutomationProperties.GetAutomationId(b)=="group-files-toggle");
            filesToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            RenderBotPanel(surface,940,575,Path.Combine(path,"files.png"));
            if (AutomationProperties.GetName(filesToggle)!="收起群聊文件") throw new Exception("Small file panel cannot open.");
            filesToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (AutomationProperties.GetName(filesToggle)!="显示群聊文件") throw new Exception("File panel cannot collapse.");
            if (CountRoleOptions(surface)!=2) throw new Exception("Missing Codex role choices.");
            CheckGroupMentionKeys(bots,work);
            CheckGroupWorkspace(surface,path);
            var body = GroupBotControls<TextBox>(surface).Single(t => AutomationProperties.GetName(t) == "群聊消息正文");
            RenderBotPanel(surface,1200,740,Path.Combine(path,"recipients.png"));
            foreach(var chip in GroupBotControls<CheckBox>(surface).Where(c=>AutomationProperties.GetAutomationId(c).StartsWith("group-recipient-") && c.IsEnabled)) {
                foreach(var x in new[] {4.0,chip.ActualWidth/2,chip.ActualWidth-4})
                    if (VisualTreeHelper.HitTest(chip,new Point(x,chip.ActualHeight/2))==null)
                        throw new Exception("Recipient hit area is incomplete: "+x+" / "+chip.ActualWidth+" by "+chip.ActualHeight);
            }
            Func<string,Button> at = name => GroupBotControls<Button>(surface).Single(b => AutomationProperties.GetName(b) == "@" + name);
            Func<string,CheckBox> option = name => GroupBotControls<CheckBox>(surface).Single(b => AutomationProperties.GetName(b) == "选择队友 " + name);
            var userRoles = bots.Read(work.WorkId).Roles.ToArray();
            foreach (var b in userRoles)
            {
                var open = GroupBotControls<Button>(surface).Single(x => AutomationProperties.GetName(x) == "打开 " + b.Name + " 统一对话");
                if (open.ActualHeight < 20 || at(b.Name).ActualWidth < 20 || (string)option(b.Name).Tag != b.Key)
                    throw new Exception("The member row or its recipient key is missing.");
            }
            if (!GroupMentions.IsTrigger("请＠",1) || !GroupMentions.IsTrigger("@",0) || GroupMentions.IsTrigger("a@b.com",1))
                throw new Exception("Group mention trigger failed.");
            body.Text = "请核对 ";
            body.CaretIndex = body.Text.Length;
            at("资料分析").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (body.Text != "请核对 @资料分析 " || option("资料分析").IsChecked != true || option("独立复核").IsChecked == true)
                throw new Exception("Mention selected the wrong member.");
            at("资料分析").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            body.Select(0, "请核对 @资料分析 ".Length);
            body.SelectedText = "";
            if (body.Text != "@资料分析 " || option("资料分析").IsChecked != true)
                throw new Exception("Deleting one of two mentions lost the recipient.");
            option("独立复核").IsChecked = true;
            at("独立复核").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            RenderBotPanel(surface,1200,740,Path.Combine(path,"mention.png"));
            CheckGroupSend(surface,path,body,option("资料分析"),option("独立复核"));
            var sendingPicker=GroupBotControls<ListBox>(surface).Single(t => AutomationProperties.GetName(t)=="群聊任务");
            sendingPicker.IsEnabled=false;
            _selectTaskGroup("work-1");
            if (body.Text != "@独立复核 @资料分析 " || (string)sendingPicker.SelectedValue != work.WorkId)
                throw new Exception("Reopening T3code switched tasks during submission.");
            sendingPicker.IsEnabled=true;
            _selectTaskGroup("work-1");
            surface.UpdateLayout();
            if (body.Text != "" || GroupBotControls<Button>(surface).Any(b=>AutomationProperties.GetName(b)=="@资料分析") || CountRoleOptions(surface)!=0) throw new Exception("Cross-group recipient leak.");
            _selectTaskGroup(work.WorkId);
            surface.UpdateLayout();
            if (CountRoleOptions(surface)!=2) throw new Exception("Codex choices not restored.");
            if (body.Text != "@独立复核 @资料分析 " || option("资料分析").IsChecked != true || option("独立复核").IsChecked != true)
                throw new Exception("Mention draft lost.");
            body.Select(0, "@独立复核 ".Length);
            body.SelectedText = "";
            if (option("独立复核").IsChecked != true || !option("独立复核").IsEnabled)
                throw new Exception("Switching work lost the manual choice behind a mention.");
            _selectTaskGroup("work-1");
            _selectTaskGroup(work.WorkId);
            surface.UpdateLayout();
            if (option("独立复核").IsChecked != true || option("资料分析").IsChecked != true)
                throw new Exception("Mixed manual and mention draft lost.");
            body.Clear();
            if (option("资料分析").IsChecked == true || option("独立复核").IsChecked != true || !option("独立复核").IsEnabled)
                throw new Exception("Manual and mentioned recipients were not isolated.");
            option("独立复核").IsChecked = false;
            body.Text = "外部粘贴 @资料分析 user@example.net";
            if (option("资料分析").IsChecked == true) throw new Exception("Pasted text must not address a bot.");
            body.Clear();
            var rows=new[]{new TaskGroupUnreadPickerRow(work),new TaskGroupUnreadPickerRow(_services.Conversation.Work("work-1"))};
            var noGroup=BuildBotEditor(rows,null);
            var unscoped=(FrameworkElement)noGroup.Content;
            RenderBotPanel(unscoped,794,614,Path.Combine(path,"no-group.png"));
            if (GroupBotControls<Button>(unscoped).Count(b=>AutomationProperties.GetAutomationId(b).StartsWith("bot-agent-"))!=5 ||
                GroupBotControls<Button>(unscoped).Single(b=>AutomationProperties.GetName(b)=="提交 bot").IsEnabled)
                throw new Exception("Unscoped setup may only preview providers.");
            noGroup.Close();
            var editor = BuildBotEditor(rows,work.WorkId,true,"Dot");
            var form = (FrameworkElement)editor.Content;
            RenderBotPanel(form,794,614,Path.Combine(path,"editor.png"));
            if (GroupBotControls<TextBox>(form).Single(t=>AutomationProperties.GetName(t)=="bot 名称").Text!="资料助手" ||
                GroupBotControls<CheckBox>(form).Single().IsChecked!=true ||
                GroupBotControls<Button>(form).Any(b=>AutomationProperties.GetAutomationId(b).StartsWith("bot-agent-")))
                throw new Exception("Existing bot lost or mixed into the creator.");
            editor.Close();

            var create=BuildBotEditor(rows,work.WorkId);
            var autoForm=(FrameworkElement)create.Content;
            RenderBotPanel(autoForm,794,614,Path.Combine(path,"new.png"));
            Func<string,Button> command=name=>GroupBotControls<Button>(autoForm).Single(b=>AutomationProperties.GetName(b)==name);
            Func<string,ComboBox> combo=name=>GroupBotControls<ComboBox>(autoForm).Single(b=>AutomationProperties.GetName(b)==name);
            Func<string,TextBox> entry=name=>GroupBotControls<TextBox>(autoForm).Single(b=>AutomationProperties.GetName(b)==name);
            Action<Button> click=b=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var agents=GroupBotControls<Button>(autoForm).Select(b=>AutomationProperties.GetAutomationId(b)).ToArray();
            var expected=new[]{"Codex","Gemini","DeepSeek","WorkBuddy","Dot"}.Select(p=>"bot-agent-"+p);
            if (!agents.Where(id=>id.StartsWith("bot-agent-")).SequenceEqual(expected) || agents.Any(id=>id.StartsWith("bot-member-")) ||
                GroupBotControls<TextBlock>(autoForm).Any(t=>t.Text.Contains("资料分析") || t.Text.Contains("资料助手")))
                throw new Exception("Creation must contain one tile per provider, without member names.");
            var apply=command("提交 bot");
            var modes=GroupBotControls<RadioButton>(autoForm).ToArray();
            var nameBox=entry("bot 名称");
            var dutiesBox=entry("角色职责");
            var templates=combo("角色模板");
            if (apply.IsEnabled || modes[0].IsChecked!=true || modes[1].IsChecked==true || templates.Items.Count!=6 ||
                nameBox.Text!="" || dutiesBox.Text!="") throw new Exception("A fresh draft must start blank and provision by default.");
            nameBox.Text="校对员";
            dutiesBox.Text="独立校对";
            if(!apply.IsEnabled) throw new Exception("Creation still requires an existing thread.");
            templates.SelectedItem=templates.Items.OfType<BotRoleTemplate>().Single(t=>t.Id=="terms");
            if (nameBox.Text!="术语审校员" || !dutiesBox.Text.Contains("术语表") || !apply.IsEnabled)
                throw new Exception("Applying a role template lost fields.");
            RenderBotPanel(autoForm,794,614,Path.Combine(path,"template.png"));
            RenderBotPanel(autoForm,625,455,Path.Combine(path,"compact.png"));
            if (apply.ActualHeight<25 || apply.TranslatePoint(new Point(),autoForm).Y+apply.ActualHeight>455)
                throw new Exception("Save action is clipped in compact mode.");
            combo("bot 所属工作").SelectedIndex=1;
            if (nameBox.Text!="" || dutiesBox.Text!="" || apply.IsEnabled) throw new Exception("Work switch leaked a role draft.");
            combo("bot 所属工作").SelectedIndex=0;
            if (nameBox.Text!="术语审校员" || !dutiesBox.Text.Contains("术语表")) throw new Exception("Per-work draft not restored.");
            templates.SelectedIndex=0;
            if (nameBox.Text!="校对员" || dutiesBox.Text!="独立校对") throw new Exception("Blank draft overwritten by preset.");
            nameBox.Text="独立复核";
            if (apply.IsEnabled) throw new Exception("Duplicate role accepted.");
            nameBox.Text="校对员";
            var linkBox=entry("独立对话链接或编号");
            foreach(var p in new[]{"Gemini","DeepSeek","WorkBuddy"})
            {
                click(command("智能体 "+p));
                autoForm.UpdateLayout();
                if (apply.IsEnabled || linkBox.Text!="" || nameBox.Text!="") throw new Exception("Binding draft crossed providers.");
                nameBox.Text=p+"审校";
                linkBox.Text=p=="WorkBuddy"?"buddy_abcdef":p=="Gemini"?"https://gemini.google.com/app/abc123":
                    "https://chat.deepseek.com/a/chat/s/ab12-3456";
                if (!apply.IsEnabled || !linkBox.IsEnabled || linkBox.ActualWidth < 100) throw new Exception("Independent binding entry unavailable.");
                RenderBotPanel(autoForm,794,614,Path.Combine(path,p+".png"));
                RenderBotPanel(autoForm,625,455,Path.Combine(path,p+"-compact.png"));
            }
            click(command("智能体 Gemini"));
            if (!apply.IsEnabled || nameBox.Text!="Gemini审校" || linkBox.Text!="https://gemini.google.com/app/abc123")
                throw new Exception("Per-agent draft lost.");
            click(command("智能体 Dot"));
            RenderBotPanel(autoForm,794,614,Path.Combine(path,"occupied.png"));
            if (apply.IsEnabled) throw new Exception("Create could overwrite an existing bot.");
            click(command("管理成员"));
            autoForm.UpdateLayout();
            if (GroupBotControls<Button>(autoForm).Count(b=>AutomationProperties.GetAutomationId(b).StartsWith("bot-member-"))<3)
                throw new Exception("Management is missing existing bots.");
            click(command("新建 bot"));
            autoForm.UpdateLayout();
            if (nameBox.Text!="校对员" || dutiesBox.Text!="独立校对") throw new Exception("Mode switch lost role draft.");
            modes[1].IsChecked=true;
            modes[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(apply.IsEnabled) throw new Exception("Existing mode requires an explicit selection.");
            modes[0].IsChecked=true;
            modes[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(!apply.IsEnabled) throw new Exception("Mode change lost the new role draft.");
            click(command("保存为个人模板"));
            if (_services.BotTemplates.Read().Personal.Single().Name!="校对员" || !((BotRoleTemplate)templates.SelectedItem).IsPersonal)
                throw new Exception("Saving a preset must not create an account.");
            if (bots.Read(work.WorkId).Roles.Count()!=2) throw new Exception("Template save changed the member list.");
            create.Close();
            var another=BuildBotEditor(rows,rows[1].WorkId);
            var otherForm=(FrameworkElement)another.Content;
            RenderBotPanel(otherForm,794,614,Path.Combine(path,"reuse.png"));
            var reuse=GroupBotControls<ComboBox>(otherForm).Single(t=>AutomationProperties.GetName(t)=="角色模板");
            reuse.SelectedIndex=1;
            if (GroupBotControls<TextBox>(otherForm).Single(t=>AutomationProperties.GetName(t)=="bot 名称").Text!="校对员" ||
                !GroupBotControls<RadioButton>(otherForm).First().IsChecked.Value)
                throw new Exception("Cross-work template reuse did not use a fresh conversation.");
            another.Close();
            var view=new BotSetupView(this,rows);
            var controller=new BotSetupController(view,_services.BotWorkspace,_services.BotTemplates);
            controller.Start(rows,work.WorkId,false,null);
            view.Name.Text="原稿";
            view.Duties.Text="空白页里手写的内容";
            view.Templates.SelectedIndex=1;
            var savedPreset=(BotRoleTemplate)view.Templates.SelectedItem;
            view.Duties.Text="校对模板的修改";
            controller.RemovePersonal(savedPreset);
            if (!view.Templates.SelectedItem.ToString().StartsWith("临时草稿") || _services.BotTemplates.Read().Personal.Length!=0)
                throw new Exception("Removed template must only remain in local draft state.");
            view.Templates.SelectedIndex=0;
            if (view.Name.Text!="原稿" || view.Duties.Text!="空白页里手写的内容")
                throw new Exception("Removing a preset clobbered the blank draft.");
            view.Work.SelectedIndex=1;
            if (view.Templates.Items.Count!=6) throw new Exception("A removed template leaked to another work.");
            view.Work.SelectedIndex=0;
            view.Templates.SelectedIndex=1;
            if (view.Name.Text!="校对员" || view.Duties.Text!="校对模板的修改")
                throw new Exception("Removed template lost its local edits.");
            RenderBotPanel((FrameworkElement)view.Dialog.Content,625,455,Path.Combine(path,"removed.png"));
            view.Dialog.Close();
            var roles = bots.Read(work.WorkId).Roles;
            var roleEditor = BuildBotEditor(rows,work.WorkId,true,roles.First().Key);
            RenderBotPanel((FrameworkElement)roleEditor.Content,794,614,Path.Combine(path,"role.png"));
            if (!GroupBotControls<Button>(roleEditor.Content as DependencyObject).Single(b=>AutomationProperties.GetName(b)=="提交 bot").IsEnabled ||
                (string)GroupBotControls<RadioButton>((FrameworkElement)roleEditor.Content).First().Content!="保留当前对话")
                throw new Exception("Editing an existing role depends on the Codex thread listing.");
            roleEditor.Close();
            SwitchView(1);
        }

        private void CheckGroupMentionKeys(IWorkBots bots, WorkEvent work)
        {
            var text = new TextBox { MaxLength = WorkGroupLedger.MessageLimit };
            var hint = new TextBlock();
            var confirm = new Button();
            var mention = new GroupMentions(text,hint,confirm,delegate { });
            var data = bots.Read(work.WorkId);
            var members = TaskGroupMember.ListFor(work.WorkId,work.Title,data,provider => _services.AvailableBotTarget(work.WorkId,provider));
            var checks = members.Where(m => !m.IsAdministrator).Select(GroupMemberOption).ToList();
            var target = members.Single(m => m.Name == "独立复核");
            var selected = checks.Single(o => (string)o.Tag == target.Key);
            mention.Bind(work.WorkId,members,checks);
            Func<System.Windows.Input.Key,bool> key = k => mention.HandleKey(k,System.Windows.Input.ModifierKeys.None);
            text.AppendText("请");
            text.AppendText("＠");
            if (mention.Ready || !key(System.Windows.Input.Key.Down) || !key(System.Windows.Input.Key.Up))
                throw new Exception("The member picker did not consume the selection keys.");
            text.AppendText("独立");
            if (mention.Ready || !key(System.Windows.Input.Key.Enter) || !mention.Ready || text.Text != "请@独立复核 " ||
                selected.IsChecked != true || checks.Count(o => (string)o.Tag != "Dot" && o.IsChecked == true) != 1)
                throw new Exception("Enter did not select the exact role.");
            var other = checks.Single(o => (string)o.Tag == members.Single(m => m.Name == "资料分析").Key);
            other.IsChecked = true;
            mention.ResetManualRecipients();
            if (!mention.Ready || selected.IsChecked != true || other.IsChecked == true ||
                checks.Any(o => (string)o.Tag == "Dot") || !TaskGroupAudience.Recipients(members,new[]{target.Key,"Dot","Dot"}).SequenceEqual(new[]{target.Key,"Dot"}))
                throw new Exception("The quote reset lost a named recipient or retained a manual recipient.");
            selected.IsChecked = false;
            if (mention.Ready) throw new Exception("Missing named recipient did not prevent submission.");
            mention.ResetManualRecipients();
            var newMembers = TaskGroupMember.ListFor(work.WorkId,work.Title,data,provider => _services.AvailableBotTarget(work.WorkId,provider));
            newMembers.Single(m => m.Key == target.Key).Binding = "changed";
            mention.Bind(work.WorkId,newMembers,newMembers.Where(m => !m.IsAdministrator).Select(GroupMemberOption).ToList());
            if (mention.Ready || hint.Visibility != Visibility.Visible) throw new Exception("Changed target silently accepted.");
            text.Clear();
            if (!mention.Ready) throw new Exception("Deleting the stale address did not unlock the composer.");
            var manual = members.Where(m => !m.IsAdministrator).Select(GroupMemberOption).ToList();
            mention.Bind(work.WorkId,members,manual);
            manual.Single(o => (string)o.Tag == target.Key).IsChecked = true;
            mention.Bind(work.WorkId,newMembers,newMembers.Where(m => !m.IsAdministrator).Select(GroupMemberOption).ToList());
            if (mention.Ready || confirm.Visibility != Visibility.Visible) throw new Exception("Manual rebind silently accepted.");
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!mention.Ready) throw new Exception("Recipient review did not unlock draft.");
            mention.Bind(work.WorkId,members,members.Where(m => !m.IsAdministrator).Select(GroupMemberOption).ToList());
            text.AppendText("@");
            text.AppendText("查无此人");
            if (!key(System.Windows.Input.Key.Enter) || mention.Ready || !key(System.Windows.Input.Key.Escape) || !mention.Ready)
                throw new Exception("Missing matches must not submit the message.");
            text.Clear();
            text.AppendText("@");
            text.AppendText("资料分");
            if (!key(System.Windows.Input.Key.Tab) || text.Text != "@资料分析 " || !mention.Ready)
                throw new Exception("Tab completion failed.");
        }

        private static IEnumerable<T> GroupBotControls<T>(DependencyObject root) where T : FrameworkElement
        {
            var control = root as T;
            if (control != null) yield return control;
            for (int i=0; i<VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (var child in GroupBotControls<T>(VisualTreeHelper.GetChild(root,i))) yield return child;
        }

        private static int CountRoleOptions(DependencyObject root)
        {
            var option = root as CheckBox;
            int count = option != null && (option.Tag as string ?? "").StartsWith("bot-") ? 1 : 0;
            for (int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++) count+=CountRoleOptions(VisualTreeHelper.GetChild(root,i));
            return count;
        }

        private static void RenderBotPanel(FrameworkElement view, int width, int height, string file)
        {
            view.Measure(new Size(width,height));
            view.Arrange(new Rect(0,0,width,height));
            view.UpdateLayout();
            var image = new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
            image.Render(view);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using (var stream = File.Create(file)) png.Save(stream);
        }
    }
}
