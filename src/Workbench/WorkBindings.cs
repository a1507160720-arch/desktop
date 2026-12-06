using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DailyWorkDesk
{
    internal sealed class WorkContact
    {
        public string Agent { get; set; }
        public string Status { get; set; }
        public string Method { get; set; }
        public string Target { get; set; }
        public string Title { get; set; }
        public bool Dedicated { get; set; }
        public bool GeminiDaily { get; set; }
        public string LiveStatus { get; set; }
        public int? ExactMatches { get; set; }
        public bool? BrowserConnected { get; set; }
        public string BrowserProfilePath { get; set; }
        public string TabOperation { get; set; }
        public string LastObservedAt { get; set; }
        public string LastObservedState { get; set; }
    }

    internal sealed class WorkContactReport
    {
        public string WorkId { get; set; }
        public string Title { get; set; }
        public string Status { get; set; }
        public string PreferredWeb { get; set; }
        public bool HasSharedContext { get; set; }
        public bool DedicatedReady { get; set; }
        public List<WorkContact> Contacts { get; set; }
    }

    internal static class WorkBindings
    {
        internal static WorkContact Dot(bool live = false)
        {
            return new WorkContact { Agent = DispatchQueue.DotDestination, Status = "全局共用",
                Target = "codex://dots", Method = "Codex Dot 原生入口 · 工作台本机交接队列",
                LiveStatus = !live ? null : (HasNativeProtocol("codex") ? "本机原生入口已注册，Dot 房间未实时核验" :
                    "本机原生入口未核对，Dot 房间未实时核验") };
        }

        internal static bool HasNativeProtocol(string protocol)
        {
            using (var user = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + protocol))
            using (var merged = Registry.ClassesRoot.OpenSubKey(protocol))
                return (user != null && user.GetValue("URL Protocol") != null) ||
                    (merged != null && merged.GetValue("URL Protocol") != null);
        }

        internal static WorkContactReport Describe(CoordinationRoute route, WorkEvent work)
        {
            var config = BindingFor(route, work.WorkId);
            var contacts = new List<WorkContact> {
                CodexContact(route, config, work.WorkId),
                WebContact(route, config, work.WorkId, "Gemini"),
                WebContact(route, config, work.WorkId, "DeepSeek"),
                WorkBuddyContact(route, work.WorkId)
            };
            string preferred = null;
            try { preferred = Coordination.PartnerForActivity(Coordination.DesignUrlFor(route, work.WorkId)); }
            catch (InvalidDataException) { }
            return new WorkContactReport {
                WorkId = work.WorkId, Title = work.Title, Status = work.Status,
                PreferredWeb = preferred, HasSharedContext = config != null && !String.IsNullOrWhiteSpace(config.SharedContext),
                DedicatedReady = contacts[0].Dedicated && contacts.Skip(1).Any(contact => contact.Agent == preferred && contact.Dedicated),
                Contacts = contacts
            };
        }

        internal static WorkAssistantRoute BindingFor(CoordinationRoute route, string id)
        {
            WorkAssistantRoute binding;
            return route != null && route.WorkRoutes != null && id != null && route.WorkRoutes.TryGetValue(id, out binding)
                ? binding : null;
        }

        internal static CoordinationRoute CodexRouteFor(CoordinationRoute route, string id)
        {
            var binding = BindingFor(route, id);
            if (binding == null || (binding.CodexThreadId == null && binding.CodexThreadTitle == null)) return route;
            Guid thread;
            if (!Guid.TryParseExact(binding.CodexThreadId, "D", out thread) || String.IsNullOrWhiteSpace(binding.CodexThreadTitle))
                throw new InvalidDataException("该工作的 Codex 对话绑定无效，请修正后再发送。");
            return new CoordinationRoute { ThreadId = thread.ToString("D"), ThreadTitle = binding.CodexThreadTitle,
                CodexExe = route.CodexExe, WorkRoutes = route.WorkRoutes };
        }

        internal static string WebUrlFor(CoordinationRoute route, string id, string provider)
        {
            var binding = BindingFor(route, id);
            if (binding == null) return null;
            var target = NormalizeWebUrl(provider, provider == "Gemini" ? binding.Gemini : binding.DeepSeek);
            if (provider != "Gemini" || target == null) return target;
            return route.WorkRoutes.Any(pair => pair.Key != id && pair.Value != null &&
                String.Equals(TryGeminiIdentity(pair.Value.Gemini), target, StringComparison.OrdinalIgnoreCase)) ? null : target;
        }

        private static string TryGeminiIdentity(string input)
        {
            try { return NormalizeWebUrl("Gemini", input); }
            catch (InvalidDataException) { return null; }
        }

        internal static string NormalizeWebUrl(string provider, string value)
        {
            if (provider != "Gemini" && provider != "DeepSeek")
                throw new InvalidDataException("请选择 Gemini 或 DeepSeek。");
            if (String.IsNullOrWhiteSpace(value)) return null;
            Uri uri;
            var target = Uri.TryCreate(value, UriKind.Absolute, out uri) ? WebConversationTarget(provider, uri, false) : null;
            if (target == null) throw new InvalidDataException("设计对话须使用对应服务的已有对话链接。");
            return target;
        }

        internal static string WebSourceProvider(string value, out string target)
        {
            target = null;
            Uri uri;
            if (String.IsNullOrWhiteSpace(value) || value.Any(Char.IsControl) || !Uri.TryCreate(value, UriKind.Absolute, out uri))
                return null;
            var provider = uri.Host == "gemini.google.com" ? "Gemini" : uri.Host == "chat.deepseek.com" ? "DeepSeek" : null;
            if (provider != null) target = WebConversationTarget(provider, uri, true);
            return target == null ? null : provider;
        }

        private static string WebConversationTarget(string provider, Uri uri, bool source)
        {
            var host = provider == "Gemini" ? "gemini.google.com" : "chat.deepseek.com";
            var path = provider == "Gemini" ? @"\A/app/[a-z0-9]+/?\z" : @"\A/a/chat/s/[a-z0-9-]+/?\z";
            if (uri.Scheme != Uri.UriSchemeHttps || uri.Host != host || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                (!source && (uri.Query.Length != 0 || uri.Fragment.Length != 0)) ||
                !Regex.IsMatch(uri.AbsolutePath, path, RegexOptions.IgnoreCase))
                return null;
            return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        }

        private static WorkContact CodexContact(CoordinationRoute route, WorkAssistantRoute binding, string id)
        {
            var contact = new WorkContact { Agent = "Codex", Method = "本机 Codex 对话", Status = "未绑定" };
            if (route == null) return contact;
            bool explicitRoute = binding != null && (binding.CodexThreadId != null || binding.CodexThreadTitle != null);
            CoordinationRoute resolved;
            try { resolved = CodexRouteFor(route, id); }
            catch (InvalidDataException)
            {
                contact.Status = "配置无效";
                return contact;
            }
            contact.Title = resolved.ThreadTitle;
            contact.Target = "codex://threads/" + resolved.ThreadId;
            bool shared = explicitRoute && route.WorkRoutes.Any(item => item.Key != id && item.Value != null &&
                String.Equals(item.Value.CodexThreadId, resolved.ThreadId, StringComparison.OrdinalIgnoreCase));
            bool executable = File.Exists(route.CodexExe);
            contact.Dedicated = executable && explicitRoute && !shared;
            contact.Status = !executable ? "本机入口不可用" : shared ? "与其他工作共用" : explicitRoute ? "已配置" : "默认联络";
            return contact;
        }

        internal static string NormalizeWorkBuddy(string value)
        {
            string id = WorkBuddyId(value);
            return id == null ? null : "workbuddy://chat/" + id;
        }

        internal static string WorkBuddyId(string value)
        {
            const string prefix = "workbuddy://chat/";
            if (String.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim();
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                value = value.Substring(prefix.Length);
            if (!Regex.IsMatch(value, @"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}\z"))
                throw new InvalidDataException("请输入有效的 WorkBuddy 原对话链接或会话编号。");
            return value;
        }

        internal static WorkContact WorkBuddyContact(CoordinationRoute route, string id)
        {
            var binding = BindingFor(route, id);
            var contact = new WorkContact { Agent = "WorkBuddy", Method = "本机 WorkBuddy 原对话", Status = "未绑定" };
            if (binding == null || String.IsNullOrWhiteSpace(binding.WorkBuddy)) return contact;
            try { contact.Target = NormalizeWorkBuddy(binding.WorkBuddy); }
            catch (InvalidDataException) { contact.Status = "配置无效"; return contact; }
            bool shared = route.WorkRoutes.Any(item => item.Key != id && item.Value != null &&
                String.Equals(item.Value.WorkBuddy, contact.Target, StringComparison.OrdinalIgnoreCase));
            contact.Dedicated = !shared;
            contact.Status = shared ? "与其他工作共用" : "已配置";
            return contact;
        }

        private static WorkContact WebContact(CoordinationRoute route, WorkAssistantRoute binding, string id, string provider)
        {
            var contact = new WorkContact { Agent = provider, Method = "已登录网页原对话，由本机 Codex 投递", Status = "未绑定" };
            if (binding == null || String.IsNullOrWhiteSpace(provider == "Gemini" ? binding.Gemini : binding.DeepSeek)) return contact;
            try
            {
                contact.Target = NormalizeWebUrl(provider, provider == "Gemini" ? binding.Gemini : binding.DeepSeek);
                contact.Status = contact.Target == null ? "配置无效" : "已配置";
            }
            catch (InvalidDataException) { contact.Status = "配置无效"; }
            if (contact.Target != null)
            {
                bool shared = route.WorkRoutes.Any(item => item.Key != id && item.Value != null &&
                    String.Equals(contact.Target.TrimEnd('/'), (provider == "Gemini" ?
                        TryGeminiIdentity(item.Value.Gemini) : (item.Value.DeepSeek ?? "").Trim().TrimEnd('/')),
                        StringComparison.OrdinalIgnoreCase));
                contact.Dedicated = !shared;
                if (shared) contact.Status = "与其他工作共用";
            }
            return contact;
        }
    }
}
