using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    // Only provider diagnostics and control frames enter this decoder. Ordinary text is never a billing signal.
    internal sealed class WorkBuddyFailure
    {
        private const string Quota = "额度受限，本轮未能继续。";
        private const string Credit = "积分切换未完成，已结束等待。";
        private const string Error = "模型报错，本轮已停止等待。";
        private static readonly Regex Reset = new Regex(
            @"(?<date>\d{4}-\d\d-\d\d[ T]\d\d:\d\d:\d\d)\s*(?:UTC|GMT)(?<zone>[+-]\d{1,2})(?::00)?(?![\d:])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex CreditPrompt = new Regex(
            @"(?:是否|确认|继续|同意|需要|将|改为|可选择).{0,24}(?:使用|消耗|扣除|扣减|花费|切换至|启用|动用|支付).{0,14}积分|(?:使用|消耗|扣除|扣减|支付).{0,12}积分.{0,16}(?:继续|确认|[?？])|(?:use|spend|consume|switch to|continue with)\s+(?:your |paid |available )?credits?\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex QuotaText = new Regex(
            @"(?:免费(?:使用)?(?:额度|次数|用量|配额)|使用量|配额|额度|限额|频率).{0,16}(?:已满|用完|用尽|耗尽|不足|超出|超过|上限|限制|受限|达到)|(?:超出|超过|达到).{0,16}(?:频率限制|免费额度|用量上限|配额)|rate[ _-]?limit|too many requests|(?:quota|usage|free tier)[ _-]?(?:exceeded|exhausted|limit)|(?:^|\W)429(?:\W|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal readonly bool Limited;
        internal bool IsCreditPrompt { get { return Notice == Credit; } }
        internal readonly DateTimeOffset Occurred;
        internal readonly DateTimeOffset? ResetAt;
        internal readonly string Notice;
        private WorkBuddyFailure(string notice, DateTimeOffset occurred, DateTimeOffset? reset)
        {
            Notice = notice;
            Occurred = occurred;
            ResetAt = reset;
            Limited = notice != Error;
        }

        internal static string State(string receipt)
        {
            if (String.IsNullOrEmpty(receipt)) return null;
            if (receipt.Contains(Credit)) return "积分受限";
            if (receipt.Contains(Quota)) return "额度受限";
            if (receipt.Contains(Error)) return "模型报错";
            return null;
        }

        internal DateTimeOffset CheckAfter(int fallbackMinutes)
        {
            return ResetAt ?? Occurred.AddMinutes(fallbackMinutes);
        }

        private static DateTimeOffset? ParseReset(string source)
        {
            var match = Reset.Match(source);
            DateTime value;
            int zone;
            if (!match.Success || !Int32.TryParse(match.Groups["zone"].Value, NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out zone) || zone < -14 || zone > 14 ||
                !DateTime.TryParseExact(match.Groups["date"].Value.Replace('T',' '), "yyyy-MM-dd HH:mm:ss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out value)) return null;
            return new DateTimeOffset(value, TimeSpan.FromHours(zone)).ToUniversalTime();
        }

        private static object Get(Dictionary<string, object> row, string key)
        {
            object value;
            return row != null && row.TryGetValue(key,out value) ? value : null;
        }

        internal static WorkBuddyFailure Diagnostic(string source, DateTimeOffset now, bool terminal = false)
        {
            source = source ?? "";
            if (source.Length > 8192) source = source.Substring(0,8192);
            string kind = CreditPrompt.IsMatch(source) ? Credit : QuotaText.IsMatch(source) ? Quota : terminal ? Error : null;
            return kind == null ? null : new WorkBuddyFailure(kind, now, kind == Error ? null : ParseReset(source));
        }

        internal static WorkBuddyFailure FromError(object error, DateTimeOffset now, bool terminal)
        {
            var data = error as Dictionary<string,object>;
            string code = Convert.ToString(Get(data,"code"),CultureInfo.InvariantCulture);
            string status = Convert.ToString(Get(data,"status"),CultureInfo.InvariantCulture);
            string message = data == null ? error as string : Get(data,"message") as string;
            return Diagnostic((code == "6004" || code == "429" || status == "429" ? "429 " : "") + message, now, terminal);
        }

        internal static WorkBuddyFailure FromNative(Dictionary<string,object> meta, string status, string timestamp)
        {
            object error = Get(meta,"error");
            DateTimeOffset when;
            if (error == null || Object.Equals(false,error) || !DateTimeOffset.TryParse(timestamp,CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,out when)) return null;
            bool terminal = status == "failed" || status == "incomplete" || status == "error" || Object.Equals(true,Get(meta,"skipRun"));
            return FromError(error,when,terminal);
        }
    }
}
