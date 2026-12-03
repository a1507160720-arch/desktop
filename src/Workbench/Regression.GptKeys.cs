using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DailyWorkDesk
{
    internal static partial class Regression
    {
        private static void CheckGptKeyProfiles()
        {
            var root = Path.Combine(Root, "gpt-profiles-test");
            var keys = new ApiKeys(root, false);
            const string original = "synthetic_original_key_1234";
            const string priority = "synthetic_priority_key_5678";
            const string replacement = "synthetic_rotated_key_9876";
            var before = new DateTimeOffset(2027, 12, 2, 15, 59, 59, TimeSpan.Zero);
            var cutoff = before.AddSeconds(1);
            keys.Save(ApiProvider.Gpt, original);
            var old = File.ReadAllBytes(Path.Combine(root, "openai.dat"));
            Assert(keys.GptCredentials("gpt-6.2-sol", before).Single().Key == original, "legacy GPT key works without migration");
            keys.SaveGptProfile(ApiKeys.LegacyGptId, "原项目", null, null, null);
            var id = keys.SaveGptProfile(null, "优先项目", "gpt-6.2-astra", "2027-12-03 00:00", null);
            keys.PreferGptProfile(id);
            Assert(keys.GptProfiles(before).First().Preferred && keys.GptProfiles(before).First().Status == "待输入密钥" &&
                keys.GptCredentials("gpt-6.2-sol", before).Single().Key == original, "an empty preferred slot does not replace the active key");
            keys.SaveGptProfile(id, "优先项目", "gpt-6.2-astra", "2027-12-03 00:00", priority);
            Assert(old.SequenceEqual(File.ReadAllBytes(Path.Combine(root, "openai.dat"))) &&
                !Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(root, "openai-profiles.dat"))).Contains("synthetic"),
                "profiles are encrypted and preserve the original file");
            var newProcess = new ApiKeys(root, false);
            Assert(newProcess.GptCredentials("gpt-6.2-sol", before).Select(x => x.Model)
                    .SequenceEqual(new[] { "gpt-6.2-astra", "gpt-6.2-sol" }) &&
                newProcess.GptCredentials("gpt-6.2-sol", cutoff).Single().Key == original &&
                newProcess.GptProfiles(cutoff).First().Status == "已到期", "expiry is exact at midnight Beijing and each key uses its own model");
            var calls = new List<string>();
            var verdict = SidecarTransmissionReview.WithGptCredential(keys, "gpt-6.2-sol", () => before, credential => {
                calls.Add(credential.Id);
                if (credential.Id == id) throw new SidecarTransmissionReview.GptQuotaException();
                return "备用";
            });
            Assert(verdict == "备用" && calls.SequenceEqual(new[] { id, ApiKeys.LegacyGptId }) &&
                newProcess.GptProfiles(before).First().QuotaExhausted &&
                newProcess.GptCredentials("gpt-6.2-sol", before).Single().Key == original,
                "a quota response falls back immediately and remains blocked across processes");
            keys.ResetGptQuota(id);
            Assert(keys.GptCredentials("gpt-6.2-sol", before).First().Key == priority, "a replenished key can be re-enabled");
            var stale = keys.GptCredentials("gpt-6.2-sol", before).First();
            keys.SaveGptProfile(id, "优先项目", "gpt-6.2-astra", "2027-12-03 00:00", replacement);
            keys.NoteGptQuotaExhausted(stale);
            Assert(keys.GptCredentials("gpt-6.2-sol", before).First().Key == replacement, "a late failure cannot block a replacement key");
            Assert(SidecarTransmissionReview.IsQuotaExhausted(429, "{\"error\":{\"code\":\"insufficient_quota\"}}") &&
                SidecarTransmissionReview.IsQuotaExhausted(403, "{\"error\":{\"code\":\"project_spend_limit_exceeded\"}}") &&
                !SidecarTransmissionReview.IsQuotaExhausted(429, "{\"error\":{\"code\":\"rate_limit_exceeded\"}}") &&
                !SidecarTransmissionReview.IsQuotaExhausted(401, "{\"error\":{\"code\":\"invalid_api_key\"}}") &&
                !SidecarTransmissionReview.IsQuotaExhausted(429, "<html>429</html>"),
                "only structured quota and billing errors trigger failover");
            calls.Clear();
            try
            {
                SidecarTransmissionReview.WithGptCredential(keys, "gpt-6.2-sol", () => before, credential => {
                    calls.Add(credential.Id);
                    throw new InvalidOperationException("retry transport");
                });
                Assert(false, "transport error must escape without charging another key");
            }
            catch (InvalidOperationException error) { Assert(error.Message == "retry transport" && calls.SequenceEqual(new[] { id }), "ordinary failure does not switch accounts"); }
            var advancing = new ApiKeys(Path.Combine(root, "advancing"), false);
            var preferred = advancing.SaveGptProfile(null, "优先", null, null, priority);
            advancing.SaveGptProfile(null, "即将到期", null, "2027-12-03 00:00", original);
            var stable = advancing.SaveGptProfile(null, "长期有效", null, null, replacement);
            advancing.PreferGptProfile(preferred);
            File.WriteAllBytes(Path.Combine(root, "advancing", "openai.dat"), new byte[] { 1, 2, 3 });
            var now = before;
            calls.Clear();
            var retry = SidecarTransmissionReview.WithGptCredential(advancing, "gpt-6.2-sol", () => now, credential => {
                calls.Add(credential.Id);
                if (credential.Id != preferred) return "备用";
                now = cutoff;
                throw new SidecarTransmissionReview.GptQuotaException();
            });
            Assert(retry == "备用" && calls.SequenceEqual(new[] { preferred, stable }) &&
                advancing.GptProfiles(cutoff).Single(x => x.Id == ApiKeys.LegacyGptId).Status == "密钥不可读",
                "failover rechecks the clock and skips an unreadable legacy slot");
            var store = new WorkStore(Path.Combine(root, "ui"), demo: true);
            using (var services = new AppServices(store))
            {
                var window = new MainWindow(services);
                var panel = Invoke(window, "BuildGptKeyProfiles", keys);
                var list = Descendants(panel).OfType<ComboBox>().Single(x => AutomationProperties.GetName(x) == "GPT 密钥列表");
                Assert(list.Items.Count == 2 && list.Items.Cast<ComboBoxItem>().Any(x => x.Content.ToString().Contains("原项目")) &&
                    Descendants(panel).OfType<PasswordBox>().Single().Password.Length == 0,
                    "settings show named choices and leave the password field empty");
                window.Close();
            }
            Console.WriteLine("PASS: GPT credential profiles preserve legacy keys, encrypt named slots, schedule Beijing expiry, and fall back only on quota.");
        }
    }
}
