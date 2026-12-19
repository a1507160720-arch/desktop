using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    // Names are local presentation data. Only a verified, canonical member may enter the ledger.
    internal interface IWorkBots
    {
        WorkBotRoster Read(string work);
        void Save(WorkBotRoster current, string member, string name, bool joined, string expectedBinding);
        WorkBot SaveConversation(WorkBotRoster current, string key, string provider, string name, bool joined, string target);
        void SaveRole(WorkBotRoster current, string key, string name, bool joined, string thread, string role, string threadTitle = null);
        WorkBot CreateRole(WorkBotRoster current, string name, bool joined, string role, ICodexRoleFactory factory);
        void Remove(WorkBotRoster current, string member);
        void VerifyAndLabel(WorkBotRoster displayed, GroupPost post);
    }

    internal sealed class WorkBot
    {
        public string Member { get; set; }
        public string Name { get; set; }
        public string BindingKey { get; set; }
        public string Id { get; set; }
        public string ThreadId { get; set; }
        public string Role { get; set; }
        public string ThreadTitle { get; set; }
        public string Conversation { get; set; }
        internal bool LegacyAlias { get { return Id == null && BotTargets.Supports(Member); } }
        internal string Key { get { return Id == null ? Member : "bot-" + Id; } }
        internal string Target { get { return Member == "Codex" ? "codex://threads/" + ThreadId : Conversation; } }
        public bool Joined { get; set; }
    }

    internal sealed class WorkBotRoster
    {
        public string WorkId { get; set; }
        public string Revision { get; set; }
        public WorkBot[] Bots { get; set; }
        internal WorkBot Find(string member) { return Bots.SingleOrDefault(b => b.Key == member); }

        internal IEnumerable<WorkBot> Individuals { get { return Bots.Where(b => b.Id != null); } }
        internal IEnumerable<WorkBot> Roles { get { return Individuals.Where(b => b.Member == "Codex"); } }
        internal IEnumerable<WorkBot> Conversations { get { return Individuals.Where(b => BotTargets.Supports(b.Member)); } }
        internal IEnumerable<WorkBot> Visible { get { return Bots.Where(b => !b.LegacyAlias); } }
        internal static string Fingerprint(string work, string member, string target)
        {
            if (String.IsNullOrWhiteSpace(target)) return null;
            string key = new JavaScriptSerializer().Serialize(new[] { work, member, target });
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", "").ToLowerInvariant();
        }
    }

    internal sealed partial class WorkBots : IWorkBots
    {
        private readonly string folder;
        private readonly Func<string,string,string> resolve;
        private readonly Action<string,string> checkThread;
        private readonly IBotTargetPolicy targets;
        internal WorkBots(string data, Func<string,string,string> target, Action<string,string> check = null, IBotTargetPolicy policy = null)
        {
            folder = Path.Combine(data, "task-bots-v1");
            resolve = target;
            checkThread = check;
            targets = policy;
        }

        private string Location(string work)
        {
            if (!Regex.IsMatch(work ?? "", @"\A[a-z0-9][a-z0-9._-]{0,119}\z"))
                throw new InvalidDataException("请先选择有效的工作。");
            return Path.Combine(folder, "bots-" + work + ".json");
        }

        private static void Validate(WorkBotRoster roster, string work)
        {
            if (roster == null || roster.WorkId != work || roster.Bots == null ||
                !Regex.IsMatch(roster.Revision ?? "", @"\A[0-9a-f]{32}\z"))
                throw new InvalidDataException("无法核对当前工作的 bot 清单。");
            var members = new HashSet<string>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var bot in roster.Bots)
            {
                if (bot == null || !WorkGroupLedger.Members.Contains(bot.Member) || !members.Add(bot.Key) ||
                    !Regex.IsMatch(bot.BindingKey ?? "", @"\A[0-9a-f]{64}\z"))
                    throw new InvalidDataException("bot 执行器或绑定记录无效。");
                if (bot.Id != null)
                {
                    if (!Regex.IsMatch(bot.Id, @"\A[0-9a-f]{32}\z") || !targets.Add(bot.Target) ||
                        bot.BindingKey != WorkBotRoster.Fingerprint(work,bot.Key,bot.Target))
                        throw new InvalidDataException("成员编号或独立对话绑定无效。");
                    if (bot.Member == "Codex")
                    {
                        Guid thread;
                        if (bot.Conversation != null || !Guid.TryParseExact(bot.ThreadId,"D",out thread) ||
                            thread == Guid.Empty || thread.ToString("D") != bot.ThreadId)
                            throw new InvalidDataException("Codex 对话绑定无效。");
                        ValidateRole(bot.Name,bot.Role);
                    }
                    else if (bot.ThreadId != null || bot.ThreadTitle != null || bot.Role != null ||
                        bot.Target != BotTargets.Normalize(bot.Member,bot.Conversation) ||
                        String.Equals(bot.Name,bot.Member,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("请为独立对话设置有效的绑定和专属名称。");
                }
                else if (bot.Conversation != null) throw new InvalidDataException("独立对话缺少成员编号。");
                ValidateName(bot.Member,bot.Name,bot.LegacyAlias ? new HashSet<string>() : names);
            }
        }

        internal static void ValidateDraft(string provider, string name, string duties, IEnumerable<string> existingNames)
        {
            ValidateName(provider,name,new HashSet<string>(existingNames,StringComparer.OrdinalIgnoreCase));
            if (duties != null) ValidateRole(name,duties);
        }

        private static void ValidateRole(string name,string role)
        {
            if (String.IsNullOrWhiteSpace(role) || role.Length > 500 ||
                String.Equals(name,"Codex",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("请为 Codex 队友填写独立名称和 1 至 500 个字符的职责。");
        }

        private static void ValidateName(string member,string name,HashSet<string> names)
        {
            if (String.IsNullOrWhiteSpace(name) || name.Length > 20 || name != name.Trim() ||
                Regex.IsMatch(name,@"[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]") || name == "你" ||
                WorkGroupLedger.Members.Any(m => m != member && String.Equals(m,name,StringComparison.OrdinalIgnoreCase)) ||
                !names.Add(name))
                throw new InvalidDataException("请用 1 至 20 个字符命名，不可重名或冒用其他成员名称。");
        }

        public WorkBotRoster Read(string work)
        {
            string path = Location(work);
            string text;
            try { text = File.ReadAllText(path, Encoding.UTF8); }
            catch (FileNotFoundException) { return Empty(work); }
            catch (DirectoryNotFoundException) { return Empty(work); }
            var roster = new JavaScriptSerializer().Deserialize<WorkBotRoster>(text);
            Validate(roster, work);
            return roster;
        }

        private static WorkBotRoster Empty(string work)
        {
            return new WorkBotRoster { WorkId = work, Bots = new WorkBot[0] };
        }

        public void Save(WorkBotRoster current, string member, string name, bool joined, string expectedBinding)
        {
            if (!WorkGroupLedger.Members.Contains(member) || BotTargets.Supports(member)) throw new InvalidDataException("请选择有效的执行器。");
            WithBindingLock(() => {
                var key = WorkBotRoster.Fingerprint(current.WorkId, member, resolve(current.WorkId, member));
                if (key == null || key != expectedBinding) throw new InvalidDataException("绑定已变化或不可用，请重新打开并确认。");
                StoreUnderLock(current, member, new WorkBot { Member = member, Name = (name ?? "").Trim(), Joined = joined, BindingKey = key });
            });
        }

        public WorkBot SaveConversation(WorkBotRoster current, string key, string provider, string name, bool joined, string target)
        {
            var existing = key == null ? null : current.Find(key);
            if (key != null && (existing == null || existing.Id == null || existing.Member != provider))
                throw new InvalidDataException("成员已变化，请重新选择。");
            var bot = new WorkBot { Id = existing == null ? Guid.NewGuid().ToString("N") : existing.Id,
                Member = provider, Name = (name ?? "").Trim(), Joined = joined,
                Conversation = BotTargets.Normalize(provider,target) };
            bot.BindingKey = WorkBotRoster.Fingerprint(current.WorkId,bot.Key,bot.Target);
            Store(current,bot.Key,bot);
            var saved = Read(current.WorkId).Find(bot.Key);
            if (saved == null || saved.BindingKey != bot.BindingKey || saved.Name != bot.Name || saved.Joined != joined)
                throw new InvalidDataException("保存结果已变化，请刷新后核对。");
            return saved;
        }

        public void SaveRole(WorkBotRoster current, string key, string name, bool joined, string thread, string role, string threadTitle = null)
        {
            Guid parsed;
            if (!Guid.TryParseExact(thread,"D",out parsed) || parsed == Guid.Empty)
                throw new InvalidDataException("请选择 Codex 对话。");
            var existing = current.Find(key);
            if (key != null && (existing == null || existing.Id == null || existing.Member != "Codex"))
                throw new InvalidDataException("成员已变化，请重新选择。");
            var bot = new WorkBot { Id = existing == null ? Guid.NewGuid().ToString("N") : existing.Id,
                Member = "Codex", Name = (name ?? "").Trim(), Joined = joined,
                ThreadId = parsed.ToString("D"), ThreadTitle = threadTitle, Role = (role ?? "").Trim() };
            bot.BindingKey = WorkBotRoster.Fingerprint(current.WorkId,bot.Key,bot.Target);
            Store(current,bot.Key,bot);
        }

        internal static void CheckAvailable(string data, string thread, string exceptWork, string exceptKey)
        {
            if(new GroupMonitorInbox(data).Reserved(thread))
                throw new InvalidDataException("该会话是群监控专用，不能绑定为执行成员。");
            var store = new WorkBots(data,null);
            if (!Directory.Exists(store.folder)) return;
            foreach (var file in Directory.EnumerateFiles(store.folder,"bots-*.json"))
            {
                var work = Path.GetFileNameWithoutExtension(file).Substring(5);
                if (store.Read(work).Roles.Any(bot => (work != exceptWork || bot.Key != exceptKey) &&
                        String.Equals(bot.ThreadId,thread,StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("该对话已绑定其他 bot，请选择独立对话。");
            }
        }

        public void Remove(WorkBotRoster current, string member) { Store(current, member, null); }

        private void Store(WorkBotRoster current, string member, WorkBot replacement)
        {
            WithBindingLock(() => StoreUnderLock(current,member,replacement));
        }

        internal static void WithBindingLock(Action action)
        {
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.WebBindings"))
            {
                bool acquired;
                try { acquired = gate.WaitOne(TimeSpan.FromSeconds(3)); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new IOException("绑定正在保存，请稍后重试。");
                try { action(); }
                finally { gate.ReleaseMutex(); }
            }
        }

        private void StoreUnderLock(WorkBotRoster current, string member, WorkBot replacement)
        {
            string path = Location(current.WorkId);
            Directory.CreateDirectory(folder);
            using (File.Open(Path.Combine(folder,"roster.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                var previous = Read(current.WorkId);
                CheckRevision(current, previous);
                var bots = previous.Bots.Where(b => b.Key != member).ToList();
                if (replacement != null) bots.Add(replacement);
                var next = new WorkBotRoster { WorkId = previous.WorkId, Revision = Guid.NewGuid().ToString("N"), Bots = bots.ToArray() };
                Validate(next, previous.WorkId);
                if (replacement != null && replacement.Id != null && replacement.Member != "Codex")
                {
                    if (targets == null) throw new InvalidOperationException("缺少对话绑定验证器。");
                    targets.Check(current.WorkId,replacement);
                }
                else if (replacement != null && replacement.Id != null)
                {
                    if (checkThread == null) throw new InvalidOperationException("缺少绑定验证器。");
                    checkThread(current.WorkId,replacement.ThreadId);
                    CheckAvailable(Path.GetDirectoryName(folder),replacement.ThreadId,current.WorkId,member);
                }
                string temp = path + "." + next.Revision + ".tmp";
                try
                {
                    File.WriteAllText(temp, new JavaScriptSerializer().Serialize(next), new UTF8Encoding(false));
                    if (previous.Revision == null) File.Move(temp, path);
                    else File.Replace(temp, path, null);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
        }

        private static void CheckRevision(WorkBotRoster shown, WorkBotRoster live)
        {
            if (shown == null || shown.WorkId != live.WorkId || shown.Revision != live.Revision)
                throw new InvalidDataException("bot 清单已变化，请重新选择工作后核对收件人。");
        }

        public void VerifyAndLabel(WorkBotRoster displayed, GroupPost post)
        {
            var live = Read(post.WorkId);
            CheckRevision(displayed, live);
            foreach (var row in post.Deliveries)
            {
                var bot = live.Find(row.Key);
                if (row.BotId != null)
                {
                    if (bot == null || !bot.Joined || row.Member != bot.Member || row.Target != bot.Target)
                        throw new InvalidDataException("bot 已退出或换绑，请重新核对。");
                    if (bot.Member == "Codex") checkThread(post.WorkId,bot.ThreadId);
                    else if (targets != null) targets.Check(post.WorkId,bot);
                    else throw new InvalidOperationException("缺少对话绑定验证器。");
                    row.BotName = bot.Name;
                    row.BotRole = bot.Role;
                    continue;
                }
                if (bot == null || bot.LegacyAlias || !bot.Joined) continue;
                if (bot.BindingKey != WorkBotRoster.Fingerprint(post.WorkId, row.Member, row.Target))
                    throw new InvalidDataException(bot.Name + " 的绑定已变化，请在「管理 bot」重新确认。");
                row.BotName = bot.Name;
            }
        }
    }
}
