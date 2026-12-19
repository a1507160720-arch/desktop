using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    // A key establishes a project, never an amount. Only an account-matched billing
    // page may supply the USD balance. This read path cannot mark a key exhausted.
    internal static class GptApiBalance
    {
        internal const string BillingUrl = "https://platform.openai.com/settings/organization/billing/overview";
        private const string ModelsUrl = "https://api.openai.com/v1/models";

        internal static ApiKeys.GptProfileInfo Current()
        {
            try
            {
                return ApiKeys.Current.GptProfiles(DateTimeOffset.UtcNow).FirstOrDefault(x => x.Active);
            }
            catch (Exception) { return null; } // A damaged key store must not break other account readings.
        }

        internal static UsageReading Inspect(WorkStore store, string id)
        {
            if (store.IsDemo) return UsageReading.Missing("演示模式不查询账户。");
            try
            {
                var profile = id == null ? Current() :
                    ApiKeys.Current.GptProfiles(DateTimeOffset.UtcNow).SingleOrDefault(x => x.Id == id);
                return Read(store, profile);
            }
            catch (Exception) { return UsageReading.Missing("请核对 GPT 密钥配置和本机连接。"); }
        }

        private static string Identity(HttpResponseMessage response, string header, string prefix)
        {
            System.Collections.Generic.IEnumerable<string> values;
            if (!response.Headers.TryGetValues(header, out values)) return null;
            var id = values.SingleOrDefault();
            if (id == null || !Regex.IsMatch(id, @"\A" + prefix + @"[A-Za-z0-9_-]{8,128}\z")) return null;
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(id))).Replace("-", "").ToLowerInvariant();
        }

        internal static UsageReading Read(WorkStore store, ApiKeys.GptProfileInfo profile)
        {
            if (store.IsDemo) return UsageReading.Missing("演示模式不查询账户。");
            if (profile == null) return UsageReading.Missing("未找到可用的 GPT 密钥，请在设置 → API Key 核对。");
            if (profile.Expired) return new UsageReading("已到期", "该密钥已过工作台设置的到期时间。", true);
            if (!profile.HasKey) return UsageReading.Missing("请在设置 → API Key 核对 GPT 密钥。");
            var key = ApiKeys.Current.ReadBalanceKey(profile);
            if (key == null) return UsageReading.Missing("密钥已更换，请重新刷新。");
            if (!Regex.IsMatch(key, @"\Ask-[A-Za-z0-9_-]{9,253}\z") || key.StartsWith("sk-admin-", StringComparison.Ordinal))
                return UsageReading.Missing("请使用 OpenAI 的普通项目密钥。");
            string project, org;
            using (var http = new HttpClient(new HttpClientHandler {
                AllowAutoRedirect = false, UseCookies = false, SslProtocols = SslProtocols.Tls12 }))
            using (var request = new HttpRequestMessage(HttpMethod.Get, ModelsUrl))
            {
                http.Timeout = TimeSpan.FromMilliseconds(GroupUsagePolicy.AccountTimeoutMs);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using (var response = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
                {
                    int code = (int)response.StatusCode;
                    if (code == 401) return new UsageReading("验证失败", "OpenAI 未接受这把密钥（401），请在设置 → API Key 核对。", true);
                    if (code == 403) return new UsageReading("无权限", "无法读取密钥所属项目（403），请核对密钥的模型列表读取权限。", true);
                    if (code == 429) return UsageReading.Missing("OpenAI 暂时限制查询（429），请稍后刷新。");
                    if (code != 200) return UsageReading.Missing("无法核对 OpenAI 项目（HTTP " + code + "）。");
                    project = Identity(response, "openai-project", "proj[_-]");
                    org = Identity(response, "openai-organization", "(?:org-?|user-)");
                }
            }
            if (project == null && org == null) return UsageReading.Missing("OpenAI 未返回可核对的项目或组织标识。");
            var reading = new ConversationWorker(store).ReadGptBilling(project, org);
            var latest = ApiKeys.Current.GptProfiles(DateTimeOffset.UtcNow).FirstOrDefault(x => x.Id == profile.Id);
            if (latest == null || latest.BalanceScope != profile.BalanceScope)
                return UsageReading.Missing("密钥或使用状态已变化，请刷新余额。");
            if (profile.QuotaExhausted)
                return reading.WithWarning("这把密钥此前报过额度耗尽，工作台仍暂停使用。");
            return reading;
        }
    }

    internal sealed partial class ConversationWorker
    {
        internal UsageReading ReadGptBilling(string project, string org)
        {
            var config = BrowserConfig("Gemini"); // Reuse the installed daily Chrome transport only.
            if (!File.Exists(config)) return UsageReading.Missing("未配置日常 Chrome 连接。");
            var python = Environment.GetEnvironmentVariable("DAILY_WORK_DESK_PYTHON") ?? "python.exe";
            var args = Quote(ExtractReaderModule(false)) + " --gpt-balance " + Quote(config);
            var info = new ProcessStartInfo(python, args) {
                UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true,
                RedirectStandardOutput=true, RedirectStandardError=true, StandardOutputEncoding=Encoding.UTF8 };
            info.EnvironmentVariables.Remove("OPENAI_API_KEY");
            info.EnvironmentVariables.Remove("OPENAI_WORKDESK_API_KEY");
            using (var child = Process.Start(info))
            {
                child.ErrorDataReceived += delegate { };
                child.BeginErrorReadLine();
                var line = child.StandardOutput.ReadLineAsync();
                child.StandardInput.WriteLine(new JavaScriptSerializer().Serialize(new { project, org }));
                child.StandardInput.Close();
                if (!child.WaitForExit(GroupUsagePolicy.BillingTimeoutMs))
                {
                    if (!child.HasExited) child.Kill();
                    return UsageReading.Missing("读取 OpenAI 账单超时，请稍后刷新。");
                }
                if (child.ExitCode != 0 || String.IsNullOrEmpty(line.Result) || line.Result.Length > 4096)
                    return UsageReading.Missing("无法读取 OpenAI 官方账单。");
                return GroupUsageFormats.Gpt(GroupUsageFormats.Parse(line.Result));
            }
        }
    }
}
