using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    // WorkBuddy delivery runtime contracts.
    // Rule: policy lives in interfaces and configuration, never inside a delivery loop.
    // Every implementation reports its own state so the settings UI and CLI can show a
    // white-box trace of what is actually in use.

    internal interface IWorkBuddyAuthProvider
    {
        string Name { get; }
        WorkBuddyAuthResult Resolve(WorkBuddyRuntimeSettings settings);
    }

    internal interface IWorkBuddyCliTransport
    {
        string Name { get; }
        void Prepare(System.Diagnostics.ProcessStartInfo start, WorkBuddyRuntimeSettings settings, string directory);
        void Inject(System.Diagnostics.ProcessStartInfo start, WorkBuddyAuthResult auth, WorkBuddyRuntimeSettings settings);
        IEnumerable<string> Variables(WorkBuddyRuntimeSettings settings);
    }

    internal interface IDeliveryFallback
    {
        string Name { get; }
        void Apply(RequestItem item, DispatchQueue queue, string reason);
    }

    // Desktop-offer policy: what to do with a ticket previously handed to a desktop agent.
    // No grace/expiry arithmetic is allowed in the delivery loop; it lives here.
    internal interface IDesktopOfferPolicy
    {
        string Name { get; }
        bool CanClaim { get; }
        void Apply(RequestItem item, DispatchQueue queue, string reason);
    }

    internal sealed class RetiredDesktopOfferPolicy : IDesktopOfferPolicy
    {
        internal const string SourceName = "Retired";
        private readonly IDeliveryFallback fallback;
        internal RetiredDesktopOfferPolicy(IDeliveryFallback fallback) { this.fallback = fallback; }
        public string Name { get { return SourceName; } }
        public bool CanClaim { get { return false; } }
        public void Apply(RequestItem item, DispatchQueue queue, string reason)
        {
            fallback.Apply(item, queue, reason);
        }
    }

    internal sealed class WorkBuddyAuthResult
    {
        internal bool Ready { get; set; }
        internal string Source { get; set; }
        internal string Variable { get; set; }
        internal string Token { get; set; }
        internal string Fingerprint { get; set; }
        internal string ExpiresAt { get; set; }
        internal string Detail { get; set; }

        internal static WorkBuddyAuthResult Unavailable(string source, string detail)
        {
            return new WorkBuddyAuthResult { Ready = false, Source = source, Detail = detail };
        }

        internal object Describe()
        {
            return new {
                Ready = Ready,
                Source = Source ?? "",
                Variable = Variable ?? "",
                Fingerprint = Fingerprint ?? "",
                ExpiresAt = ExpiresAt ?? "",
                Detail = Detail ?? ""
            };
        }
    }

    internal sealed class WorkBuddyRuntimeSettings
    {
        internal const string AuthLocalFile = "LocalAuthFile";
        internal const string AuthEnvironment = "Environment";
        internal const string AuthDisabled = "Disabled";
        internal const string FallbackBlock = "Block";
        internal const string FallbackWait = "Wait";
        internal const string TransportStandard = "Standard";
        internal static readonly string[] AuthSources = { AuthLocalFile, AuthEnvironment, AuthDisabled };
        internal static readonly string[] FallbackModes = { FallbackBlock, FallbackWait };
        internal static readonly string[] TransportModes = { TransportStandard };
        internal static readonly string DefaultAuthFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CodeBuddyExtension", "Data", "Public", "auth", "Tencent-Cloud.coding-copilot.info");

        public string AuthSource { get; set; }
        public string AuthFilePath { get; set; }
        public string AuthTokenVariable { get; set; }
        public string CliProfile { get; set; }
        public string FallbackMode { get; set; }
        public string TransportMode { get; set; }
        public int? ProbeValidMinutes { get; set; }
        public int? ProbeRetryMinutes { get; set; }
        public int? BusyReviewMinutes { get; set; }
        public int? QueueExpiryMinutes { get; set; }
        public int? QuotaReviewMinutes { get; set; }
        public bool AllowPaidFlashFallback { get; set; }
        public int? FallbackIdleSeconds { get; set; }
        internal int FallbackSeconds { get { return FallbackIdleSeconds ?? 60; } }
        internal int QueueMinutes { get { return QueueExpiryMinutes ?? WorkBuddyQueuePolicy.MaxQueueMinutes; } }
        internal int QuotaMinutes { get { return QuotaReviewMinutes ?? WorkBuddyQueuePolicy.DefaultQuotaMinutes; } }
        internal TimeSpan BusyReviewAge { get { return TimeSpan.FromMinutes(BusyReviewMinutes ?? 5); } }

        internal string EffectiveAuthFile { get { return String.IsNullOrWhiteSpace(AuthFilePath) ? DefaultAuthFile : AuthFilePath; } }
        internal string EffectiveTokenVariable { get { return String.IsNullOrWhiteSpace(AuthTokenVariable) ? "CODEBUDDY_AUTH_TOKEN" : AuthTokenVariable; } }
        internal string EffectiveProfile { get { return String.IsNullOrWhiteSpace(CliProfile) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".workbuddy") : CliProfile; } }
        internal string EffectiveFallback { get { return String.IsNullOrWhiteSpace(FallbackMode) ? FallbackBlock : FallbackMode; } }
        internal string EffectiveTransport { get { return String.IsNullOrWhiteSpace(TransportMode) ? TransportStandard : TransportMode; } }
        internal int ValidMinutes { get { return ProbeValidMinutes.HasValue ? Math.Max(1, Math.Min(60, ProbeValidMinutes.Value)) : 15; } }
        internal int RetryMinutes { get { return ProbeRetryMinutes.HasValue ? Math.Max(1, Math.Min(30, ProbeRetryMinutes.Value)) : 2; } }

        private static string SettingsPath(string directory) { return Path.Combine(directory, "workbuddy-runtime-settings.json"); }

        internal static WorkBuddyRuntimeSettings Read(string directory)
        {
            string path = SettingsPath(directory);
            WorkBuddyRuntimeSettings settings;
            try
            {
                settings = ModelSettings.RetrySharingViolation(() => {
                    using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(file, Encoding.UTF8))
                        return new JavaScriptSerializer().Deserialize<WorkBuddyRuntimeSettings>(reader.ReadToEnd());
                });
            }
            catch (FileNotFoundException) { settings = new WorkBuddyRuntimeSettings(); }
            catch (DirectoryNotFoundException) { settings = new WorkBuddyRuntimeSettings(); }
            if (settings == null) settings = new WorkBuddyRuntimeSettings();
            settings.Validate();
            return settings;
        }

        private void Validate()
        {
            if (AuthSource != null && !AuthSources.Contains(AuthSource))
                throw new InvalidDataException("WorkBuddy 凭据来源包含无效选项。");
            if (FallbackMode != null && !FallbackModes.Contains(FallbackMode))
                throw new InvalidDataException("WorkBuddy 兜底策略包含无效选项。");
            if (BusyReviewMinutes.HasValue && (BusyReviewMinutes.Value < 3 || BusyReviewMinutes.Value > 60))
                throw new InvalidDataException("WorkBuddy 忙闲核对阈值应为 3–60 分钟。");
            WorkBuddyQueuePolicy.Validate(QueueMinutes, QuotaMinutes);
            if (FallbackSeconds < 5 || FallbackSeconds > 300)
                throw new InvalidDataException("WorkBuddy 切换后无进展等待时间应为 5–300 秒。");
            if (TransportMode != null && !TransportModes.Contains(TransportMode))
                throw new InvalidDataException("WorkBuddy 传输实现包含无效选项。");
        }

        internal static WorkBuddyRuntimeSettings Update(string directory, Action<WorkBuddyRuntimeSettings> update)
        {
            string identity = BitConverter.ToString(SHA256.Create().ComputeHash(
                Encoding.UTF8.GetBytes(Path.GetFullPath(SettingsPath(directory)).ToUpperInvariant()))).Replace("-", "");
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.WorkBuddyRuntime." + identity))
            {
                bool entered;
                try { entered = gate.WaitOne(TimeSpan.FromSeconds(4)); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered) throw new IOException("WorkBuddy 接口设置正在保存，请稍后重试。");
                try
                {
                    var settings = Read(directory);
                    update(settings);
                    settings.Validate();
                    Directory.CreateDirectory(directory);
                    string path = SettingsPath(directory);
                    string stage = path + "." + Guid.NewGuid().ToString("N");
                    try
                    {
                        File.WriteAllText(stage, new JavaScriptSerializer().Serialize(settings), new UTF8Encoding(false));
                        ModelSettings.RetrySharingViolation(() => {
                            if (File.Exists(path)) File.Replace(stage, path, null);
                            else File.Move(stage, path);
                            return true;
                        });
                    }
                    finally { if (File.Exists(stage)) File.Delete(stage); }
                    return settings;
                }
                finally { gate.ReleaseMutex(); }
            }
        }

        internal object Describe()
        {
            return new {
                AuthSource = AuthSource ?? AuthLocalFile,
                AuthFilePath = EffectiveAuthFile,
                AuthTokenVariable = EffectiveTokenVariable,
                CliProfile = EffectiveProfile,
                FallbackMode = EffectiveFallback,
                TransportMode = EffectiveTransport,
                ProbeValidMinutes = ValidMinutes,
                ProbeRetryMinutes = RetryMinutes,
                QueueExpiryMinutes = QueueMinutes,
                QuotaReviewMinutes = QuotaMinutes,
                AllowPaidFlashFallback = AllowPaidFlashFallback,
                PaidFallbackModel = AllowPaidFlashFallback ? WorkBuddyOptions.PaidFlash : null,
                FallbackIdleSeconds = FallbackSeconds
            };
        }
    }

    internal sealed class LocalFileAuthProvider : IWorkBuddyAuthProvider
    {
        internal const string SourceName = "LocalAuthFile";
        public string Name { get { return SourceName; } }

        public WorkBuddyAuthResult Resolve(WorkBuddyRuntimeSettings settings)
        {
            string path = settings.EffectiveAuthFile;
            if (!File.Exists(path))
                return WorkBuddyAuthResult.Unavailable(SourceName, "本机登录态文件不存在：" + path);
            Dictionary<string, object> root;
            try
            {
                root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
            }
            catch (IOException error) { return WorkBuddyAuthResult.Unavailable(SourceName, "读取登录态失败：" + error.Message); }
            catch (UnauthorizedAccessException error) { return WorkBuddyAuthResult.Unavailable(SourceName, "读取登录态被拒绝：" + error.Message); }
            catch (ArgumentException error) { return WorkBuddyAuthResult.Unavailable(SourceName, "登录态文件不是有效 JSON：" + error.Message); }
            if (root == null) return WorkBuddyAuthResult.Unavailable(SourceName, "登录态文件为空。");
            var auth = root.ContainsKey("auth") ? root["auth"] as Dictionary<string, object> : null;
            string token = auth == null || !auth.ContainsKey("accessToken") ? null : auth["accessToken"] as string;
            if (String.IsNullOrWhiteSpace(token) || token.StartsWith("{", StringComparison.Ordinal))
                return WorkBuddyAuthResult.Unavailable(SourceName, "登录态中的 accessToken 缺失或已加密，无法交给独立 CLI。");
            object expires;
            string expiry = "";
            if (auth != null && auth.TryGetValue("expiresAt", out expires) && expires != null)
            {
                long millis;
                if (long.TryParse(expires.ToString(), out millis) && millis > 0)
                {
                    try
                    {
                        var when = DateTimeOffset.FromUnixTimeMilliseconds(millis).ToOffset(TimeSpan.FromHours(8));
                        expiry = when.ToString("yyyy-MM-dd HH:mm:ss zzz");
                        if (when <= DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)))
                            return WorkBuddyAuthResult.Unavailable(SourceName, "本机登录态已过期：" + expiry);
                    }
                    catch (ArgumentOutOfRangeException) { expiry = "无法解析"; }
                }
            }
            return new WorkBuddyAuthResult {
                Ready = true, Source = SourceName, Variable = settings.EffectiveTokenVariable, Token = token,
                Fingerprint = Fingerprint(token), ExpiresAt = expiry,
                Detail = "从本机登录态文件读取 accessToken，不写入工作台日志。"
            };
        }

        internal static string Fingerprint(string token)
        {
            if (String.IsNullOrEmpty(token)) return "";
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(token))).Replace("-", "").ToLowerInvariant().Substring(0, 16);
        }
    }

    internal sealed class EnvironmentAuthProvider : IWorkBuddyAuthProvider
    {
        internal const string SourceName = "Environment";
        public string Name { get { return SourceName; } }

        public WorkBuddyAuthResult Resolve(WorkBuddyRuntimeSettings settings)
        {
            string variable = settings.EffectiveTokenVariable;
            string token = Environment.GetEnvironmentVariable(variable);
            if (String.IsNullOrWhiteSpace(token))
                return WorkBuddyAuthResult.Unavailable(SourceName, "环境变量 " + variable + " 未设置。");
            return new WorkBuddyAuthResult {
                Ready = true, Source = SourceName, Variable = variable, Token = token,
                Fingerprint = LocalFileAuthProvider.Fingerprint(token), ExpiresAt = "",
                Detail = "从当前进程环境变量读取，值不写入工作台日志。"
            };
        }
    }

    internal sealed class DisabledAuthProvider : IWorkBuddyAuthProvider
    {
        internal const string SourceName = "Disabled";
        public string Name { get { return SourceName; } }
        public WorkBuddyAuthResult Resolve(WorkBuddyRuntimeSettings settings)
        {
            return WorkBuddyAuthResult.Unavailable(SourceName, "按设置停用凭据注入，回到旧行为。");
        }
    }

    internal sealed class StandardCliTransport : IWorkBuddyCliTransport
    {
        internal const string SourceName = "Standard";
        public string Name { get { return SourceName; } }

        // The delivery loop must not own an environment allowlist. This transport owns both
        // inherited variables and injected variables, and reports the same names to the UI.
        private static readonly string[] InheritedVariables = {
            "Path", "SystemRoot", "windir", "SystemDrive", "USERPROFILE", "APPDATA", "LOCALAPPDATA",
            "TEMP", "TMP", "HOMEDRIVE", "HOMEPATH", "USERNAME", "USERDOMAIN", "COMPUTERNAME",
            "OS", "COMSPEC", "PATHEXT", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
            "ProgramData", "PUBLIC", "LANG", "LC_ALL",
            "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
            "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE"
        };

        [DllImport("kernel32.dll", EntryPoint = "GetEnvironmentStringsW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetEnvironmentStringsW();

        [DllImport("kernel32.dll", EntryPoint = "FreeEnvironmentStringsW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FreeEnvironmentStringsW(IntPtr block);

        private sealed class EnvironmentEntry
        {
            internal string Name;
            internal string Value;
            internal EnvironmentEntry(string name, string value) { Name = name; Value = value; }
        }

        public IEnumerable<string> Variables(WorkBuddyRuntimeSettings settings)
        {
            // Report the inherited allowlist plus the exact variables Inject writes.
            return InheritedVariables.Concat(new[] { settings.EffectiveTokenVariable, "CODEBUDDY_CONFIG_DIR",
                "WORKBUDDY_CONFIG_DIR", "DISABLE_AUTOUPDATER", "CODEBUDDY_API_KEY_HELPER_DISABLED" })
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public void Prepare(System.Diagnostics.ProcessStartInfo start, WorkBuddyRuntimeSettings settings, string directory)
        {
            // ProcessStartInfo.EnvironmentVariables throws on Windows when the current process
            // has two environment names that differ only by case (for example HTTPS_PROXY and
            // https_proxy). Collapse those duplicates before touching the dictionary.
            List<string> normalized = NormalizeDuplicateEnvironmentVariables();
            if (normalized.Count > 0)
                WorkBuddyRuntime.Record(directory, "environment_normalized", String.Join(", ", normalized.ToArray()));
            start.EnvironmentVariables.Clear();
            foreach (string variable in InheritedVariables)
            {
                string value = Environment.GetEnvironmentVariable(variable);
                if (value != null) start.EnvironmentVariables[variable] = value;
            }
        }

        public void Inject(System.Diagnostics.ProcessStartInfo start, WorkBuddyAuthResult auth, WorkBuddyRuntimeSettings settings)
        {
            start.EnvironmentVariables["DISABLE_AUTOUPDATER"] = "1";
            start.EnvironmentVariables["CODEBUDDY_API_KEY_HELPER_DISABLED"] = "1";
            start.EnvironmentVariables["CODEBUDDY_CONFIG_DIR"] = settings.EffectiveProfile;
            start.EnvironmentVariables["WORKBUDDY_CONFIG_DIR"] = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".workbuddy");
            if (auth != null && auth.Ready && !String.IsNullOrWhiteSpace(auth.Variable))
                start.EnvironmentVariables[auth.Variable] = auth.Token;
        }

        private static List<string> NormalizeDuplicateEnvironmentVariables()
        {
            var fixedNames = new List<string>();
            var groups = new Dictionary<string, List<EnvironmentEntry>>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in ReadEnvironmentEntries())
            {
                List<EnvironmentEntry> group;
                if (!groups.TryGetValue(entry.Name, out group))
                {
                    group = new List<EnvironmentEntry>();
                    groups.Add(entry.Name, group);
                }
                group.Add(entry);
            }
            foreach (var pair in groups)
            {
                if (pair.Value.Count < 2) continue;
                string canonical = pair.Key.ToUpperInvariant();
                EnvironmentEntry chosen = pair.Value.FirstOrDefault(
                    entry => String.Equals(entry.Name, canonical, StringComparison.Ordinal)) ?? pair.Value[0];
                foreach (var entry in pair.Value) Environment.SetEnvironmentVariable(entry.Name, null);
                Environment.SetEnvironmentVariable(canonical, chosen.Value);
                fixedNames.Add(canonical);
            }
            return fixedNames;
        }

        private static List<EnvironmentEntry> ReadEnvironmentEntries()
        {
            var entries = new List<EnvironmentEntry>();
            IntPtr block = GetEnvironmentStringsW();
            if (block == IntPtr.Zero) return entries;
            try
            {
                IntPtr cursor = block;
                while (true)
                {
                    string text = Marshal.PtrToStringUni(cursor);
                    if (String.IsNullOrEmpty(text)) break;
                    int equals = text.IndexOf('=');
                    if (equals > 0)
                    {
                        string name = text.Substring(0, equals);
                        if (!name.StartsWith("=", StringComparison.Ordinal))
                            entries.Add(new EnvironmentEntry(name, text.Substring(equals + 1)));
                    }
                    cursor = IntPtr.Add(cursor, (text.Length + 1) * 2);
                }
            }
            finally { FreeEnvironmentStringsW(block); }
            return entries;
        }
    }

    internal sealed class BlockedDeliveryFallback : IDeliveryFallback
    {
        internal const string SourceName = "Block";
        public string Name { get { return SourceName; } }
        public void Apply(RequestItem item, DispatchQueue queue, string reason)
        {
            queue.AdvanceWorkBuddy(item, "受阻", "WorkBuddy CLI 不可用；Codex 已停用，不再转交。消息未送达。" +
                (String.IsNullOrWhiteSpace(reason) ? "" : " " + reason));
        }
    }

    internal sealed class WaitingDeliveryFallback : IDeliveryFallback
    {
        internal const string SourceName = "Wait";
        public string Name { get { return SourceName; } }
        public void Apply(RequestItem item, DispatchQueue queue, string reason)
        {
            string text = "等待 WorkBuddy CLI 恢复；Codex 已停用，不再转交。正文尚未投递。" +
                (String.IsNullOrWhiteSpace(reason) ? "" : " " + reason);
            if (item.Receipt != text) queue.AdvanceWorkBuddy(item, "待转交", text);
        }
    }

    internal static class WorkBuddyRuntime
    {
        // These are reserved by the base process environment; an auth variable must not
        // shadow any of them or the child CLI could fail to start.
        internal static readonly string[] ProtectedProcessVariables = {
            "Path", "SystemRoot", "windir", "SystemDrive", "USERPROFILE", "APPDATA", "LOCALAPPDATA",
            "TEMP", "TMP", "HOMEDRIVE", "HOMEPATH", "USERNAME", "USERDOMAIN", "COMPUTERNAME",
            "OS", "COMSPEC", "PATHEXT", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
            "ProgramData", "PUBLIC", "LANG", "LC_ALL"
        };

        internal static bool IsValidTokenVariable(string variable)
        {
            if (String.IsNullOrWhiteSpace(variable)) return false;
            foreach (char c in variable)
                if (Char.IsWhiteSpace(c) || c == '=' || c == '/' || c == '\\') return false;
            foreach (string reserved in ProtectedProcessVariables)
                if (String.Equals(reserved, variable, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        private static readonly StandardCliTransport transport = new StandardCliTransport();
        private static readonly BlockedDeliveryFallback blocked = new BlockedDeliveryFallback();
        private static readonly WaitingDeliveryFallback waiting = new WaitingDeliveryFallback();

        internal static IWorkBuddyAuthProvider AuthProvider(WorkBuddyRuntimeSettings settings)
        {
            switch (settings.AuthSource ?? WorkBuddyRuntimeSettings.AuthLocalFile)
            {
                case WorkBuddyRuntimeSettings.AuthEnvironment: return new EnvironmentAuthProvider();
                case WorkBuddyRuntimeSettings.AuthDisabled: return new DisabledAuthProvider();
                default: return new LocalFileAuthProvider();
            }
        }

        internal static IWorkBuddyCliTransport Transport(WorkBuddyRuntimeSettings settings)
        {
            switch (settings.EffectiveTransport)
            {
                default: return transport;
            }
        }

        internal static IDeliveryFallback Fallback(WorkBuddyRuntimeSettings settings)
        {
            return settings.EffectiveFallback == WorkBuddyRuntimeSettings.FallbackWait ? (IDeliveryFallback)waiting : blocked;
        }

        internal static IDesktopOfferPolicy DesktopOffer(WorkBuddyRuntimeSettings settings)
        {
            // Desktop handoff is retired: Codex is no longer an executor. The policy reports
            // CanClaim=false so no new desktop offer can be created from the delivery loop.
            return new RetiredDesktopOfferPolicy(Fallback(settings));
        }

        internal static object Describe(string directory)
        {
            var settings = WorkBuddyRuntimeSettings.Read(directory);
            var auth = AuthProvider(settings).Resolve(settings);
            var events = InterfaceEvents(directory);
            return new {
                Settings = settings.Describe(),
                AuthProvider = new { Name = AuthProvider(settings).Name, Result = auth.Describe() },
                CliTransport = new { Name = Transport(settings).Name, Variables = Transport(settings).Variables(settings).ToArray() },
                Fallback = new { Name = Fallback(settings).Name, Modes = WorkBuddyRuntimeSettings.FallbackModes },
                DesktopOffer = new { Name = DesktopOffer(settings).Name, CanClaim = DesktopOffer(settings).CanClaim },
                AuthSources = WorkBuddyRuntimeSettings.AuthSources,
                LastEvents = events
            };
        }

        internal static List<object> InterfaceEvents(string directory)
        {
            var result = new List<object>();
            string path = Path.Combine(directory, "workbuddy-interface-events.jsonl");
            if (!File.Exists(path)) return result;
            try
            {
                foreach (string line in File.ReadLines(path, Encoding.UTF8).Reverse().Take(12))
                {
                    if (String.IsNullOrWhiteSpace(line)) continue;
                    var row = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(line);
                    if (row != null) result.Add(row);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            return result;
        }

        internal static void Record(string directory, string action, string detail)
        {
            try
            {
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, "workbuddy-interface-events.jsonl");
                var row = new {
                    At = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
                    Action = action,
                    Detail = detail ?? ""
                };
                File.AppendAllText(path, new JavaScriptSerializer().Serialize(row) + "\n", new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
