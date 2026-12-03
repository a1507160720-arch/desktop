using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal enum ApiProvider { Gpt, DeepSeek }

    internal sealed partial class ApiKeys
    {
        private readonly string directory;
        private readonly bool readEnvironment;

        internal static readonly ApiKeys Current = new ApiKeys(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DailyWorkDesk", "api-keys"), true);

        internal ApiKeys(string directory, bool readEnvironment)
        {
            this.directory = directory;
            this.readEnvironment = readEnvironment;
        }

        private string KeyFile(ApiProvider provider)
        {
            return Path.Combine(directory, (provider == ApiProvider.Gpt ? "openai" : "deepseek") + ".dat");
        }

        internal string Read(ApiProvider provider, out string source)
        {
            string stored = ProtectedLocalSecret.Read(KeyFile(provider));
            if (stored != null)
            {
                source = "工作台设置";
                return stored;
            }

            if (readEnvironment)
            {
                var names = provider == ApiProvider.Gpt ? new[] { "OPENAI_API_KEY" } :
                    new[] { "DEEPSEEK_API_KEY", "deepseek_api_key" };
                var scopes = new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine };
                var labels = new[] { "进程环境变量", "用户环境变量", "系统环境变量" };
                for (int i = 0; i < scopes.Length; ++i)
                    foreach (var name in names)
                    {
                        var key = Environment.GetEnvironmentVariable(name, scopes[i]);
                        if (String.IsNullOrWhiteSpace(key)) continue;
                        source = labels[i];
                        return key.Trim();
                    }
            }
            source = "未配置";
            return null;
        }

        internal string Read(ApiProvider provider)
        {
            string unused;
            return Read(provider, out unused);
        }

        private static string ValidateKey(string input)
        {
            string key = (input ?? "").Trim();
            if (!Regex.IsMatch(key, @"\A[A-Za-z0-9_-]{12,256}\z"))
                throw new InvalidDataException("请输入完整的 API Key。密钥中不能包含空格或换行。");
            return key;
        }

        internal void Save(ApiProvider provider, string input)
        {
            ProtectedLocalSecret.Save(KeyFile(provider), ValidateKey(input));
        }
    }

    internal static class GeminiDailyChromeCredential
    {
        private static string SecretPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DailyWorkDesk", "gemini-daily-chrome.dat"); }
        }

        internal static bool IsConfigured { get { return File.Exists(SecretPath); } }

        internal static void Save(string input)
        {
            var token = input.Trim();
            const string prefix = "PLAYWRIGHT_MCP_EXTENSION_TOKEN=";
            if (token.StartsWith(prefix, StringComparison.Ordinal))
                token = token.Substring(prefix.Length).Trim();
            if (!Regex.IsMatch(token, @"\A[A-Za-z0-9_+/=-]{12,256}\z"))
                throw new InvalidDataException("请粘贴 Manage clients 中的完整连接令牌。");
            ProtectedLocalSecret.Save(SecretPath, token);
        }

        internal static void Remove() { File.Delete(SecretPath); }
    }

    internal static class ProtectedLocalSecret
    {
        internal static string Read(string path, int maxBytes = 8192)
        {
            byte[] encrypted;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    if (stream.Length < 1 || stream.Length > maxBytes) throw new InvalidDataException("无法读取已保存的密钥。");
                    using (var buffer = new MemoryStream())
                    {
                        stream.CopyTo(buffer);
                        encrypted = buffer.ToArray();
                    }
                }
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }

            byte[] value;
            try { value = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser); }
            catch (CryptographicException) { throw new InvalidDataException("无法解密已保存的工作台密钥。"); }
            try { return Encoding.UTF8.GetString(value); }
            finally { Array.Clear(value, 0, value.Length); }
        }

        internal static void Save(string path, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            byte[] encrypted;
            try { encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser); }
            finally { Array.Clear(bytes, 0, bytes.Length); }

            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(staged, encrypted);
                if (File.Exists(path)) File.Replace(staged, path, null);
                else
                {
                    try { File.Move(staged, path); }
                    catch (IOException) { if (!File.Exists(path)) throw; File.Replace(staged, path, null); }
                }
            }
            finally { if (File.Exists(staged)) File.Delete(staged); }
        }
    }
}
