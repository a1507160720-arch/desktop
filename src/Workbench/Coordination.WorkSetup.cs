using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed class WorkSetupRecord
    {
        public string NotifiedAt { get; set; }
        public string NoticeState { get; set; }
        public Dictionary<string, string> Providers { get; set; }
        public Dictionary<string, string> Problems { get; set; }
        public Dictionary<string, string> Started { get; set; }

        public WorkSetupRecord()
        {
            Providers = new Dictionary<string, string>();
            Problems = new Dictionary<string, string>();
            Started = new Dictionary<string, string>();
        }
    }

    internal sealed partial class Coordination
    {
        private static readonly string[] SetupProviders = { "Codex", "Gemini", "DeepSeek", "WorkBuddy" };
        private string SetupFolder { get { return Path.Combine(work.DirectoryPath, "work-setup"); } }

        private string SetupPath(string id)
        {
            return Path.Combine(SetupFolder, id + ".json");
        }

        private WorkEvent SetupWork(string id)
        {
            var item = work.Read(WorkStore.Now.Date).Work.SingleOrDefault(row => row.WorkId == id);
            if (item == null) throw new InvalidDataException("找不到要配置的工作。");
            return item;
        }

        internal WorkEvent CreateNamedWork(string title, string project)
        {
            title = (title ?? "").Trim();
            if (title.Length == 0 || title.Length > 160 || title.Any(Char.IsControl))
                throw new InvalidDataException("请输入 1 至 160 字的工作名。");
            string id = "work-" + Guid.NewGuid().ToString("N");
            MarkWorkForSetup(id);
            work.ImportEvent(new WorkEvent {
                WorkId = id, EventId = id + "-created", RecordedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture),
                Title = title, Project = String.IsNullOrWhiteSpace(project) ? "未分类" : project,
                Status = "未开始", Source = "工作台 · 添加工作", Note = "已添加工作，准备配置专属对话。", Milestones = new List<string>()
            }, null);
            return SetupWork(id);
        }

        private void MarkWorkForSetup(string id)
        {
            string path = SetupPath(id);
            SaveReviewRecord(path, new WorkSetupRecord(), () => ReadReviewRecord<WorkSetupRecord>(path));
        }

        private void SaveSetup(string id, WorkSetupRecord record)
        {
            string path = SetupPath(id), staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(staged, new JavaScriptSerializer().Serialize(record), new UTF8Encoding(false));
                File.Replace(staged, path, null);
            }
            finally { if (File.Exists(staged)) File.Delete(staged); }
        }

        private string[] MissingSetups(WorkEvent item)
        {
            return WorkBindings.Describe(Route(), item).Contacts.Where(c => !c.Dedicated).Select(c => c.Agent).ToArray();
        }

        internal string WorkSetupStatus(string id)
        {
            var setup = ReadReviewRecord<WorkSetupRecord>(SetupPath(id));
            if (setup == null) return null;
            var missing = MissingSetups(SetupWork(id));
            if (missing.Length == 0) return null;
            return "对话已绑定 " + (SetupProviders.Length - missing.Length) + "/4 · 待配置 " + String.Join("、", missing) +
                (setup.Problems.Count == 0 ? "" : " · " + String.Join("；", setup.Problems.Where(x => missing.Contains(x.Key)).Select(x => x.Key + " " + x.Value))) +
                (setup.NoticeState == null ? "" : " · " + setup.NoticeState);
        }

        internal bool WorkSetupCanRetry(string id)
        {
            var setup = ReadReviewRecord<WorkSetupRecord>(SetupPath(id));
            DateTimeOffset sent;
            return setup != null && (setup.Problems.Count != 0 || setup.NoticeState != null ||
                !DateTimeOffset.TryParse(setup.NotifiedAt, out sent) || WorkStore.Now - sent >= TimeSpan.FromMinutes(10));
        }

        internal string WorkSetupRevision()
        {
            return Directory.Exists(SetupFolder) ? Directory.GetLastWriteTimeUtc(SetupFolder).Ticks.ToString(CultureInfo.InvariantCulture) : "";
        }

        internal string RequestWorkSetup(string id, bool retry = false)
        {
            return WithTicketLock(id, () => {
                var item = SetupWork(id);
                var setup = ReadReviewRecord<WorkSetupRecord>(SetupPath(id));
                if (setup == null || MissingSetups(item).Length == 0) return null;
                if (setup.NotifiedAt != null && (!retry || !WorkSetupCanRetry(id))) return WorkSetupStatus(id);
                var route = Route();
                setup.NoticeState = null;
                setup.NotifiedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture);
                if (route == null || !File.Exists(route.CodexExe))
                {
                    setup.NoticeState = "工作助手入口不可用";
                    SaveSetup(id, setup);
                    return WorkSetupStatus(id);
                }
                SaveSetup(id, setup);
                if (work.IsDemo) return WorkSetupStatus(id);
                string cmd = "& '" + work.CommandExecutable.Replace("'", "''") + "' --work-setup-read " + id;
                string notice = "任务 · 每日工作台专属对话配置\n动作 · 用户已授权为这个新工作自动创建并绑定 Codex、Gemini、DeepSeek 和 WorkBuddy 四个独立原对话。请按说明实际配置并逐个回填。\n打开事项 · " + cmd;
                try
                {
                    string receipt;
                    if (!GuideBoundCodex(route, Path.GetDirectoryName(work.DirectoryPath), notice, out receipt, followWorkId: ""))
                        setup.NoticeState = "工作助手通知待核对";
                }
                catch (IOException) { setup.NoticeState = "工作助手通知待核对"; }
                catch (System.ComponentModel.Win32Exception) { setup.NoticeState = "工作助手入口不可用"; }
                if (setup.NoticeState != null) SaveSetup(id, setup);
                return WorkSetupStatus(id);
            });
        }

        internal object ReadWorkSetup(string id)
        {
            var item = SetupWork(id);
            var setup = RequireSetup(id);
            string exe = "& '" + work.CommandExecutable.Replace("'", "''") + "'" + work.DemoArgument;
            return new {
                WorkId = id, item.Title, item.Project, Missing = MissingSetups(item), setup.Providers, setup.Problems,
                InitialText = "每日工作台独立对话 " + id + "。请回复「已就绪」。",
                Guidance = "本条是用户在创建工作时授权的独立对话配置。四方均须在原生应用中把专属对话重命名为本工作 Title，按原链接重新打开并回读实际标题。只处理 Missing 列出的接手方。先执行 " + exe +
                    " --work-setup-claim " + id + " <Codex|Gemini|DeepSeek|WorkBuddy>。根据返回的稳定 Anchor 核对当前账号已有历史并复用已经创建且可唯一认领的对话。Allowed=false 时不要再次新建；可核实已有原生对话时直接补登原编号。RecoveryReview=true 且能从原生历史核实确未创建时，用 work-setup-block 登记实际依据，再领取；证据不足时保留待核对。" +
                    " Codex 优先用桌面原生 create_thread 创建本机永久对话，标题用工作名，首条仅使用 InitialText 作可回查标记，保持空任务且不要求任何操作。 Gemini 沿用工作台设置的日常 Chrome 与 Coding Plan，用已登录的该模型新对话，DeepSeek 使用其已登录连接。WorkBuddy 在与新 Codex 对话相同的本机工作目录创建独立新对话，核对 Hy4 和当前权限，优先用原生入口或已授权的桌面操作。" +
                    " 网页或 WorkBuddy 必须有首条消息才产生原生编号时，发送一次且只发 InitialText，不附工作材料；必须读回原生消息、链接或会话编号。保存使用 " + exe +
                    " --work-setup-bind " + id + " <接手方> <原生对话链接或编号> <已回读的原生标题>。配置失败或送达未知使用 " + exe + " --work-setup-block " + id +
                    " <接手方> '<简短实际原因>'；再次执行前先按锚点核对已有对话，结果未知时不可另开或盲重发。先完成 Codex 才领取 WorkBuddy，网页服务可并行，涉及同一个浏览器窗口时串行。"
            };
        }

        private WorkSetupRecord RequireSetup(string id)
        {
            if (!Regex.IsMatch(id ?? "", @"\Awork-[a-f0-9]{32}\z"))
                throw new InvalidDataException("工作编号无效。");
            var setup = ReadReviewRecord<WorkSetupRecord>(SetupPath(id));
            if (setup == null) throw new InvalidDataException("该工作没有授权的自动对话配置记录。");
            return setup;
        }

        private static void ValidateSetupProvider(string provider)
        {
            if (!SetupProviders.Contains(provider)) throw new InvalidDataException("接手方无效。");
        }

        internal object ClaimWorkSetup(string id, string provider)
        {
            ValidateSetupProvider(provider);
            return WithTicketLock(id, () => {
                var setup = RequireSetup(id);
                var missing = MissingSetups(SetupWork(id));
                bool allowed = missing.Contains(provider) && (provider != "WorkBuddy" || !missing.Contains("Codex")) &&
                    (!setup.Providers.ContainsKey(provider) || setup.Providers[provider] == "受阻");
                if (allowed)
                {
                    setup.Providers[provider] = "配置中";
                    setup.Started[provider] = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture);
                    setup.Problems.Remove(provider);
                    SaveSetup(id, setup);
                }
                string status, stamp;
                setup.Providers.TryGetValue(provider, out status);
                DateTimeOffset started;
                bool recoveryReview = !allowed && missing.Contains(provider) && status == "配置中" &&
                    (!setup.Started.TryGetValue(provider, out stamp) || !DateTimeOffset.TryParse(stamp, out started) ||
                        WorkStore.Now - started >= TimeSpan.FromMinutes(10));
                return new { Allowed = allowed, Anchor = id, State = status, RecoveryReview = recoveryReview };
            });
        }

        internal void BlockWorkSetup(string id, string provider, string reason)
        {
            ValidateSetupProvider(provider);
            reason = (reason ?? "").Trim();
            if (reason.Length == 0 || reason.Length > 160 || reason.Any(Char.IsControl))
                throw new InvalidDataException("请提供简短的配置受阻原因。");
            WithTicketLock(id, () => {
                var state = RequireSetup(id);
                if (!MissingSetups(SetupWork(id)).Contains(provider)) return false;
                if (!state.Providers.ContainsKey(provider)) throw new InvalidDataException("请先领取这项对话配置。");
                state.Providers[provider] = "受阻";
                state.Problems[provider] = reason;
                SaveSetup(id, state);
                return true;
            });
        }

        internal void BindWorkSetup(string id, string provider, string nativeTarget, string observedTitle)
        {
            ValidateSetupProvider(provider);
            WithTicketLock(id, () => {
                var state = RequireSetup(id);
                var item = SetupWork(id);
                if (!String.Equals(observedTitle, item.Title, StringComparison.Ordinal))
                    throw new InvalidDataException("原生对话标题须与工作名一致，请重命名并回读标题。");
                if (!state.Providers.ContainsKey(provider)) throw new InvalidDataException("请先领取这项对话配置。");
                string value;
                if (provider == "Codex")
                {
                    const string prefix = "codex://threads/";
                    if (nativeTarget.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) nativeTarget = nativeTarget.Substring(prefix.Length);
                    Guid thread;
                    if (!Guid.TryParseExact(nativeTarget, "D", out thread) || thread == Guid.Empty)
                        throw new InvalidDataException("Codex 原生对话编号无效。");
                    value = thread.ToString("D");
                }
                else value = provider == "WorkBuddy" ? WorkBindings.NormalizeWorkBuddy(nativeTarget) :
                    WorkBindings.NormalizeWebUrl(provider, nativeTarget);
                if (value == null) throw new InvalidDataException("请提供实际创建的独立对话。");
                ChangeWorkBinding(id, (route, row) => {
                    string existing = provider == "Codex" ? row.CodexThreadId : provider == "Gemini" ? row.Gemini :
                        provider == "DeepSeek" ? row.DeepSeek : row.WorkBuddy;
                    if (existing != null && existing != value)
                        throw new InvalidDataException(provider + " 已绑定，自动配置不能覆盖原对话。");
                    if (provider == "Codex" && String.Equals(route.ThreadId, value, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("请绑定此工作的独立 Codex 对话。");
                    RequireUniqueContact(route, id, provider, value);
                    if (existing == value) return false;
                    switch (provider)
                    {
                        case "Codex": row.CodexThreadId = value; row.CodexThreadTitle = item.Title; break;
                        case "Gemini":
                            if (!work.IsDemo)
                                new SharedConversation(work, this, new DispatchQueue(work)).InitializeGeminiBrowserRoute(id, value);
                            row.Gemini = value;
                            break;
                        case "DeepSeek": row.DeepSeek = value; break;
                        case "WorkBuddy":
                            if (!work.IsDemo && !new WorkBuddyHistory(work).MatchesCodexFolder(id, value))
                                throw new InvalidDataException("未核实 WorkBuddy 原对话与该工作的专属 Codex 使用同一目录。");
                            row.WorkBuddy = value;
                            break;
                    }
                    return true;
                });
                state.Providers[provider] = "已绑定";
                state.Problems.Remove(provider);
                SaveSetup(id, state);
                return true;
            });
        }
    }
}
