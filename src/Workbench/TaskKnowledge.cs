using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed partial class TaskKnowledge
    {
        internal sealed class Document
        {
            public string Id { get; set; }
            public string Title { get; set; }
            public string Text { get; set; }
        }
        internal sealed class Rule
        {
            public string Id { get; set; }
            public string Literal { get; set; }
            public string Replacement { get; set; }
        }
        internal sealed class Snapshot
        {
            public int SchemaVersion { get; set; }
            public Dictionary<string, string> Facts { get; set; }
            public Rule[] Rules { get; set; }
            public Document[] Documents { get; set; }
        }
        private const int MaxSnapshotBytes = KnowledgeFormats.TextBytes;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Regex WorkId = new Regex(@"\A[a-z0-9][a-z0-9._-]{0,119}\z", RegexOptions.CultureInvariant);
        private static readonly Regex HashId = new Regex(@"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant);
        private static readonly Regex ItemKey = new Regex(@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,95}\z", RegexOptions.CultureInvariant);
        private readonly string root;
        internal TaskKnowledge(string dataDirectory) { root = Path.GetFullPath(Path.Combine(dataDirectory, "task-knowledge")); }

        private static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength = MaxSnapshotBytes, RecursionLimit = 16 }; }
        private static string CheckText(string s, int limit)
        {
            if (String.IsNullOrWhiteSpace(s) || s.Length > limit || s.IndexOf('\0') >= 0)
                throw new InvalidDataException("知识条目为空、过长或含无效字符。");
            return s;
        }
        private static string FileText(string path, int limit)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (file.Length > limit) throw new InvalidDataException("知识文件过长。");
                var b = new byte[(int)file.Length];
                int p = 0;
                while (p < b.Length)
                {
                    int n = file.Read(b, p, b.Length - p);
                    if (n == 0) throw new EndOfStreamException();
                    p += n;
                }
                string text = Utf8.GetString(b);
                return text.StartsWith("\uFEFF", StringComparison.Ordinal) ? text.Substring(1) : text;
            }
        }
        private static string CheckDir(string path)
        {
            if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("任务知识库不允许目录重定向。");
            return path;
        }
        private static string CheckFile(string path)
        {
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("任务知识库不允许文件重定向。");
            return path;
        }
        private string Scope(string work)
        {
            if (!WorkId.IsMatch(work ?? "")) throw new InvalidDataException("任务 ID 无效。");
            return CheckDir(Path.Combine(CheckDir(root), Hash(work).Substring(0, 32)));
        }
        private static void Unique(string key, HashSet<string> ids)
        {
            if (!ItemKey.IsMatch(key ?? "") || !ids.Add(key)) throw new InvalidDataException("条目 ID 无效或重复。");
        }
        private static Snapshot Parse(string text)
        {
            var map = Json().DeserializeObject(text) as Dictionary<string, object>;
            var allowed = new[] { "SchemaVersion", "Facts", "Rules", "Documents" };
            if (map == null || map.Keys.Except(allowed, StringComparer.Ordinal).Any()) throw new InvalidDataException("知识底座含未知属性。");
            var s = Json().Deserialize<Snapshot>(text);
            if (s == null || s.SchemaVersion != 1 || s.Facts == null || s.Rules == null || s.Documents == null ||
                s.Facts.Count > 4000 || s.Rules.Length > 200 || s.Documents.Length > 200)
                throw new InvalidDataException("知识底座格式或条目数量不符合约定。");
            foreach (var f in s.Facts)
            {
                CheckText(f.Key, 160);
                CheckText(f.Value, 8000);
            }
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in s.Rules)
            {
                if (r == null) throw new InvalidDataException("规则不能为空。");
                Unique(r.Id, ids); CheckText(r.Literal, 160); CheckText(r.Replacement, 160);
                if (r.Literal == r.Replacement) throw new InvalidDataException("规则替换前后必须不同。");
            }
            ids.Clear();
            foreach (var d in s.Documents)
            {
                if (d == null) throw new InvalidDataException("文档不能为空。");
                Unique(d.Id, ids); CheckText(d.Title, 160); CheckText(d.Text, 16000);
            }
            s.Facts = new SortedDictionary<string,string>(s.Facts, StringComparer.Ordinal)
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            s.Rules = s.Rules.OrderBy(r => r.Id, StringComparer.Ordinal).ToArray();
            s.Documents = s.Documents.OrderBy(d => d.Id, StringComparer.Ordinal).ToArray();
            return s;
        }
        private static string Hash(string s)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Utf8.GetBytes(s))).Replace("-", "").ToLowerInvariant();
        }
        private static string Active(string dir)
        {
            var p = CheckFile(Path.Combine(dir, "current.txt"));
            if (!File.Exists(p)) return null;
            string version = FileText(p, 64);
            if (!HashId.IsMatch(version)) throw new InvalidDataException("知识库当前版本标记无效。");
            return version;
        }
        internal string Import(string work, string input, string expected)
        {
            if (expected != "-" && !HashId.IsMatch(expected ?? "")) throw new InvalidDataException("请指定预期的当前版本，首次导入填 -。");
            return Save(work, Parse(FileText(input, MaxSnapshotBytes)), expected);
        }
        internal string Save(string work, Snapshot snapshot, string expected)
        {
            if (expected != "-" && !HashId.IsMatch(expected ?? "")) throw new InvalidDataException("请指定预期的当前版本，首次保存填 -。");
            if (File.Exists(FileManifest(FileShelf(work)))) throw new InvalidDataException("该任务已改用文件式知识库，请从知识库更新源文件。");
            var serialized = Json().Serialize(Parse(Json().Serialize(snapshot)));
            if (Utf8.GetByteCount(serialized) > MaxSnapshotBytes) throw new InvalidDataException("知识底座过大。");
            var version = Hash(serialized);
            var dir = Scope(work);
            Directory.CreateDirectory(dir);
            using (var gate = new FileStream(CheckFile(Path.Combine(dir, "write.lock")), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                if (File.Exists(FileManifest(FileShelf(work)))) throw new InvalidDataException("知识库已迁移，请重新打开文件管理。");
                var current = Active(dir);
                if (version == current) return current;
                if ((current ?? "-") != expected)
                    throw new InvalidDataException("任务知识库已更新；请检查当前版本再重试。");
                var snapshotPath = CheckFile(Path.Combine(dir, version + ".json"));
                if (!File.Exists(snapshotPath)) AtomicWrite(snapshotPath, serialized, false);
                else if (FileText(snapshotPath, MaxSnapshotBytes) != serialized)
                    throw new InvalidDataException("知识库版本内容已损坏。");
                AtomicWrite(CheckFile(Path.Combine(dir, "current.txt")), version, current != null);
            }
            return version;
        }
        private static void AtomicWrite(string path, string content, bool replace)
        {
            string stage = Path.Combine(Path.GetDirectoryName(path), ".kb-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(stage, content, Utf8);
                if (replace) File.Replace(stage, path, null);
                else File.Move(stage, path);
            }
            finally { if (File.Exists(stage)) File.Delete(stage); }
        }
        private Snapshot Read(string work, string expected, out string version)
        {
            var dir = Scope(work);
            Snapshot projected;
            if(TryFileProjection(work,expected,out version,out projected))return projected;
            var active = Active(dir);
            if (active == null) throw new InvalidDataException("当前任务尚未配置知识库。");
            version = expected ?? active;
            if (!HashId.IsMatch(version)) throw new InvalidDataException("知识库版本号无效。");
            var p = CheckFile(Path.Combine(dir, version + ".json"));
            if (!File.Exists(p)) throw new InvalidDataException("当前任务没有该知识版本。");
            var payload = FileText(p, MaxSnapshotBytes);
            if (Hash(payload) != version) throw new InvalidDataException("知识库版本内容已损坏。");
            return Parse(payload);
        }
        internal Snapshot Edit(string work, out string version)
        {
            Snapshot projected;
            if(TryFileProjection(work,null,out version,out projected))return projected;
            var active = Active(Scope(work));
            if (active != null) return Read(work, active, out version);
            version = "-";
            return new Snapshot { SchemaVersion = 1, Facts = new Dictionary<string,string>(StringComparer.Ordinal),
                Rules = new Rule[0], Documents = new Document[0] };
        }

        // Export exactly the saved version shown in the dialog. No dispatch or KB mutation.
        internal RequestFileDraft ExportAttachment(string work, string expected, bool terms, string documentId)
        {
            if (expected == "-") throw new InvalidDataException("请先保存知识库。");
            string version;
            var snapshot = Edit(work, out version);
            if (version != expected) throw new InvalidDataException("知识库版本已变化，请重新打开后附加。");
            string name, content, kind;
            if (terms)
            {
                if (snapshot.Facts.Count == 0) throw new InvalidDataException("术语表为空。");
                name = "任务术语表.txt";
                kind = "terms";
                var b = new StringBuilder("任务术语表").AppendLine().AppendLine();
                foreach (var fact in snapshot.Facts)
                    b.Append(fact.Key).Append("：").AppendLine(fact.Value).AppendLine();
                content = b.ToString();
            }
            else
            {
                var doc = snapshot.Documents.SingleOrDefault(d => d.Id == documentId);
                if (doc == null) throw new InvalidDataException("请先保存该参考文档。");
                name = new string(doc.Title.Select(c => c < 32 || Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
                if (!name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) name += ".md";
                if (Regex.IsMatch(Path.GetFileNameWithoutExtension(name), @"\A(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    name = "_" + name;
                content = doc.Text;
                kind = "doc-" + Hash(doc.Id);
            }
            // Cache lives with the task and version; existing drafts remain usable after later edits.
            var dir = CheckDir(Path.Combine(Scope(work), "attachment-exports"));
            Directory.CreateDirectory(dir);
            var file = CheckFile(Path.Combine(dir, Hash(version + ":" + kind) + Path.GetExtension(name).ToLowerInvariant()));
            if (!File.Exists(file))
            {
                try { AtomicWrite(file, content, false); }
                catch (IOException) { if (!File.Exists(file)) throw; }
            }
            if (new FileInfo(file).Length != Utf8.GetByteCount(content) || !File.ReadAllBytes(file).SequenceEqual(Utf8.GetBytes(content)))
                throw new InvalidDataException("知识库附件内容不一致。");
            return new RequestFileDraft { Name = name, SourcePath = file };
        }

        internal object Status(string work)
        {
            string version; Snapshot projected;
            if(TryFileProjection(work,null,out version,out projected))
                return new { WorkId = work, Version = version, Configured = projected.Documents.Length > 0, Facts = projected.Facts.Count, Rules = projected.Rules.Length, Documents = projected.Documents.Length };
            version = Active(Scope(work));
            if (version == null) return new { WorkId = work, Version = version, Configured = false };
            var snapshot = Read(work, version, out version);
            return new { WorkId = work, Version = version, Configured = true, Facts = snapshot.Facts.Count, Rules = snapshot.Rules.Length, Documents = snapshot.Documents.Length };
        }
        internal object Lookup(string work, string key, string expected)
        {
            string version, value;
            var s = Read(work, expected, out version);
            bool found = s.Facts.TryGetValue(CheckText(key, 160), out value);
            return new { WorkId = work, Version = version, Key = key, Found = found, Value = value };
        }
        internal object Lint(string work, string file, string expected, out bool ok)
        {
            string version;
            var s = Read(work, expected, out version);
            var text = FileText(file, MaxSnapshotBytes);
            return LintText(work, text, s, version, out ok);
        }
        private object LintText(string work, string text, Snapshot s, string version, out bool ok)
        {
            var diagnostics = s.Rules.SelectMany(r => Occurrences(text, r.Literal)
                .Select(offset => new { Rule = r.Id, Offset = offset, Line = LineAt(text, offset), Found = r.Literal, Expected = r.Replacement })).Take(501).ToArray();
            ok = diagnostics.Length == 0;
            return new { WorkId = work, Version = version, Ok = ok, Truncated = diagnostics.Length > 500, Diagnostics = diagnostics.Take(500).ToArray() };
        }
        private static int LineAt(string text, int offset)
        {
            int n = 1;
            for (int i = 0; i < offset; i++) if (text[i] == '\n') n++;
            return n;
        }
        private static IEnumerable<int> Occurrences(string text, string match)
        {
            for (int i = 0; i < text.Length;)
            {
                int found = text.IndexOf(match, i, StringComparison.Ordinal);
                if (found < 0) yield break;
                yield return found;
                i = found + match.Length;
            }
        }
        internal object Search(string work, string query, string expected)
        {
            string version;
            var s = Read(work, expected, out version);
            query = CheckText(query, 240);
            var terms = Regex.Split(query.Trim(), @"\s+").Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
            var hits = s.Documents.Select(d => {
                int score = terms.Sum(t => (d.Title.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0 ? 4 : 0) +
                    (d.Text.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 0));
                int start = terms.Select(t => d.Text.IndexOf(t, StringComparison.OrdinalIgnoreCase))
                    .Where(i => i >= 0).DefaultIfEmpty(0).Min();
                start = Math.Max(0, start - 70);
                return new { d.Id, d.Title, Score = score, Excerpt = d.Text.Substring(start, Math.Min(320, d.Text.Length - start)) };
            }).Where(d => d.Score > 0).OrderByDescending(d => d.Score).ThenBy(d => d.Id, StringComparer.Ordinal).Take(5).ToArray();
            return new { WorkId = work, Version = version, Mode = "lexical-local", Hits = hits };
        }
    }
}
