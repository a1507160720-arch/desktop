using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed partial class ApiKeys
    {
        internal const string LegacyGptId = "legacy";
        private static readonly TimeSpan BeijingTime = TimeSpan.FromHours(8);
        private const string DateFormat = "yyyy-MM-dd HH:mm";
        private string GptProfilesPath { get { return Path.Combine(directory, "openai-profiles.dat"); } }

        // The legacy credential stays in its original slot, including any environment fallback.
        internal sealed class GptProfileState
        {
            public string PreferredId { get; set; }
            public List<GptProfile> Profiles { get; set; }
        }

        internal sealed class GptProfile
        {
            public string Id { get; set; }
            public string Alias { get; set; }
            public string Model { get; set; }
            public string Expires { get; set; }
            public string Secret { get; set; }
            public string QuotaFingerprint { get; set; }
        }

        internal sealed class GptProfileInfo
        {
            public string Id { get; set; }
            public string Alias { get; set; }
            public string Model { get; set; }
            public string ExpiresBeijing { get; set; }
            public string Status { get; set; }
            public bool Preferred { get; set; }
            public bool Active { get; set; }
            public bool HasKey { get; set; }
            public bool QuotaExhausted { get; set; }

            // Process-only identity. A replacement in the same slot must not inherit a balance.
            internal string BalanceRevision;
            internal bool Expired;
            internal string BalanceScope { get { return Id + "/" + BalanceRevision + "/" + Status; } }
        }

        internal sealed class GptCredential
        {
            internal string Id;
            internal string Key;
            internal string Model;
        }

        private static JavaScriptSerializer GptJson()
        {
            return new JavaScriptSerializer { MaxJsonLength = 256 * 1024, RecursionLimit = 12 };
        }

        private GptProfileState LoadGptProfiles()
        {
            var raw = ProtectedLocalSecret.Read(GptProfilesPath, 256 * 1024);
            var state = raw == null ? new GptProfileState {
                PreferredId = LegacyGptId,
                Profiles = new List<GptProfile> { new GptProfile { Id = LegacyGptId, Alias = "原有 GPT 密钥" } }
            } : GptJson().Deserialize<GptProfileState>(raw);
            if (state == null || state.Profiles == null || state.Profiles.Count(p => p.Id == LegacyGptId) != 1 ||
                !state.Profiles.Any(p => p.Id == state.PreferredId))
                throw new InvalidDataException("GPT 密钥配置无法读取。");
            return state;
        }

        private void UpdateGptProfiles(Action<GptProfileState> mutate)
        {
            var name = @"Local\DailyWorkDesk-GptProfiles-" + KeyFingerprint(Path.GetFullPath(GptProfilesPath).ToUpperInvariant());
            using (var mutex = new Mutex(false, name))
            {
                bool acquired;
                try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new IOException("GPT 密钥设置正在保存，请重试。");
                try
                {
                    var state = LoadGptProfiles();
                    mutate(state);
                    ProtectedLocalSecret.Save(GptProfilesPath, GptJson().Serialize(state));
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private static string KeyFingerprint(string key)
        {
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace('/', '_');
        }

        private static DateTimeOffset? ParseBeijingExpiry(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return null;
            DateTime date;
            if (!DateTime.TryParseExact(text.Trim(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                throw new InvalidDataException("到期时间请用北京时间 yyyy-MM-dd HH:mm，留空表示长期有效。");
            return new DateTimeOffset(date, BeijingTime);
        }

        private static DateTimeOffset? Expiry(GptProfile profile)
        {
            return profile.Expires == null ? (DateTimeOffset?)null :
                DateTimeOffset.ParseExact(profile.Expires, "o", CultureInfo.InvariantCulture, DateTimeStyles.None);
        }

        private string GptKey(GptProfile profile)
        {
            return profile.Secret ?? (profile.Id == LegacyGptId ? Read(ApiProvider.Gpt) : null);
        }

        private string TryGptKey(GptProfile profile, out bool unreadable)
        {
            unreadable = false;
            try { return GptKey(profile); }
            catch (Exception error)
            {
                if (!(error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
                    error is System.Security.SecurityException)) throw;
                unreadable = true;
                return null;
            }
        }

        private static HashSet<string> ExhaustedKeys(GptProfileState state)
        {
            return new HashSet<string>(state.Profiles.Select(p => p.QuotaFingerprint).Where(x => x != null), StringComparer.Ordinal);
        }

        internal string SaveGptProfile(string id, string alias, string model, string expiresBeijing, string secret)
        {
            alias = (alias ?? "").Trim();
            if (alias.Length == 0 || alias.Length > 40 || alias.Any(Char.IsControl) || alias.StartsWith("sk-", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("请输入 1 至 40 个字符的密钥代号。");
            if (model != null && !ModelSettings.GptChoices.Contains(model))
                throw new InvalidDataException("请选择工作台支持的 GPT 模型。");
            var expiry = ParseBeijingExpiry(expiresBeijing);
            var input = String.IsNullOrWhiteSpace(secret) ? null : ValidateKey(secret);
            string result = id ?? Guid.NewGuid().ToString("N");
            UpdateGptProfiles(state => {
                if (state.Profiles.Any(p => p.Id != result && String.Equals(p.Alias, alias, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("密钥代号已存在。");
                var profile = state.Profiles.SingleOrDefault(p => p.Id == result);
                if (profile == null)
                {
                    if (id != null) throw new InvalidDataException("找不到要更新的 GPT 密钥。");
                    profile = new GptProfile { Id = result };
                    state.Profiles.Add(profile);
                }
                if (input != null)
                {
                    profile.Secret = input;
                    profile.QuotaFingerprint = null;
                }
                profile.Alias = alias;
                profile.Model = model;
                profile.Expires = expiry.HasValue ? expiry.Value.ToString("o", CultureInfo.InvariantCulture) : null;
            });
            return result;
        }

        internal void PreferGptProfile(string id) { ChangeGptProfile(id, (s, p) => s.PreferredId = p.Id); }
        internal void ResetGptQuota(string id) { ChangeGptProfile(id, (s, p) => p.QuotaFingerprint = null); }

        private void ChangeGptProfile(string id, Action<GptProfileState, GptProfile> change)
        {
            UpdateGptProfiles(s => {
                var profile = s.Profiles.SingleOrDefault(p => p.Id == id);
                if (profile == null) throw new InvalidDataException("找不到所选 GPT 密钥。");
                change(s, profile);
            });
        }

        internal void NoteGptQuotaExhausted(GptCredential used)
        {
            ChangeGptProfile(used.Id, (s, p) => {
                if (used.Key == GptKey(p)) p.QuotaFingerprint = KeyFingerprint(used.Key);
            });
        }

        private static IEnumerable<GptProfile> InPriorityOrder(GptProfileState state)
        {
            return state.Profiles.OrderBy(p => p.Id == state.PreferredId ? 0 : p.Id == LegacyGptId ? 1 : 2);
        }

        internal IEnumerable<GptCredential> GptCredentials(string model, DateTimeOffset now)
        {
            var state = LoadGptProfiles();
            var exhausted = ExhaustedKeys(state);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var profile in InPriorityOrder(state))
            {
                if (Expiry(profile) <= now) continue;
                bool unreadable;
                string key = TryGptKey(profile, out unreadable);
                if (key == null || exhausted.Contains(KeyFingerprint(key)) || !seen.Add(key)) continue;
                yield return new GptCredential { Id = profile.Id, Key = key, Model = profile.Model ?? model };
            }
        }

        internal string ReadBalanceKey(GptProfileInfo profile)
        {
            var key = ReadGptProfileKey(profile.Id);
            return key != null && KeyFingerprint(key) == profile.BalanceRevision ? key : null;
        }

        internal string ReadGptProfileKey(string id)
        {
            var p = LoadGptProfiles().Profiles.SingleOrDefault(x => x.Id == id);
            return p == null ? null : GptKey(p);
        }

        internal IList<GptProfileInfo> GptProfiles(DateTimeOffset now)
        {
            var state = LoadGptProfiles();
            var rows = new List<GptProfileInfo>();
            bool foundActive = false;
            var quotaKeys = ExhaustedKeys(state);
            foreach (var profile in InPriorityOrder(state))
            {
                bool unreadable;
                string key = TryGptKey(profile, out unreadable);
                var expires = Expiry(profile);
                bool expired = expires <= now;
                string revision = key == null ? null : KeyFingerprint(key);
                bool exhausted = revision != null && quotaKeys.Contains(revision);
                bool active = !expired && !exhausted && key != null && !foundActive;
                foundActive |= active;
                rows.Add(new GptProfileInfo {
                    Id = profile.Id, Alias = profile.Alias, Model = profile.Model,
                    BalanceRevision = revision, Expired = expired,
                    ExpiresBeijing = expires.HasValue ? expires.Value.ToOffset(BeijingTime).ToString(DateFormat, CultureInfo.InvariantCulture) : null,
                    Preferred = state.PreferredId == profile.Id, Active = active, HasKey = key != null, QuotaExhausted = exhausted,
                    Status = expired ? "已到期" : unreadable ? "密钥不可读" : key == null ? "待输入密钥" :
                        exhausted ? "额度用尽" : active ? "当前使用" : "备用"
                });
            }
            return rows;
        }
    }
}
