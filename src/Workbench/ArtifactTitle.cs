using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Linq;
using System.Threading;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal static class ArtifactTitle
    {
        internal const int Limit = 15;
        private static readonly Regex Lead = new Regex(@"^\s*(?:请你?|帮我|麻烦你?|请协助)\s*", RegexOptions.Compiled);
        private static readonly Regex Whitespace = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly char[] Breaks = { '\n', '\r', '。', '！', '？', '；', '!', '?', ';' };

        internal static int Size(string value) { return new StringInfo(value ?? "").LengthInTextElements; }

        internal static string Compose(string demand)
        {
            return Clip(String.IsNullOrWhiteSpace(demand) ? "需求未归档" : demand.Trim(), Limit);
        }

        internal static string LocalRequirement(string demand)
        {
            if (String.IsNullOrWhiteSpace(demand)) return "需求未归档";
            var value = Lead.Replace(demand.Trim(), "");
            int end = value.IndexOfAny(Breaks);
            return Whitespace.Replace(end >= 0 ? value.Substring(0, end) : value, " ").Trim(' ', '#', '-', '*', '：', ':');
        }

        private static string Clip(string value, int limit)
        {
            var info = new StringInfo(value);
            if (info.LengthInTextElements <= limit) return value;
            int count = limit - 1;
            while (count > 0)
            {
                var prefix = info.SubstringByTextElements(0, count);
                int boundary = prefix.Length;
                int next = Char.ConvertToUtf32(value, boundary);
                int lastIndex = boundary - 1;
                if (Char.IsLowSurrogate(value[lastIndex]) && lastIndex > 0) lastIndex--;
                int previous = Char.ConvertToUtf32(value, lastIndex);
                // Older WPF/.NET text-element rules split some emoji combinations. Clip
                // conservatively, without leaving a dangling joiner, modifier or half flag.
                bool joint = next == 0x200D || previous == 0x200D ||
                    (next >= 0x1F3FB && next <= 0x1F3FF) ||
                    (next >= 0x1F1E6 && next <= 0x1F1FF && previous >= 0x1F1E6 && previous <= 0x1F1FF);
                if (!joint) return prefix + "…";
                count--;
            }
            return "…";
        }

        private static string FileFor(string directory, string workId, string replyId)
        {
            if (String.IsNullOrWhiteSpace(workId) || String.IsNullOrWhiteSpace(replyId))
                throw new InvalidDataException("只有已归档的具体文档节点可保存标题。");
            using (var sha = SHA256.Create())
            {
                var key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(workId + "\0" + replyId))).Replace("-", "");
                return Path.Combine(directory, "artifact-titles", key + ".txt");
            }
        }

        internal static string Revision(string directory)
        {
            return Directory.GetLastWriteTimeUtc(Path.Combine(directory, "artifact-titles")).Ticks.ToString(CultureInfo.InvariantCulture);
        }

        internal static int GenerateMissing(string directory, CodexOutputProjection projection, CancellationToken stop)
        {
            int saved = 0;
            foreach (var node in projection.Replies)
            {
                if (stop.IsCancellationRequested) break;
                string file = FileFor(directory, projection.WorkId, node.Id);
                if (Read(directory, projection.WorkId, node.Id, Limit) != null) continue;
                var phrase = node.CodexArtifacts.Select(a => Path.GetFileNameWithoutExtension(a.Path))
                    .Select(name => Regex.Replace(name, @"(?i)[_-]+|(?<![a-z])v?\d+(?:\.\d+)+|\p{Nd}{4,}", " "))
                    .Select(name => Clip(Whitespace.Replace(name, " ").Trim(), 48).TrimEnd('…'))
                    .FirstOrDefault(DeepSeekArtifactTitle.ValidSafePhrase);
                phrase = phrase ?? "文档成果归档";
                using (var gate = new Mutex(false, @"Local\DailyWorkDesk.ArtifactTitle." + Path.GetFileNameWithoutExtension(file)))
                {
                    bool held;
                    try { held = gate.WaitOne(0); } catch (AbandonedMutexException) { held = true; }
                    if (!held) continue;
                    try
                    {
                        if (Read(directory, projection.WorkId, node.Id, Limit) != null) continue;
                        string title;
                        try { title = DeepSeekArtifactTitle.Suggest(phrase, Limit, true, DeepSeekArtifactTitle.SendOfficial,
                            ModelSettings.Read(directory).DeepSeek); }
                        catch (InvalidDataException error) { Program.LogRuntimeFailure(error); continue; }
                        Save(directory, projection.WorkId, node.Id, title, Limit);
                        saved++;
                    }
                    finally { gate.ReleaseMutex(); }
                }
            }
            return saved;
        }

        internal static string Read(string directory, string workId, string replyId, int limit)
        {
            if (String.IsNullOrEmpty(workId) || String.IsNullOrEmpty(replyId)) return null;
            string path = FileFor(directory, workId, replyId);
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length > 160) return null;
                    using (var reader = new StreamReader(stream, new UTF8Encoding(false, true)))
                    {
                        var title = reader.ReadToEnd();
                        return DeepSeekArtifactTitle.ValidShortLabel(title, limit) ? title : null;
                    }
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (DecoderFallbackException) { return null; }
        }

        internal static void Save(string directory, string workId, string replyId, string draft, int limit)
        {
            if (!DeepSeekArtifactTitle.ValidShortLabel(draft, limit)) throw new InvalidDataException("短标题不符合显示限制。");
            string file = FileFor(directory, workId, replyId);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            string next = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(next, draft, new UTF8Encoding(false));
                if (File.Exists(file)) File.Replace(next, file, null);
                else File.Move(next, file);
            }
            finally { if (File.Exists(next)) File.Delete(next); }
        }
    }

    internal static class DeepSeekArtifactTitle
    {
        private const string Endpoint = "https://api.deepseek.com/chat/completions";
        internal const string DefaultModel = "deepseek-flash";
        private const int MaxBytes = 32768;
        private static readonly Regex ShortPhrase = new Regex(@"\A[\p{L}\p{M}\p{Nd} ，、（）()\-]+\z", RegexOptions.Compiled);
        private static readonly Regex LongNumber = new Regex(@"\p{Nd}{4,}|\b[A-Z0-9]{3,}[- ]?[0-9]{2,}\b", RegexOptions.Compiled);

        private static readonly Regex SecretLike = new Regex(@"(?:^|[ ])(?:sk-|bearer\s|api[ -]?key|token\s)|[A-Za-z0-9_-]{18,}",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static bool ValidSafePhrase(string source)
        {
            return !String.IsNullOrWhiteSpace(source) && ArtifactTitle.Size(source) <= 48 &&
                ShortPhrase.IsMatch(source) && !LongNumber.IsMatch(source) && !SecretLike.IsMatch(source);
        }

        internal static bool ValidShortLabel(string label, int limit)
        {
            return ValidSafePhrase(label) && ArtifactTitle.Size(label) <= limit && label.IndexOf('-') < 0;
        }

        internal static string Suggest(string phrase, int limit, bool confirmed, Func<string, string> transport, string model = DefaultModel)
        {
            if (!confirmed) throw new InvalidOperationException("必须先确认这句需求可以发给 DeepSeek。");
            if (!ValidSafePhrase(phrase)) throw new InvalidDataException("只可输入最多 48 字的公开短语，不接受链接、路径或长编号。");
            if (limit < 1 || limit > ArtifactTitle.Limit) throw new ArgumentOutOfRangeException("limit");
            var parser = new JavaScriptSerializer { MaxJsonLength = MaxBytes, RecursionLimit = 16 };
            string request = parser.Serialize(new {
                model, thinking = new { type = "disabled" }, max_tokens = 56, stream = false,
                messages = new[] {
                    new { role = "system", content = "只概括用户要做的事，写成不超过 " + limit.ToString(CultureInfo.InvariantCulture) +
                        " 字的中文短语。只输出概括，不输出工作阶段或状态、横线前缀、引号或说明。不要补写名称、来源或编号。" },
                    new { role = "user", content = phrase }
                }
            });
            try
            {
                var decoded = parser.Deserialize<ChatResult>(transport(request));
                var choice = decoded == null || decoded.choices == null || decoded.choices.Length != 1 ? null : decoded.choices[0];
                var content = choice == null || choice.message == null || choice.message.content == null ? null : choice.message.content.Trim();
                if (choice == null || choice.finish_reason != "stop" || !ValidShortLabel(content, limit))
                    throw new InvalidDataException("DeepSeek 未返回符合长度与格式要求的短语。本次未保存。");
                return content;
            }
            catch (ArgumentException) { throw new InvalidDataException("DeepSeek 应答无法读取。本次未保存。"); }
        }

        private sealed class ChatResult { public Choice[] choices { get; set; } }
        private sealed class Choice { public string finish_reason { get; set; } public Reply message { get; set; } }
        private sealed class Reply { public string content { get; set; } }

        internal static bool HasKey { get { return ApiKeys.Current.Read(ApiProvider.DeepSeek) != null; } }

        internal static string SendOfficial(string body)
        {
            var key = ApiKeys.Current.Read(ApiProvider.DeepSeek);
            if (String.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException("尚未设置 DEEPSEEK_API_KEY。本次未发送。");
            key = key.Trim();
            if (!Regex.IsMatch(key, @"\A[A-Za-z0-9_-]{12,256}\z"))
                throw new InvalidOperationException("DeepSeek 用户环境变量格式无效。本次未发送。");
            var request = (HttpWebRequest)WebRequest.Create(Endpoint);
            request.Method = "POST";
            request.ContentType = "application/json";
            request.Accept = "application/json";
            request.AllowAutoRedirect = false;
            request.Timeout = 20000;
            request.ReadWriteTimeout = 20000;
            request.Headers[HttpRequestHeader.Authorization] = "Bearer " + key;
            try
            {
                var bytes = Encoding.UTF8.GetBytes(body);
                request.ContentLength = bytes.Length;
                using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > MaxBytes)
                        throw new InvalidDataException("DeepSeek 未返回可用短语。本次未保存。");
                    using (var stream = response.GetResponseStream())
                    using (var buffer = new MemoryStream())
                    {
                        var block = new byte[1024];
                        int count;
                        while ((count = stream.Read(block, 0, block.Length)) > 0)
                        {
                            if (buffer.Length + count > MaxBytes) throw new InvalidDataException("DeepSeek 应答过长。本次未保存。");
                            buffer.Write(block, 0, count);
                        }
                        return new UTF8Encoding(false, true).GetString(buffer.ToArray());
                    }
                }
            }
            catch (WebException error)
            {
                var response = error.Response as HttpWebResponse;
                string code = response == null ? "" : "（HTTP " + (int)response.StatusCode + "）";
                if (error.Response != null) error.Response.Dispose();
                throw new InvalidOperationException("未能获得 DeepSeek 建议" + code + "。没有保存标题，请检查连接或新密钥。");
            }
        }
    }
}