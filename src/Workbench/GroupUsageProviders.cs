using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal sealed class GroupUsageProviders : IGroupUsageProviders
    {
        private readonly WorkStore store;
        private readonly Coordination coordination;
        private readonly SharedConversation conversation;

        internal GroupUsageProviders(WorkStore store, Coordination coordination, SharedConversation conversation)
        {
            this.store = store; this.coordination = coordination; this.conversation = conversation;
        }

        public UsageContext Context(string workId)
        {
            var settings = ModelSettings.Read(store.DirectoryPath);
            var gpt = store.IsDemo ? null : GptApiBalance.Current();
            try
            {
                var url = coordination.WebUrlFor(workId,"Gemini");
                bool daily = !coordination.RequiresManagedGeminiControl(workId) &&
                    (url == null ? settings.DefaultDailyGemini : conversation.PrefersDailyGemini(workId, url));
                return new UsageContext(settings.UsageMinutes, daily ? UsageBrowser.Daily : UsageBrowser.Dedicated, gpt);
            }
            catch (Exception)
            {
                // A damaged group binding must not choose an alternate Chrome account.
                return new UsageContext(settings.UsageMinutes, UsageBrowser.Unknown, gpt);
            }
        }

        public UsageReading Read(UsageProvider provider, UsageContext context)
        {
            if (store.IsDemo) return UsageReading.Missing("演示模式不查询账户。");
            var browser = context.Browser;
            switch (provider)
            {
                case UsageProvider.Gpt:
                    return GptApiBalance.Read(store, context.Gpt);
                case UsageProvider.Codex:
                    return CodexDirectDelivery.AccountUsage(coordination.Route(),Path.GetDirectoryName(store.DirectoryPath));
                case UsageProvider.DeepSeek:
                    return DeepSeekBalance.Read();
                case UsageProvider.Gemini:
                    if (browser != UsageBrowser.Daily && browser != UsageBrowser.Dedicated)
                        return UsageReading.Missing("无法核实当前工作的 Gemini 浏览器设置。");
                    return new ConversationWorker(store).ReadGeminiUsage(browser);
                default: throw new ArgumentOutOfRangeException("provider");
            }
        }

        internal static object Inspect(WorkStore store, string workId)
        {
            var coordination = new Coordination(store);
            var sources = new GroupUsageProviders(store,coordination,new SharedConversation(store,coordination,new DispatchQueue(store)));
            var service = new GroupUsageService(sources,!store.IsDemo);
            var context = sources.Context(workId);
            var reads = Enum.GetValues(typeof(UsageProvider)).Cast<UsageProvider>()
                .Select(p => new { Provider = p.ToString(), Read = service.Query(p,context,true) }).ToArray();
            return new { RefreshMinutes = context.Minutes, Browser = context.Browser.ToString(),
                Readings = reads.Select(item => new { item.Provider, item.Read.Result.Value, item.Read.Result.Detail,
                    item.Read.Result.Warning, CheckedUtc = item.Read.Result.CheckedUtc.ToString("o") }).ToArray() };
        }
    }

    internal sealed partial class CodexDirectDelivery
    {
        internal static UsageReading AccountUsage(CoordinationRoute route, string directory)
        {
            if (route == null || !File.Exists(route.CodexExe))
                return UsageReading.Missing("未找到已配置的本机 Codex。");
            return WithRoleClient(route,directory,client => {
                var result = client.Request("account/rateLimits/read",new {},GroupUsagePolicy.AccountTimeoutMs);
                return GroupUsageFormats.Codex(Field(result,"rateLimits"));
            });
        }
    }

    internal static class DeepSeekBalance
    {
        private const string Endpoint = "https://api.deepseek.com/user/balance";

        internal static UsageReading Read()
        {
            string source;
            var key = ApiKeys.Current.Read(ApiProvider.DeepSeek,out source);
            if (String.IsNullOrWhiteSpace(key))
                return UsageReading.Missing("请在工作台设置中配置 DeepSeek API 密钥。");
            if (!Regex.IsMatch(key.Trim(),@"\A[A-Za-z0-9_-]{12,256}\z"))
                return UsageReading.Missing("请检查 DeepSeek API 密钥格式。");
            using (var http = new HttpClient(new HttpClientHandler {
                AllowAutoRedirect = false, UseCookies = false, SslProtocols = SslProtocols.Tls12 }))
            using (var request = new HttpRequestMessage(HttpMethod.Get,Endpoint))
            {
                http.Timeout = TimeSpan.FromMilliseconds(GroupUsagePolicy.AccountTimeoutMs);
                http.MaxResponseContentBufferSize = GroupUsagePolicy.MaxBalanceBytes;
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",key.Trim());
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using (var response = http.SendAsync(request).GetAwaiter().GetResult())
                {
                    int code = (int)response.StatusCode;
                    if (code == 401 || code == 403) return UsageReading.Missing("DeepSeek 未接受密钥，请检查" + source + "。");
                    if (code == 429) return UsageReading.Missing("DeepSeek 余额查询过于频繁，请稍后刷新。");
                    if (code != 200) return UsageReading.Missing("DeepSeek 余额查询失败（HTTP " + code + "）。");
                    var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    return GroupUsageFormats.DeepSeek(GroupUsageFormats.Parse(json),source);
                }
            }
        }
    }

    internal sealed partial class ConversationWorker
    {
        internal UsageReading ReadGeminiUsage(UsageBrowser browser)
        {
            string config = BrowserConfig("Gemini"), profile = BrowserProfile("Gemini");
            if (String.IsNullOrWhiteSpace(profile) || !File.Exists(config))
                return UsageReading.Missing("未配置 Gemini 浏览器连接。");
            var python = Environment.GetEnvironmentVariable("DAILY_WORK_DESK_PYTHON") ?? "python.exe";
            var args = Quote(ExtractReaderModule(false)) + " --gemini-usage " + Quote(config) + " " +
                Quote(profile.TrimEnd(Path.DirectorySeparatorChar)) + " " + Quote(work.CommandExecutable) +
                (browser == UsageBrowser.Daily ? " daily" : " dedicated");
            using (var child = Process.Start(new ProcessStartInfo(python,args) {
                UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true,
                RedirectStandardOutput=true, RedirectStandardError=true, StandardOutputEncoding=Encoding.UTF8 }))
            {
                child.StandardInput.Close();
                child.ErrorDataReceived += delegate { };
                child.BeginErrorReadLine();
                var line = child.StandardOutput.ReadLineAsync();
                if (!child.WaitForExit(GroupUsagePolicy.BrowserTimeoutMs))
                {
                    if (!child.HasExited) child.Kill();
                    return UsageReading.Missing("Gemini 用量读取超时，请稍后刷新。");
                }
                if (child.ExitCode != 0 || String.IsNullOrEmpty(line.Result) || line.Result.Length > 4096)
                    return UsageReading.Missing("无法读取工作台 Gemini 连接。");
                return GroupUsageFormats.Gemini(GroupUsageFormats.Parse(line.Result),browser);
            }
        }
    }
}
