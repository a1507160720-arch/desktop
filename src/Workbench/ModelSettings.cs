using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed class ModelSettings
    {
        internal const string UseCurrentGemini = "沿用网页设置";
        internal const int GeminiReconnectLimit = 4;
        internal const int GeminiDefaultAttachmentSettleSeconds = 5;
        internal const int GeminiMaxAttachmentSettleSeconds = 15;
        internal const int GeminiDailyBackupRetries = 2;
        internal const int GeminiReconnectIntervalMinutes = 3;
        internal const int GeminiMinReconnectIntervalMinutes = 2;
        internal static readonly string[] GeminiChoices = { "4 Neon", "4 Hydrogen", "4 Carbon", "自动", UseCurrentGemini };
        internal static readonly string[] ThinkingChoices = { "中", "低", "高", "网页默认" };
        internal static readonly string[] GptChoices = { SidecarTransmissionReview.DefaultModel, "gpt-6.2-astra",
            "gpt-6.2-sol", "gpt-6.1-terra", "gpt-6-luna", "gpt-5.6-sol", "gpt-5.5", "gpt-5.4", "gpt-5.4-mini" };
        internal static readonly string[] DeepSeekChoices = { DeepSeekArtifactTitle.DefaultModel, "deepseek-v4-pro" };
        internal static readonly string[] WorkBuddyModels = { "hy4flash", "hy4std", "hy4flash-free" };
        internal static readonly string[] WorkBuddyPermissions = { "fullAccess", "default" };
        public string WorkBuddyModel { get; set; }
        public string WorkBuddyPermission { get; set; }
        public string Gpt { get; set; }
        public string DeepSeek { get; set; }
        public string Gemini { get; set; }
        public string GeminiThinking { get; set; }
        public int? GroupUsageRefreshMinutes { get; set; }
        public bool? GroupReplyPopup { get; set; }
        public bool? GroupReplySound { get; set; }
        public int? GroupReplyIntervalMinutes { get; set; }
        internal GroupReplyAlertPolicy ReplyAlerts { get { return new GroupReplyAlertPolicy(this); } }
        internal int UsageMinutes { get { return GroupUsageRefreshMinutes ?? GroupUsagePolicy.DefaultMinutes; } }
        public bool? GeminiAutoReconnect { get; set; }
        public bool? DeepSeekAutoReconnect { get; set; }
        public int? DeepSeekRecoveryAttempts { get; set; }
        public int? DeepSeekRecoveryDelayMinutes { get; set; }
        internal bool AutoReconnectDeepSeek { get { return DeepSeekAutoReconnect != false; } }
        internal int DeepSeekRecoveryLimit { get { return DeepSeekRecoveryAttempts ?? GeminiReconnectLimit; } }
        internal int DeepSeekRecoveryInterval { get { return DeepSeekRecoveryDelayMinutes ?? GeminiReconnectIntervalMinutes; } }
        public bool? GeminiAutoReclaimProcessLock { get; set; }
        public bool? GeminiDefaultDailyChrome { get; set; }
        public int? GeminiRecoveryAttempts { get; set; }
        public bool? GeminiSendCurrentOnly { get; set; }
        public bool? GeminiReplaceDetachedTab { get; set; }
        internal bool ReplaceDetachedTab { get { return AutoReconnectGemini && GeminiReplaceDetachedTab != false; } }
        internal bool SendCurrentOnly { get { return GeminiSendCurrentOnly != false; } }
        public int? GeminiAttachmentSettleSeconds { get; set; }
        public int? GeminiRecoveryDelayMinutes { get; set; }
        public int? GroupUndoSeconds { get; set; }
        public bool? CodexAutoSteer { get; set; }
        public bool? CodexDelegationListening { get; set; }
        public bool? GeminiResearchDelegation { get; set; }
        public bool? WorkBuddyListening { get; set; }

        internal int AttachmentSettleSeconds { get { return GeminiAttachmentSettleSeconds ?? GeminiDefaultAttachmentSettleSeconds; } }

        internal bool AutoReconnectGemini { get { return GeminiAutoReconnect != false; } }
        internal bool AutoReclaimGeminiProcessLock { get { return GeminiAutoReclaimProcessLock != false; } }
        internal bool DefaultDailyGemini { get { return GeminiDefaultDailyChrome != false; } }
        internal int GeminiRecoveryLimit { get { return GeminiRecoveryAttempts ?? GeminiReconnectLimit; } }
        internal int GeminiRecoveryInterval { get { return GeminiRecoveryDelayMinutes ?? GeminiReconnectIntervalMinutes; } }
        internal bool AutoSteerCodex { get { return CodexAutoSteer != false; } }
        internal bool DefaultCodexDelegationListening { get { return CodexDelegationListening != false; } }
        internal bool DefaultGeminiResearchDelegation { get { return GeminiResearchDelegation != false; } }
        internal bool DefaultWorkBuddyListening { get { return WorkBuddyListening != false; } }

        private static string SettingsPath(string directory) { return Path.Combine(directory, "model-settings.json"); }

        internal static ModelSettings Read(string directory)
        {
            string path = SettingsPath(directory);
            ModelSettings settings;
            try
            {
                settings = RetrySharingViolation(() => {
                    using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(file, Encoding.UTF8))
                        return new JavaScriptSerializer().Deserialize<ModelSettings>(reader.ReadToEnd());
                });
            }
            catch (FileNotFoundException) { settings = new ModelSettings(); }
            catch (DirectoryNotFoundException) { settings = new ModelSettings(); }
            if (settings == null) throw new InvalidDataException("工作台模型设置无效。");
            settings.Gpt = settings.Gpt ?? GptChoices[0];
            settings.DeepSeek = settings.DeepSeek ?? DeepSeekChoices[0];
            settings.GeminiThinking = settings.GeminiThinking ?? ThinkingChoices[0];
            settings.WorkBuddyModel = settings.WorkBuddyModel ?? WorkBuddyModels[0];
            settings.WorkBuddyPermission = settings.WorkBuddyPermission ?? WorkBuddyPermissions[0];
            settings.GeminiDefaultDailyChrome = settings.DefaultDailyGemini;
            settings.Validate();
            return settings;
        }

        private void Validate()
        {
            if (!GptChoices.Contains(Gpt) || !DeepSeekChoices.Contains(DeepSeek) ||
                !GroupUsagePolicy.Intervals.Contains(UsageMinutes) ||
                (Gemini != null && !GeminiChoices.Contains(Gemini)) ||
                !ThinkingChoices.Contains(GeminiThinking) ||
                AttachmentSettleSeconds < 0 || AttachmentSettleSeconds > GeminiMaxAttachmentSettleSeconds ||
                GeminiRecoveryLimit < 1 || GeminiRecoveryLimit > 8 ||
                GeminiRecoveryInterval < GeminiMinReconnectIntervalMinutes || GeminiRecoveryInterval > 10 ||
                DeepSeekRecoveryLimit < 1 || DeepSeekRecoveryLimit > 8 ||
                DeepSeekRecoveryInterval < GeminiMinReconnectIntervalMinutes || DeepSeekRecoveryInterval > 10 ||
                (WorkBuddyModel != null && !WorkBuddyModels.Contains(WorkBuddyModel)) ||
                (WorkBuddyPermission != null && !WorkBuddyPermissions.Contains(WorkBuddyPermission)))
                throw new InvalidDataException("工作台模型设置包含无效选项。");
        }

        internal object GeminiSelection()
        {
            if (Gemini == null || Gemini == UseCurrentGemini) return null;
            return new { Model = Gemini,
                Thinking = Gemini == "4 Neon" && GeminiThinking != "网页默认" ? GeminiThinking : null };
        }

        internal void Save(string directory)
        {
            WithSettingsLock(directory, () => { SaveLocked(directory); return true; });
        }

        internal static ModelSettings Update(string directory, Action<ModelSettings> update)
        {
            return WithSettingsLock(directory, () => {
                var settings = Read(directory);
                update(settings);
                settings.SaveLocked(directory);
                return settings;
            });
        }

        private static T WithSettingsLock<T>(string directory, Func<T> operation)
        {
            var path = Path.GetFullPath(SettingsPath(directory)).ToUpperInvariant();
            string identity;
            using (var sha = SHA256.Create())
                identity = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(path))).Replace("-", "");
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.ModelSettings." + identity))
            {
                bool entered;
                try { entered = gate.WaitOne(TimeSpan.FromSeconds(4)); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered) throw new IOException("工作台模型设置正在保存，请稍后重试。");
                try { return operation(); }
                finally { gate.ReleaseMutex(); }
            }
        }

        internal static T RetrySharingViolation<T>(Func<T> operation)
        {
            for (int delay = 25; ; delay *= 2)
            {
                try { return operation(); }
                catch (IOException error)
                {
                    if (delay > 800 ||
                        (error.HResult != unchecked((int)0x80070020) && error.HResult != unchecked((int)0x80070021))) throw;
                    Thread.Sleep(delay);
                }
            }
        }

        private void SaveLocked(string directory)
        {
            Validate();
            Directory.CreateDirectory(directory);
            string path = SettingsPath(directory);
            string stage = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(stage, new JavaScriptSerializer().Serialize(this), new UTF8Encoding(false));
                RetrySharingViolation(() => {
                    if (File.Exists(path)) File.Replace(stage, path, null);
                    else File.Move(stage, path);
                    return true;
                });
            }
            finally { if (File.Exists(stage)) File.Delete(stage); }
        }
    }

    internal sealed class WorkBuddyOptions
    {
        internal const string FreeFlash = "hy4flash-free", PaidFlash = "hy4flash";
        private const string PaidRoute = "allow-paid-flash";
        internal readonly string Model, Permission;
        internal readonly bool PaidRouteAuthorized;
        internal WorkBuddyOptions(string model, string permission, bool allowPaid = false)
        {
            Model = model;
            Permission = permission;
            PaidRouteAuthorized = allowPaid && (model == FreeFlash || model == PaidFlash);
        }
        internal bool AutoPaid { get { return PaidRouteAuthorized && Model == PaidFlash; } }
        internal bool CanSwitch { get { return PaidRouteAuthorized && Model == FreeFlash; } }
        internal string ModelArguments(bool realTurn)
        {
            return "--model " + Model + (realTurn && CanSwitch ? " --fallback-model " + PaidFlash : "");
        }
        internal bool StillAuthorized(WorkBuddyOptions configured, WorkBuddyRuntimeSettings runtime)
        {
            return Permission == configured.Permission && (PaidRouteAuthorized ?
                runtime.AllowPaidFlashFallback && configured.Model == FreeFlash : Model == configured.Model);
        }
        internal string ReplyLabel(string observed)
        {
            return PaidRouteAuthorized && IsPaidFlash(observed) ? "Hy4 Flash（积分版）" : ModelLabel;
        }
        internal static bool IsPaidFlash(string model) { return model == PaidFlash || model == "hy4-flash"; }
        internal static WorkBuddyOptions Read(string directory)
        {
            var settings = ModelSettings.Read(directory);
            return new WorkBuddyOptions(settings.WorkBuddyModel, settings.WorkBuddyPermission);
        }
        internal string CliPermission { get { return Permission == "fullAccess" ? "bypassPermissions" : "default"; } }
        internal string ModelLabel { get { return Model == "hy4std" ? "Hy4" : Model == "hy4flash-free" ? "Hy4 Flash 免费版" : "Hy4 Flash"; } }
        internal string PermissionLabel { get { return Permission == "fullAccess" ? "允许完全访问" : "默认权限"; } }
        internal bool MatchesPermission(string observed) { return observed == Permission || observed == CliPermission; }
        internal bool MatchesModel(string observed)
        {
            return observed == Model || (CanSwitch && IsPaidFlash(observed)) || (Model == "hy4std" && observed == "hy4") ||
                (Model == "hy4flash" && observed == "hy4-flash") ||
                (Model == "hy4flash-free" && observed == "hy4-flash-free");
        }
        internal string Stamp { get { return " · " + Model + " · " + Permission + (PaidRouteAuthorized ? " · " + PaidRoute : ""); } }
        internal static WorkBuddyOptions From(string[] fields, string legacyPermission)
        {
            bool paid = fields.Length == 4 && fields[3] == PaidRoute;
            return (fields.Length == 3 || paid) && ModelSettings.WorkBuddyModels.Contains(fields[1]) &&
                ModelSettings.WorkBuddyPermissions.Contains(fields[2]) ?
                new WorkBuddyOptions(fields[1], fields[2], paid) : new WorkBuddyOptions("hy4std", legacyPermission);
        }
    }
}
