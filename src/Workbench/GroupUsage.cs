using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace DailyWorkDesk
{
    internal enum UsageProvider { Codex, Gemini, DeepSeek, Gpt }
    internal enum UsageBrowser { None, Daily, Dedicated, Unknown }

    // The setting controls automatic reads. Zero means that only an explicit refresh may read an account.
    internal static class GroupUsagePolicy
    {
        internal static readonly int[] Intervals = { 0, 5, 15, 30, 60 };
        internal const int DefaultMinutes = 15;
        internal const int AccountTimeoutMs = 15000;
        internal const int BrowserTimeoutMs = 38000;
        // Billing requires both the project list and the billing overview in one browser document.
        internal const int BillingTimeoutMs = BrowserTimeoutMs + AccountTimeoutMs;
        internal const int MaxBalanceBytes = 32768;
        internal static readonly TimeSpan AfterReset = TimeSpan.FromSeconds(5);
        internal static readonly TimeSpan BusyRefresh = TimeSpan.FromSeconds(12);
        internal static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(2);
        internal static readonly TimeSpan KeyStatusInterval = TimeSpan.FromSeconds(5);
    }

    internal sealed class UsageContext
    {
        internal readonly int Minutes;
        internal readonly UsageBrowser Browser;
        internal readonly ApiKeys.GptProfileInfo Gpt;
        internal UsageContext(int minutes, UsageBrowser browser, ApiKeys.GptProfileInfo gpt = null)
        {
            Minutes = minutes; Browser = browser; Gpt = gpt;
        }
        internal string Scope(UsageProvider provider)
        {
            if (provider == UsageProvider.Gpt) return "Gpt/" + (Gpt == null ? "none" : Gpt.BalanceScope);
            return provider == UsageProvider.Gemini ? "Gemini/" + Browser : provider.ToString();
        }
    }

    // Only display-safe values reach WPF. An absent reading must never look like a zero balance.
    internal sealed class UsageReading
    {
        internal readonly string Value, Detail;
        internal readonly bool Warning;
        internal readonly bool ManualOnly, Busy;
        internal readonly DateTime CheckedUtc;
        internal readonly DateTime? ResetUtc;

        internal UsageReading(string value, string detail, bool warning = false, DateTime? resetUtc = null,
            bool manualOnly = false, bool busy = false)
        {
            Value = value; Detail = detail; Warning = warning; ManualOnly = manualOnly; Busy = busy;
            CheckedUtc = DateTime.UtcNow;
            ResetUtc = resetUtc;
        }

        internal static UsageReading Missing(string reason)
        {
            return new UsageReading("—", reason, true);
        }

        internal UsageReading WithWarning(string warning)
        {
            return new UsageReading(Value, warning + "\n" + Detail, true, ResetUtc, ManualOnly, Busy);
        }

        internal DateTime RefreshAt(int minutes)
        {
            if (minutes == 0 || ManualOnly) return DateTime.MaxValue;
            if (Busy) return CheckedUtc + GroupUsagePolicy.BusyRefresh;
            var normal = CheckedUtc.AddMinutes(minutes);
            if (ResetUtc.HasValue && ResetUtc.Value > CheckedUtc && ResetUtc.Value < normal)
                return ResetUtc.Value + GroupUsagePolicy.AfterReset;
            return normal;
        }
    }

    internal interface IGroupUsageProviders
    {
        UsageContext Context(string workId);
        UsageReading Read(UsageProvider provider, UsageContext context);
    }

    // One in-memory slot per account source, shared by all open and rebuilt group views.
    // No message, binding, key or browser session handle is kept in the cache.
    internal sealed class GroupUsageService
    {
        private readonly IGroupUsageProviders sources;
        private readonly bool enabled;
        private readonly Dictionary<string,Task<UsageReading>> slots = new Dictionary<string,Task<UsageReading>>();
        internal event Action SettingsChanged;
        internal GroupUsageService(IGroupUsageProviders sources, bool enabled)
        {
            this.sources = sources; this.enabled = enabled;
        }

        internal Task<UsageContext> Resolve(string workId)
        {
            if (!enabled || String.IsNullOrEmpty(workId)) return Task.FromResult(new UsageContext(0, UsageBrowser.None));
            return Task.Run(() => sources.Context(workId));
        }

        internal void Invalidate(UsageProvider provider)
        {
            lock (slots)
            {
                string name = provider.ToString();
                foreach (var key in new List<string>(slots.Keys))
                    if (key == name || key.StartsWith(name + "/", StringComparison.Ordinal)) slots.Remove(key);
            }
        }

        internal void ReloadSettings()
        {
            var notify = SettingsChanged;
            if (notify != null) notify();
        }

        internal Task<UsageReading> Query(UsageProvider provider, UsageContext context, bool force)
        {
            if (!enabled || context.Browser == UsageBrowser.None)
                return Task.FromResult(UsageReading.Missing("请在正式工作台选择群聊后查看。"));
            var key = context.Scope(provider);
            lock (slots)
            {
                Task<UsageReading> existing;
                if (slots.TryGetValue(key, out existing) && !existing.IsCompleted) return existing;
                if (!force)
                {
                    if (existing != null && existing.Status == TaskStatus.RanToCompletion &&
                        existing.Result.RefreshAt(context.Minutes) > DateTime.UtcNow &&
                        (context.Minutes != 0 || !existing.Result.ResetUtc.HasValue || existing.Result.ResetUtc.Value > DateTime.UtcNow))
                        return existing;
                    if (context.Minutes == 0)
                        return Task.FromResult(new UsageReading("—", "自动刷新已关闭，点击右侧按钮读取额度。"));
                }
                var pending = Task.Run(() => {
                    // Transport exceptions can contain URLs or authentication details. Do not render or log them.
                    try { return sources.Read(provider,context); }
                    catch (Exception) { return UsageReading.Missing("暂时无法读取，请检查本机连接后刷新。"); }
                });
                slots[key] = pending;
                return pending;
            }
        }
    }
}
