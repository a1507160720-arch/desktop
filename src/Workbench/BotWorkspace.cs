using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DailyWorkDesk
{
    // The editor consumes capabilities. Only the adapter can provision or rebind a conversation.
    internal interface IBotWorkspace
    {
        IEnumerable<BotAgent> Catalog { get; }
        BotWorkspaceSnapshot Open(string workId, string title);
        List<RoleThread> Available(BotWorkspaceSnapshot snapshot, BotChoice choice);
        WorkBot Save(BotWorkspaceSnapshot snapshot, BotChoice choice, BotSetup input);
        void Remove(BotWorkspaceSnapshot snapshot, BotChoice choice);
    }

    internal enum BotBindingKind { Independent, Bound, Local, Primary }
    internal enum BotConversation { Work, New, Keep, Pick, Link }

    internal sealed class BotAgent
    {
        internal readonly string Provider, Description;
        internal readonly BotBindingKind Kind;
        internal BotAgent(string provider, string description, BotBindingKind kind)
        {
            Provider=provider; Description=description; Kind=kind;
        }
        internal bool Linked { get { return Kind == BotBindingKind.Bound; } }
        internal bool Multiple { get { return Linked || Independent; } }
        internal bool Independent { get { return Kind == BotBindingKind.Independent; } }
    }

    internal sealed class BotChoice
    {
        internal BotAgent Agent;
        internal WorkBot Existing;
        internal string Caption, Binding, TargetLabel, Key;
        internal bool Occupied;
        internal bool Primary { get { return Agent.Kind == BotBindingKind.Primary && BotTargets.Supports(Agent.Provider); } }
        internal bool CanConfigure { get { return !Primary && !Occupied && (Agent.Multiple || Binding != null); } }
        internal bool Changed { get { return Existing != null && !Agent.Multiple && !Primary && Binding != Existing.BindingKey; } }
        internal BotConversation DefaultConversation
        {
            get { return Agent.Linked ? BotConversation.Link : !Agent.Independent ? BotConversation.Work : Existing==null ? BotConversation.New : BotConversation.Keep; }
        }
        internal bool CanProvision { get { return DefaultConversation==BotConversation.New; } }
    }

    internal sealed class BotWorkspaceSnapshot
    {
        internal readonly WorkBotRoster Roster;
        internal readonly List<BotChoice> Create = new List<BotChoice>();
        internal readonly List<BotChoice> Manage = new List<BotChoice>();
        internal BotWorkspaceSnapshot(WorkBotRoster roster) { Roster=roster; }

        internal void Require(BotChoice choice)
        {
            if (choice == null || (!Create.Contains(choice) && !Manage.Contains(choice)))
                throw new InvalidDataException("群聊或智能体已变化，请重新选择。");
        }
    }

    internal sealed class BotSetup
    {
        internal string Name, Duties, Link;
        internal bool Join;
        internal BotConversation Conversation;
        internal bool Provision { get { return Conversation==BotConversation.New; } }
        internal RoleThread Thread;

        internal string Validate(BotWorkspaceSnapshot snapshot, BotChoice choice)
        {
            if (snapshot == null || choice == null) return "请先选择工作和智能体。";
            snapshot.Require(choice);
            if (choice.Primary) return "主对话使用默认名称，请在新建页添加独立对话。";
            if (choice.Occupied) return "本群已配置该智能体，请在「管理成员」中编辑。";
            if (!choice.CanConfigure) return "请先在工作中绑定专属对话。";
            if (String.IsNullOrWhiteSpace(Name)) return "请填写 bot 名称。";
            if (choice.Agent.Independent && String.IsNullOrWhiteSpace(Duties)) return "请填写角色职责。";
            try {
                WorkBots.ValidateDraft(choice.Agent.Provider, Name.Trim(), choice.Agent.Independent ? (Duties ?? "").Trim() : null,
                    snapshot.Roster.Visible.Where(b => b.Key != choice.Key).Select(b => b.Name));
                if (choice.Agent.Linked)
                {
                    if (Conversation != BotConversation.Link || Thread != null) return "请选择独立绑定对话。";
                    if (BotTargets.Same(choice.Agent.Provider,Name.Trim()) ||
                        snapshot.Manage.Any(m=>m.Primary && BotTargets.Same(m.Caption,Name.Trim())))
                        return "请为新成员取一个与主对话不同的名字。";
                    var target=BotTargets.Normalize(choice.Agent.Provider,Link);
                    if (snapshot.Manage.Any(m=>m.Agent.Provider==choice.Agent.Provider && m.Key!=choice.Key &&
                        BotTargets.Same(m.TargetLabel,target))) return "这条对话已绑定本群成员，请选择另一条对话。";
                }
                else if (Link != null) return "当前智能体不接受对话链接。";
            } catch (InvalidDataException e) { return e.Message; }
            if (Conversation==BotConversation.Pick)
            {
                if (!choice.Agent.Independent || Thread==null || String.IsNullOrWhiteSpace(Thread.Id))
                    return "请选择一条未被其他成员占用的 Codex 对话。";
            }
            else if (Conversation!=choice.DefaultConversation || Thread!=null) return "不支持该对话方式，请重新选择。";
            if (!choice.Agent.Independent && !String.IsNullOrWhiteSpace(Duties))
                return "当前智能体不接受 Codex 角色职责。";
            return null;
        }
    }

    internal sealed class WorkBotWorkspace : IBotWorkspace
    {
        private readonly IWorkBots store;
        private readonly Func<string,string,string> resolve;
        private readonly Func<string,string,List<RoleThread>> available;
        private readonly ICodexRoleFactory factory;
        private static readonly BotAgent[] Agents = {
            new BotAgent("Codex", "独立对话", BotBindingKind.Independent),
            new BotAgent("Gemini", "独立绑定", BotBindingKind.Bound),
            new BotAgent("DeepSeek", "独立绑定", BotBindingKind.Bound),
            new BotAgent("WorkBuddy", "独立绑定", BotBindingKind.Bound),
            new BotAgent("Dot", "本机执行", BotBindingKind.Local)
        };

        internal WorkBotWorkspace(IWorkBots store, Func<string,string,string> resolve,
            Func<string,string,List<RoleThread>> available, ICodexRoleFactory factory)
        {
            this.store=store; this.resolve=resolve; this.available=available; this.factory=factory;
        }

        public IEnumerable<BotAgent> Catalog { get { return Array.AsReadOnly(Agents); } }

        public BotWorkspaceSnapshot Open(string workId, string title)
        {
            var roster = store.Read(workId);
            var snapshot = new BotWorkspaceSnapshot(roster);
            foreach (var bot in roster.Individuals.Reverse())
                snapshot.Manage.Add(new BotChoice { Key=bot.Key, Agent=Catalog.Single(a=>a.Provider==bot.Member),
                    Existing=bot, Caption=bot.Name, Binding=bot.BindingKey, TargetLabel=bot.Target });

            var targets = Catalog.ToDictionary(a=>a.Provider, a=>resolve(workId,a.Provider));
            var labels = TaskGroupMember.ListFor(workId,title,roster,p=>targets[p]).ToDictionary(m=>m.Key);
            foreach (var agent in Catalog)
            {
                var key=agent.Provider;
                var existing=agent.Linked ? null : roster.Find(key);
                var target=targets[key];
                var binding=WorkBotRoster.Fingerprint(workId,key,target);
                string label = target == null ? null : agent.Kind == BotBindingKind.Local ? "当前工作 · 本机执行" :
                    target.Split('?', '#')[0];
                // Template selection never exposes saved members as agent types.
                snapshot.Create.Add(new BotChoice {
                    Agent=agent, Caption=key, Key=agent.Multiple ? null : key,
                    Occupied=!agent.Multiple && (existing!=null || binding!=null),
                    Binding=agent.Multiple ? null : binding, TargetLabel=agent.Multiple ? null : label
                });
                if (existing == null && binding == null) continue;
                var bound = agent.Multiple ? new BotAgent(key,"主对话",BotBindingKind.Primary) : agent;
                snapshot.Manage.Add(new BotChoice { Agent=bound, Existing=existing, Key=key,
                    Caption=existing != null ? existing.Name : labels[key].Name, Binding=binding, TargetLabel=label });
            }
            return snapshot;
        }

        public List<RoleThread> Available(BotWorkspaceSnapshot snapshot, BotChoice choice)
        {
            snapshot.Require(choice);
            if (!choice.Agent.Independent) throw new InvalidDataException("当前智能体只使用该工作的对话。");
            return available(snapshot.Roster.WorkId,choice.Key);
        }

        public WorkBot Save(BotWorkspaceSnapshot snapshot, BotChoice choice, BotSetup input)
        {
            var error=input.Validate(snapshot,choice);
            if (error!=null) throw new InvalidDataException(error);
            var roster=snapshot.Roster;
            string name=input.Name.Trim();
            if (choice.Agent.Linked)
                return store.SaveConversation(roster,choice.Key,choice.Agent.Provider,name,input.Join,input.Link);
            if (input.Provision)
                return store.CreateRole(roster,name,input.Join,input.Duties,factory);
            string expectedThread=null;
            if (input.Conversation==BotConversation.Keep)
            {
                // The client supplies no target for a metadata-only edit.
                expectedThread=choice.Existing.ThreadId;
                store.SaveRole(roster,choice.Key,name,input.Join,expectedThread,input.Duties,choice.Existing.ThreadTitle);
            }
            else if (input.Conversation==BotConversation.Pick)
            {
                var target=available(roster.WorkId,choice.Key).SingleOrDefault(t => t.Id == input.Thread.Id);
                if (target == null) throw new InvalidDataException("对话已被占用或不再可用，请重新选择。");
                expectedThread=target.Id;
                store.SaveRole(roster,choice.Key,name,input.Join,expectedThread,input.Duties,target.NativeTitle ?? target.Title);
            }
            else store.Save(roster,choice.Agent.Provider,name,input.Join,choice.Binding);
            var saved=store.Read(roster.WorkId).Visible.SingleOrDefault(b => b.Name == name);
            if (saved == null || saved.Joined != input.Join || saved.Member != choice.Agent.Provider ||
                (choice.Key != null && choice.Key != saved.Key) ||
                (choice.Agent.Independent ? saved.ThreadId != expectedThread || saved.Role != input.Duties.Trim() : saved.BindingKey != choice.Binding))
                throw new InvalidDataException("保存结果已变化。请在「管理成员」核对。");
            return saved;
        }

        public void Remove(BotWorkspaceSnapshot snapshot, BotChoice choice)
        {
            snapshot.Require(choice);
            if (!snapshot.Manage.Contains(choice) || choice.Existing == null)
                throw new InvalidDataException("请选择已保存的 bot。");
            store.Remove(snapshot.Roster,choice.Key);
            if (store.Read(snapshot.Roster.WorkId).Find(choice.Key) != null)
                throw new InvalidDataException("该成员仍在清单中，请刷新核对。");
        }
    }
}
