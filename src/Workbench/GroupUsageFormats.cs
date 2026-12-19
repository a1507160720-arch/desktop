using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal static class GroupUsageFormats
    {
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly DateTime Epoch = new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc);

        internal static object Parse(string json)
        {
            return new JavaScriptSerializer { MaxJsonLength=GroupUsagePolicy.MaxBalanceBytes, RecursionLimit=10 }
                .DeserializeObject(json);
        }

        private static object Get(object value, string name)
        {
            var map = value as IDictionary<string,object>;
            object field;
            return map != null && map.TryGetValue(name,out field) ? field : null;
        }

        private static decimal? Number(object value)
        {
            if (value is int || value is long || value is double || value is decimal)
                return Convert.ToDecimal(value,Invariant);
            return null;
        }

        private static bool TryUsd(object value, out decimal amount)
        {
            amount = 0;
            var text = value as string;
            return text != null && System.Text.RegularExpressions.Regex.IsMatch(text, @"\A-?[0-9]{1,12}(?:\.[0-9]{1,8})?\z") &&
                Decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, Invariant, out amount);
        }

        internal static UsageReading Gpt(object raw)
        {
            switch (Get(raw, "status") as string)
            {
                case "ok":
                    decimal amount, expiring;
                    if (!Object.Equals(Get(raw, "matched"), true) || !TryUsd(Get(raw, "usd"), out amount))
                        break;
                    DateTime expiry;
                    string detail = "OpenAI 组织共享余额（美元）";
                    if (TryUsd(Get(raw, "expiringUsd"), out expiring) && expiring > 0 &&
                        DateTime.TryParseExact(Get(raw, "expires") as string, "yyyy-MM-dd", Invariant, DateTimeStyles.None, out expiry))
                        detail += " · $" + expiring.ToString("0.00######", Invariant) + " 将于 " +
                            expiry.ToString("yyyy-MM-dd", Invariant) + " 到期";
                    return new UsageReading((amount < 0 ? "-$" : "$") + Math.Abs(amount).ToString("0.00######", Invariant),
                        detail + "\n同一组织的密钥共用这笔余额，单独设置的密钥支出上限另计。", amount <= 0);
                case "login":
                    return new UsageReading("待登录", "请在日常 Chrome 登录 OpenAI 官方账单，再点刷新余额。", true, manualOnly:true);
                case "mismatch":
                    return new UsageReading("核对组织", "未匹配密钥所属项目或组织。请在官方账单切换到正确的组织后刷新。", true, manualOnly:true);
                case "permission":
                    return new UsageReading("无权限", "当前账号无法查看此组织的账单，请用有账单权限的账号登录。", true, manualOnly:true);
                case "connect":
                    return new UsageReading("待连接", "请打开日常 Chrome 并核对工作台的浏览器连接，再刷新余额。", true);
                case "busy":
                    return new UsageReading("稍后刷新", "账单页正在连接，请稍后刷新。", true);
            }
            return UsageReading.Missing("未能核实官方账单中的美元余额。请打开官方账单核对后刷新。");
        }

        private static decimal? Percent(object raw)
        {
            var n = Number(raw);
            return n >= 0 && n <= 100 ? n : null;
        }

        private static string PercentText(decimal n)
        {
            if (n > 0 && n < 1) return "<1%";
            if (n > 99 && n < 100) return ">99%";
            return n.ToString("0.#",Invariant) + "%";
        }

        private static DateTime? Reset(object raw)
        {
            var n = Number(raw);
            if (!n.HasValue || n <= 0 || n > 4102444800m) return null;
            var utc = Epoch.AddSeconds((double)n.Value);
            return utc > DateTime.UtcNow ? (DateTime?)utc : null;
        }

        private static string ResetText(DateTime? reset)
        {
            if (!reset.HasValue) return "";
            var local = reset.Value.ToLocalTime();
            return "  ·  " + local.ToString(local.Date == DateTime.Today ? "HH:mm" : "M月d日 HH:mm",Invariant) + " 重置";
        }

        private static string Duration(decimal? duration)
        {
            if (!duration.HasValue || duration <= 0 || duration > 525600) return "当前窗口";
            if (Math.Abs(duration.Value-300) <= 1) return "5 小时";
            if (Math.Abs(duration.Value-10080) <= 1) return "7 天";
            if (duration % 1440 == 0) return (duration.Value/1440).ToString("0",Invariant)+" 天";
            if (duration % 60 == 0) return (duration.Value/60).ToString("0",Invariant)+" 小时";
            return duration.Value.ToString("0",Invariant)+" 分钟";
        }

        internal static UsageReading Codex(object limits)
        {
            var lines = new List<string>();
            decimal? least = null;
            DateTime? firstReset = null;
            foreach (string key in new[] { "primary", "secondary" })
            {
                var window = Get(limits,key);
                if (window == null) continue;
                var used = Percent(Get(window,"usedPercent"));
                if (!used.HasValue) return UsageReading.Missing("Codex 返回的用量格式无法识别。");
                var remaining = 100 - used.Value;
                var reset = Reset(Get(window,"resetsAt"));
                lines.Add(Duration(Number(Get(window,"windowDurationMins"))) + "剩余 " + PercentText(remaining)
                    + "，已用 " + PercentText(used.Value) + ResetText(reset));
                if (!least.HasValue || remaining < least) least = remaining;
                if (reset.HasValue && (!firstReset.HasValue || reset < firstReset)) firstReset = reset;
            }
            if (!least.HasValue)
            {
                least = Percent(Get(Get(limits,"individualLimit"), "remainingPercent"));
                if (!least.HasValue) return UsageReading.Missing("未读到 Codex 额度。请检查本机 Codex 登录状态和套餐。");
                lines.Add("个人额度剩余 " + PercentText(least.Value));
            }
            if (lines.Count > 1) lines.Add("栏内显示各窗口中较少的剩余额度。");
            return new UsageReading(PercentText(least.Value), "本机 Codex 账户\n" + String.Join("\n",lines),
                least <= 10, firstReset);
        }

        internal static UsageReading Gemini(object value, UsageBrowser browser)
        {
            var source = browser == UsageBrowser.Daily ? "日常 Chrome" : "专用 Chrome";
            var status = Get(value,"status") as string;
            var used = Percent(Get(value,"used"));
            if (status != "ok" || !used.HasValue)
            {
                if (status == "busy") return new UsageReading("—","Gemini 用量正在读取，请稍后刷新。",true,busy:true);
                if (status == "connect") return UsageReading.Missing("未连接" + source + "，请检查浏览器及工作台后台。");
                if (status == "redirect") return new UsageReading("—","请在" + source +
                    "确认 Gemini 登录状态及用量页，再手动刷新。",true,manualOnly:true);
                return UsageReading.Missing(source + "未返回可识别的 Gemini 当前用量。");
            }
            var reset = Reset(Get(value,"reset"));
            if (reset > DateTime.UtcNow.AddMinutes(301)) reset = null;
            var week = Percent(Get(value,"weekly"));
            var detail = "Gemini 用量限额  ·  " + source + "\n5 小时已用 " + PercentText(used.Value) + ResetText(reset);
            if (week.HasValue) detail += "\n每周已用 " + PercentText(week.Value);
            return new UsageReading(PercentText(100-used.Value),detail,used >= 90 || week >= 100,reset);
        }

        internal static UsageReading DeepSeek(object value, string source)
        {
            var balances = Get(value,"balance_infos") as object[];
            var available = Get(value,"is_available");
            var missing = UsageReading.Missing("DeepSeek 未返回可识别的账户余额。");
            if (balances == null || balances.Length == 0 || !(available is bool)) return missing;
            var amounts = new SortedDictionary<string,string>(StringComparer.Ordinal);
            foreach (var entry in balances)
            {
                string currency = Get(entry,"currency") as string;
                string total = Get(entry,"total_balance") as string;
                decimal amount;
                if ((currency != "CNY" && currency != "USD") || amounts.ContainsKey(currency) ||
                    !Decimal.TryParse(total,NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,Invariant,out amount))
                    return missing;
                var symbol = currency == "CNY" ? "¥" : "$";
                amounts[currency] = symbol + amount.ToString("0.00######",Invariant);
            }
            var display = String.Join(" / ",amounts.Values);
            string detail = "DeepSeek API 余额  ·  " + source + "\n" +
                String.Join("\n",amounts.Select(pair => pair.Key + "  " + pair.Value));
            if (!(bool)available) detail += "\n账户当前不可用，请检查余额或账户状态。";
            return new UsageReading(display,detail,!(bool)available);
        }
    }
}
