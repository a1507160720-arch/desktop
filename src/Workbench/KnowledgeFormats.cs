using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    // Only text participates in the original terminology, lint and search snapshot.
    // Reference files live beside it so downgrading never feeds binary data to a text reader.
    internal static class KnowledgeFormats
    {
        internal const int MaxFiles = 202;
        internal const int TextBytes = 1024 * 1024;
        internal const int ReferenceBytes = 32 * 1024 * 1024;
        internal const string TextExtensions = ".md .csv .txt";
        internal const string ReferenceExtensions = ".pdf .docx .xlsx .pptx .png .jpg .jpeg";
        internal static readonly string[] Extensions = (TextExtensions + " " + ReferenceExtensions).Split(' ');
        internal static string Picker { get { return "知识文件|" + String.Join(";", Extensions.Select(e => "*" + e)); } }
        internal static bool Text(string name)
        {
            return TextExtensions.Split(' ').Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);
        }
        internal static bool Supported(string name)
        {
            return !String.IsNullOrWhiteSpace(name) && name.Length <= 100 &&
                name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name == Path.GetFileName(name) &&
                !String.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name)) &&
                !Regex.IsMatch(name, @"\A(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]) *\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
                Extensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);
        }
        internal static string Kind(string name)
        {
            if (String.Equals(name, TaskKnowledge.TermsName, StringComparison.OrdinalIgnoreCase)) return "术语表";
            if (String.Equals(name, TaskKnowledge.RulesName, StringComparison.OrdinalIgnoreCase)) return "硬规则";
            return "参考文档";
        }
        internal static string Format(string name)
        {
            switch (Path.GetExtension(name).ToLowerInvariant()) {
                case ".md": return "Markdown";
                case ".docx": return "Word";
                case ".xlsx": return "Excel";
                case ".pptx": return "PPT";
                case ".jpg": case ".jpeg": case ".png": return "图片";
                default: return Path.GetExtension(name).TrimStart('.').ToUpperInvariant();
            }
        }
        internal static string NewText(string name)
        {
            if (Kind(name)=="术语表") return "# 核心术语表\n\n| 规范词 | 停用词 | 说明 |\n| --- | --- | --- |\n";
            if (Kind(name)=="硬规则") return "# 写作硬规则\n\n| 停用词 | 改为 |\n| --- | --- |\n";
            if (!Text(name)) throw new InvalidDataException("新建文件请用 .md、.csv 或 .txt，其他格式请用导入。");
            if (Format(name)=="CSV") return "名称,说明\n";
            return (Format(name)=="Markdown" ? "# " : "") + Path.GetFileNameWithoutExtension(name) + "\n";
        }
        internal static string Size(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            return bytes < 1048576 ? (bytes / 1024.0).ToString("0.#") + " KB" : (bytes / 1048576.0).ToString("0.#") + " MB";
        }
    }

    internal sealed class KnowledgeItem
    {
        internal TaskKnowledge.KnowledgeFile File;
        internal string Kind, Format, Text;
        internal long Bytes;
        internal DateTime Updated;
        internal string Issue;
        internal bool Contains(string query)
        {
            string haystack = File.Name + "\n" + Kind + "\n" + Format + "\nv" + File.Version + "\n" + Updated.ToString("yyyy-MM-dd") + "\n" + Text;
            return Regex.Split(query.Trim(), @"\s+").All(part => haystack.IndexOf(part, StringComparison.OrdinalIgnoreCase)>=0);
        }
    }
}
