using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed class ModelSettings
    {
        internal const string UseCurrentGemini = "沿用网页设置";
        internal const int GeminiReconnectLimit = 4;
        internal const int GeminiDailyBackupRetries = 2;
        internal const int GeminiReconnectIntervalMinutes = 3;
        internal static readonly string[] GeminiChoices = { "4 Neon", "4 Hydrogen", "4 Carbon", "自动", UseCurrentGemini };
        internal static readonly string[] ThinkingChoices = { "中", "低", "高", "网页默认" };
        internal static readonly string[] GptChoices = { SidecarTransmissionReview.DefaultModel, "gpt-6.2-astra",
            "gpt-6.2-sol", "gpt-6.1-terra", "gpt-6-luna", "gpt-5.6-sol", "gpt-5.5", "gpt-5.4", "gpt-5.4-mini" };
        internal static readonly string[] DeepSeekChoices = { DeepSeekArtifactTitle.DefaultModel, "deepseek-v4-pro" };
        public string Gpt { get; set; }
        public string DeepSeek { get; set; }
        public string Gemini { get; set; }
        public string GeminiThinking { get; set; }
        public bool? GeminiAutoReconnect { get; set; }
        public bool? GeminiAutoReclaimProcessLock { get; set; }

        internal bool AutoReconnectGemini { get { return GeminiAutoReconnect != false; } }
        internal bool AutoReclaimGeminiProcessLock { get { return GeminiAutoReclaimProcessLock != false; } }

        private static string SettingsPath(string directory) { return Path.Combine(directory, "model-settings.json"); }

        internal static ModelSettings Read(string directory)
        {
            string path = SettingsPath(directory);
            ModelSettings settings;
            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(file, Encoding.UTF8))
                    settings = new JavaScriptSerializer().Deserialize<ModelSettings>(reader.ReadToEnd());
            }
            catch (FileNotFoundException) { settings = new ModelSettings(); }
            catch (DirectoryNotFoundException) { settings = new ModelSettings(); }
            if (settings == null) throw new InvalidDataException("工作台模型设置无效。");
            settings.Gpt = settings.Gpt ?? GptChoices[0];
            settings.DeepSeek = settings.DeepSeek ?? DeepSeekChoices[0];
            settings.GeminiThinking = settings.GeminiThinking ?? ThinkingChoices[0];
            settings.Validate();
            return settings;
        }

        private void Validate()
        {
            if (!GptChoices.Contains(Gpt) || !DeepSeekChoices.Contains(DeepSeek) ||
                (Gemini != null && !GeminiChoices.Contains(Gemini)) ||
                !ThinkingChoices.Contains(GeminiThinking))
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
            Validate();
            Directory.CreateDirectory(directory);
            string path = SettingsPath(directory);
            string stage = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(stage, new JavaScriptSerializer().Serialize(this), new UTF8Encoding(false));
                if (!File.Exists(path))
                {
                    try { File.Move(stage, path); return; }
                    catch (IOException) { if (!File.Exists(path)) throw; }
                }
                File.Replace(stage, path, null);
            }
            finally { if (File.Exists(stage)) File.Delete(stage); }
        }
    }
}
