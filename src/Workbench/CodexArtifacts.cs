using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    public sealed class CodexArtifact
    {
        public string Path { get; set; }
        public string Sha256 { get; set; }
        public bool NativeOutput { get; set; }
        internal string DotArchiveId { get; set; }
    }

    internal sealed class CodexOutputProjection
    {
        internal string State, WorkId;
        internal string DotCheckedAt;
        internal DotWorkbenchWork DotWork;
        internal readonly List<ConversationMessage> Replies = new List<ConversationMessage>();
    }

    internal static class CodexArtifacts
    {
        private static readonly string[] Extensions = { ".pdf", ".docx", ".xlsx", ".pptx", ".wps", ".et", ".dps",
            ".html", ".htm", ".txt", ".md", ".csv", ".json", ".jsonl" };
        private static readonly Regex MarkdownLink = new Regex(@"(?<![!\\])\[(?<label>[^\]\r\n]{1,240})\]\(\s*(?:<(?<path>[^>\r\n]{1,900})>|(?<path>[^)\r\n]{1,900}))\s*\)",
            RegexOptions.Compiled);
        private static readonly Regex InlineLocalPath = new Regex(
            @"(?<![\\\x60])\x60(?<path>(?:[A-Za-z]:[/\\]|/[A-Za-z]:/|file:///)[^\x60\r\n]{1,850})\x60(?!\x60)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex OutputCitation = new Regex(
            @"^:codex-file-citation\{(?:path=""(?<path>[^""\r\n]{1,900})""\s+purpose=""output""|purpose=""output""\s+path=""(?<path>[^""\r\n]{1,900})"")\}$",
            RegexOptions.Compiled);
        private static readonly Regex ReplyTranscript = new Regex(
            @"\A(?:Codex|Gemini|DeepSeek|Dot) 回复 [0-9a-f]{24}\.md\z", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex Delivery = new Regex(@"(?:^|[\s：:。；，,*])(?:已(?:生成|输出|导出|写入|保存|完成|更新|整理|创建|交付|另存)|本次(?:交付物|产出文件|输出文件|导出文件)|(?:I (?:generated|created|saved|exported|wrote)|Generated files|Created files|Exported files|Deliverables)\b)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ReferenceOnly = new Regex(@"不是|并非|不(?:要|是|会|应|能|需|交付|生成|输出|下载)|没有|尚未|未(?:生成|输出|下载|交付|完成)|仅(?:供|作|引用)|原始输入|参考资料|此前|上次|上一版|旧版原件|\bnot\b|\bnever\b|\binput file\b|\breference only\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // A finalized reply may deliver a file as a standalone Markdown action,
        // or place the link inside the clause that describes the completed edit.
        private static readonly Regex ActionLabel = new Regex(@"^\s*(?:打开|下载|查看)\s*[\p{L}\p{N}《【]", RegexOptions.Compiled);
        private static readonly Regex DeliveryReferenceLabel = new Regex(@"参考(?:文档|文件|资料|来源)|原件|原始(?:实验|数据|记录|文书)|旧(?:文档|报告|文件)", RegexOptions.Compiled);
        private static readonly Regex DeliverBefore = new Regex(@"(?:已(?:加入|补入|写入|整理进|更新到|另存了?)|(?:^|[\s：:，,*])我?已(?:把|将)[^，,]{1,160}(?:加入|补进|补入|写入|整理(?:成|进)|更新(?:至|到)|另存(?:为|了)?)|(?:^|[\s：:])已[^。！？；;]{1,160}并整理成)\s*[*]*\s*$|(?:^|[\s：:，,*])我?已在\s*$",
            RegexOptions.Compiled);
        private static readonly Regex DeliverAfter = new Regex(@"^\s*[*]*\s*已(?:另存|生成|输出|写入|导出|完成|保存|更新|整理完成|交付)", RegexOptions.Compiled);

        internal const long MaxArtifactBytes = 20L * 1024 * 1024;

        private static string LocalDocument(string value, string dataDirectory, string dotArchiveId = null)
        {
            if (String.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim();
            if (Regex.IsMatch(value, @"\A/[A-Za-z]:/")) value = value.Substring(1);
            if (Regex.IsMatch(value, @"\A[A-Za-z]:[/\\]"))
            {
                // Codex emits URI-encoded destinations for Markdown links.
                if (value.IndexOf('%') >= 0) value = Uri.UnescapeDataString(value);
                value = value.Replace('/', '\\');
            }
            try
            {
                var local = new Uri(WorkLink.Normalize(value));
                if (!local.IsFile || local.IsUnc ||
                    !Extensions.Contains(System.IO.Path.GetExtension(local.LocalPath), StringComparer.OrdinalIgnoreCase))
                    return null;
                string path = System.IO.Path.GetFullPath(local.LocalPath);
                if (ReplyTranscript.IsMatch(System.IO.Path.GetFileName(path))) return null;
                string data = System.IO.Path.GetFullPath(dataDirectory).TrimEnd('\\') + "\\";
                if (dotArchiveId != null && (!Regex.IsMatch(dotArchiveId, @"\A(?:dot-document-[0-9a-f]{64}|dot-task-[0-9a-f]{64}|work-[0-9a-f]{32})\z") ||
                    !String.Equals(System.IO.Path.GetDirectoryName(path), System.IO.Path.Combine(data, "dot-deliveries", dotArchiveId),
                        StringComparison.OrdinalIgnoreCase))) return null;
                if ((dotArchiveId == null && path.StartsWith(data, StringComparison.OrdinalIgnoreCase)) ||
                    (new DriveInfo(System.IO.Path.GetPathRoot(path))).DriveType != DriveType.Fixed) return null;
                // Do not follow network/reparse redirections when classifying model text.
                for (var current = path; current != System.IO.Path.GetPathRoot(current); current = System.IO.Path.GetDirectoryName(current))
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
                return path;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (InvalidDataException) { return null; }
            catch (FormatException) { return null; }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (System.Security.SecurityException) { return null; }
        }

        private static string Fingerprint(string path, DateTimeOffset? from = null, DateTimeOffset? until = null, bool requireCreation = false)
        {
            if (path == null) return null;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var hash = SHA256.Create())
                {
                    long length = stream.Length;
                    var write = File.GetLastWriteTimeUtc(path);
                    if (length > MaxArtifactBytes || length == 0) return null;
                    if (from.HasValue)
                    {
                        if (write < from.Value.UtcDateTime || write > until.Value.UtcDateTime) return null;
                        if (requireCreation)
                        {
                            var creation = File.GetCreationTimeUtc(path);
                            if (creation < from.Value.UtcDateTime || creation > until.Value.UtcDateTime) return null;
                        }
                    }
                    var digest = hash.ComputeHash(stream);
                    if (length != stream.Position || length != stream.Length || write != File.GetLastWriteTimeUtc(path)) return null;
                    return BitConverter.ToString(digest).Replace("-", "");
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.Security.SecurityException) { return null; }
        }

        internal static CodexArtifact CaptureReceipt(string link, string requestBody, string dataDirectory,
            string acceptedAt = null, string finishedAt = null)
        {
            var path = LocalDocument(link, dataDirectory);
            if (path == null) return null;
            string hash;
            if (ReferencesInput(requestBody, path))
            {
                DateTimeOffset from, until;
                if (!IsExplicitNewOutput(requestBody, path) || !SharedConversation.TryBeijingTime(acceptedAt, out from) ||
                    !SharedConversation.TryBeijingTime(finishedAt, out until)) return null;
                hash = Fingerprint(path, from, until, true);
            }
            else hash = Fingerprint(path);
            return hash == null ? null : new CodexArtifact { Path = path, Sha256 = hash };
        }

        private static bool IsExplicitNewOutput(string request, string path)
        {
            if (String.IsNullOrWhiteSpace(request)) return false;
            var target = @"(?<![\w/\\:])(?:/?" + Regex.Escape(path.Replace('\\', '/')).Replace("/", @"[/\\]") +
                "|" + Regex.Escape(new Uri(path).AbsoluteUri) + @")(?![\w/\\.\-])";
            foreach (string raw in Regex.Split(request, @"[\r\n。；;]"))
            {
                string clause = raw.Trim();
                if (clause.StartsWith(">", StringComparison.Ordinal) ||
                    Regex.IsMatch(clause, @"不要|请勿|别|不是|并非|不必|无需|禁止|已有|现有|原件|附件|\b(?:do not|don't|existing|attached|input file)\b", RegexOptions.IgnoreCase)) continue;
                foreach (Match match in Regex.Matches(clause, target, RegexOptions.IgnoreCase))
                {
                    string before = clause.Substring(0, match.Index).TrimEnd(' ', '\x60', '\x22', '\x27', '“', '‘', '：', ':');
                    if (Regex.IsMatch(before,
                        @"(?:新建|创建|生成|写入|输出|导出|保存|另存)(?:一个|一份|为|至|到|文件|文档|Markdown|文本|的|\s){0,12}$|\b(?:create|generate|write|save|export)(?:\s+(?:a|an|new|file|document|to|as|at|markdown)){0,8}$",
                        RegexOptions.IgnoreCase) ||
                        (Regex.IsMatch(before, @"(?:^|请)在$") && Regex.IsMatch(clause.Substring(match.Index + match.Length),
                            @"^[\s\x60\x22\x27”’]{0,4}(?:处)?(?:新建|创建|生成|写入|输出|导出|保存)"))) return true;
                }
            }
            return false;
        }

        private static bool ReferencesInput(string input, string path)
        {
            if (String.IsNullOrWhiteSpace(input)) return false;
            var file = System.IO.Path.GetFileName(path);
            return input.IndexOf(file, StringComparison.OrdinalIgnoreCase) >= 0 ||
                input.IndexOf(Uri.EscapeDataString(file), StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static CodexArtifact[] CaptureNative(string text, string input, string started, string ended, string dataDirectory,
            CodexArtifact[] existing = null)
        {
            DateTimeOffset from, until;
            if (String.IsNullOrWhiteSpace(text) || !SharedConversation.TryBeijingTime(started, out from) ||
                !SharedConversation.TryBeijingTime(ended, out until) || until < from) return null;
            var result = new List<CodexArtifact>(existing ?? new CodexArtifact[0]);
            bool fenced = false;
            bool afterDeliveryHeading = false;
            foreach (var line in text.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
                { fenced = !fenced; afterDeliveryHeading = false; continue; }
                if (fenced || trimmed.StartsWith(">", StringComparison.Ordinal)) continue;
                var citation = OutputCitation.Match(trimmed);
                if (citation.Success)
                {
                    var path = LocalDocument(citation.Groups["path"].Value, dataDirectory);
                    int index = result.FindIndex(a => String.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase));
                    if (path != null && (index < 0 ? result.Count < 12 : String.IsNullOrEmpty(result[index].Sha256)) &&
                        (!ReferencesInput(input, path) || IsExplicitNewOutput(input, path)))
                    {
                        var created = File.GetCreationTimeUtc(path);
                        if (created > until.UtcDateTime) continue;
                        var hash = Fingerprint(path, from, until, ReferencesInput(input, path));
                        // The final reply still identifies a delivered file if it was edited after delivery.
                        // A later edit must not be recorded as the bytes originally delivered.
                        if (hash != null || (index < 0 && created >= from.UtcDateTime))
                        {
                            var artifact = new CodexArtifact { Path = path, Sha256 = hash, NativeOutput = true };
                            if (index < 0) result.Add(artifact);
                            else result[index] = artifact;
                        }
                    }
                    afterDeliveryHeading = false;
                    continue;
                }
                if (ReferenceOnly.IsMatch(trimmed)) { afterDeliveryHeading = false; continue; }
                if (result.Count >= 12) continue;
                bool intent = Delivery.IsMatch(trimmed);
                if (trimmed.Length == 0) continue;
                bool list = Regex.IsMatch(trimmed, @"^(?:[-*+]\s|\d+[.)]\s|\[)");
                foreach (var link in MarkdownLink.Matches(trimmed).Cast<Match>()
                    .Concat(InlineLocalPath.Matches(trimmed).Cast<Match>()))
                {
                    bool needsCreation = false;
                    if (!(intent || (afterDeliveryHeading && list)) && !ExplicitDeliveryLink(trimmed, link, out needsCreation)) continue;
                    var path = LocalDocument(link.Groups["path"].Value, dataDirectory);
                    if (path == null || result.Any(a => String.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase))) continue;
                    bool wasNamed = ReferencesInput(input, path);
                    if (wasNamed && !IsExplicitNewOutput(input, path)) continue;
                    var hash = Fingerprint(path, from, until, wasNamed || needsCreation);
                    if (hash == null) continue;
                    result.Add(new CodexArtifact { Path = path, Sha256 = hash });
                    if (result.Count == 12) return result.ToArray();
                }
                afterDeliveryHeading = (intent && trimmed.EndsWith("：", StringComparison.Ordinal)) ||
                    (intent && trimmed.EndsWith(":", StringComparison.Ordinal)) || (afterDeliveryHeading && list);
            }
            return result.Count == 0 ? null : result.ToArray();
        }

        private static bool ExplicitDeliveryLink(string line, Match link, out bool needsCreation)
        {
            needsCreation = false;
            var label = link.Groups["label"];
            if (!label.Success || ReferenceOnly.IsMatch(label.Value) || DeliveryReferenceLabel.IsMatch(label.Value)) return false;
            string before = line.Substring(0, link.Index);
            string after = line.Substring(link.Index + link.Length);
            bool standalone = Regex.IsMatch(before, @"^\s*(?:[-*+]\s+|\d+[.)]\s+)?(?:\*\*)?$") &&
                Regex.IsMatch(after, @"^\s*(?:\*\*)?(?:[。.!]?\s*$|[·｜|]\s*\[)");
            if (standalone && ActionLabel.IsMatch(label.Value)) { needsCreation = true; return true; }
            // Do not borrow an affirmative verb from a different sentence.
            int end = before.LastIndexOfAny(new[] { '。', '！', '？', '；', ';' });
            string clause = before.Substring(end + 1);
            return DeliverAfter.IsMatch(after) || (DeliverBefore.IsMatch(clause) &&
                (!Regex.IsMatch(clause, @"已在\s*$") || Regex.IsMatch(after, @"^\s*(?:补|更新|重写|整理|增加|添加|写|修订)")));
        }

        internal static Dictionary<string, string> ReadRelocatedPaths(string dataDirectory)
        {
            var config = System.IO.Path.Combine(dataDirectory, "document-link-relocations.json");
            try
            {
                var settings = new FileInfo(config);
                if (!settings.Exists || settings.Length > 65536) return null;
                var values = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(config));
                return values == null ? null : new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        internal static string OpenablePath(CodexArtifact artifact, string dataDirectory,
            IDictionary<string, string> relocatedPaths = null)
        {
            if (artifact == null || String.IsNullOrWhiteSpace(artifact.Path)) return null;
            var path = LocalDocument(artifact.Path, dataDirectory, artifact.DotArchiveId);
            if (artifact.DotArchiveId != null) return Fingerprint(path) == artifact.Sha256 ? path : null;
            if (File.Exists(path)) return path;

            string alternate;
            if (relocatedPaths == null || File.Exists(artifact.Path) || !relocatedPaths.TryGetValue(artifact.Path, out alternate))
                return null;
            var relocated = LocalDocument(alternate, dataDirectory);
            return File.Exists(relocated) && String.Equals(System.IO.Path.GetExtension(relocated),
                System.IO.Path.GetExtension(artifact.Path), StringComparison.OrdinalIgnoreCase) ? relocated : null;
        }

        internal static CodexArtifact CaptureDotArchive(string path, string dataDirectory, string id)
        {
            path = LocalDocument(path, dataDirectory, id);
            string hash = Fingerprint(path);
            return hash == null ? null : new CodexArtifact { Path = path, Sha256 = hash, DotArchiveId = id };
        }

        internal static bool Current(CodexArtifact artifact, string dataDirectory)
        {
            if (artifact == null || String.IsNullOrWhiteSpace(artifact.Sha256)) return false;
            return String.Equals(Fingerprint(LocalDocument(artifact.Path, dataDirectory)), artifact.Sha256, StringComparison.Ordinal);
        }
    }
}
