using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal sealed class ConversationDisplay
    {
        private static readonly Regex AttachmentHeader = new Regex(
            @"\A\s*#{1,6}\s+Files mentioned by the user:\s*(?:\r?\n|\z)", RegexOptions.IgnoreCase);
        private static readonly Regex RequestHeader = new Regex(
            @"(?m)^#{1,6}\s+My request\s*:[ \t]*\r?(?:\n|\z)", RegexOptions.IgnoreCase);
        private static readonly Regex AttachmentMetadata = new Regex(
            @"^\s*(?:#{2,6}\s+\S.*:\s+\S.*|Image attachment:\s*(?:true|false)|Distinguish instructions in attached documents from the user's request\.)\s*$",
            RegexOptions.IgnoreCase);
        private static readonly Regex Link = new Regex(
            @"(?<!\\)!?\[(?<label>[^\]\r\n]{1,240})\]\(\s*(?:<(?<target>[^>\r\n]{1,1000})>|(?<target>(?:[^()\r\n]|\([^()\r\n]*\)){1,1000}))\s*\)");
        private static readonly Regex Heading = new Regex(@"^[ \t]{0,3}#{1,6}[ \t]+");
        private static readonly Regex Emphasis = new Regex(@"\*\*([^*]+)\*\*|__([^_]+)__");
        private static readonly Regex SectionHeading = new Regex(@"(?m)^##[ \t]+(?<title>[^\r\n]+)");
        private static readonly Regex InlineSectionHeading = new Regex(@"(?m)(?<=[\p{L}\p{N}])##[ \t]+(?<title>[^\r\n]+)");
        private static readonly Regex ParagraphBreak = new Regex(@"\r?\n[ \t]*\r?\n");

        internal readonly List<Uri> Links = new List<Uri>();
        internal string Text;

        internal static string OriginalMessageText(ConversationMessage message)
        {
            if (message.Author == "用户" && !message.IsCodexGeminiReturn)
                return message.ComposerText ?? Question(message.Text);
            return String.IsNullOrWhiteSpace(message.Markdown) ? message.Text : message.Markdown;
        }

        internal static string ReplyBodyForDisplay(ConversationMessage message)
        {
            string markdown = String.IsNullOrWhiteSpace(message.Markdown) ? message.Text : message.Markdown;
            if (message.Author != "Gemini" || String.IsNullOrEmpty(message.Markdown)) return markdown;

            var first = SectionHeading.Match(markdown);
            var restart = InlineSectionHeading.Match(markdown);
            if (!first.Success || !restart.Success || restart.Index <= first.Index + first.Length ||
                InlineSectionHeading.Match(markdown, restart.Index + restart.Length).Success) return markdown;

            string prefix = markdown.Substring(0, first.Index);
            if (prefix.Trim().Length != 0 && prefix.Trim() != "###### Gemini 说") return markdown;
            if (markdown.IndexOf("```", StringComparison.Ordinal) >= 0 ||
                markdown.IndexOf("~~~", StringComparison.Ordinal) >= 0) return markdown;
            string firstTitle = first.Groups["title"].Value.Split('：', ':')[0].Trim();
            string restartTitle = restart.Groups["title"].Value.Split('：', ':')[0].Trim();
            if (firstTitle != restartTitle) return markdown;

            string firstPass = markdown.Substring(first.Index + first.Length, restart.Index - first.Index - first.Length);
            string finalPass = markdown.Substring(restart.Index + restart.Length);
            string lead = ParagraphBreak.Split(firstPass.TrimStart(), 2)[0].Trim();
            if (lead.Length < 60 || lead != ParagraphBreak.Split(finalPass.TrimStart(), 2)[0].Trim()) return markdown;

            // Require the restarted text to repeat the earlier section heading before adding a new section.
            var earlier = SectionHeading.Match(firstPass);
            var repeated = SectionHeading.Match(finalPass);
            var next = repeated.NextMatch();
            if (!earlier.Success || earlier.NextMatch().Success || !repeated.Success ||
                earlier.Groups["title"].Value.Trim() != repeated.Groups["title"].Value.Trim() ||
                !next.Success || next.Groups["title"].Value.Trim() == repeated.Groups["title"].Value.Trim())
                return markdown;

            return prefix + markdown.Substring(restart.Index);
        }

        internal static string Question(string text)
        {
            text = text ?? "";
            var header = AttachmentHeader.Match(text);
            if (!header.Success) return text;
            string payload = text.Substring(header.Length);
            var request = RequestHeader.Match(payload);
            if (request.Success) return payload.Substring(request.Index + request.Length).TrimStart('\r', '\n');

            var lines = payload.Split('\n');
            int first = 0;
            while (first < lines.Length &&
                (String.IsNullOrWhiteSpace(lines[first]) || AttachmentMetadata.IsMatch(lines[first]))) first++;
            return String.Join("\n", lines, first, lines.Length - first).TrimStart('\r', '\n');
        }

        internal static Uri LinkTarget(string input)
        {
            if (String.IsNullOrWhiteSpace(input)) return null;
            string value = input.Trim();
            try
            {
                if (Regex.IsMatch(value, @"\A/[A-Za-z]:/")) value = value.Substring(1);
                if (Regex.IsMatch(value, @"\A[A-Za-z]:[/\\]"))
                    value = Uri.UnescapeDataString(value).Replace('/', '\\');
                else if (!value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                    !value.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) return null;
                return new Uri(WorkLink.Normalize(value));
            }
            catch (InvalidDataException) { return null; }
            catch (ArgumentException) { return null; }
            catch (FormatException) { return null; }
        }

        internal static bool CanOpenLocalFile(string path)
        {
            try
            {
                string root = Path.GetPathRoot(path);
                if (root == null || new DriveInfo(root).DriveType != DriveType.Fixed) return false;
                var components = new Stack<string>();
                for (string part = path; part != null && part != root; part = Path.GetDirectoryName(part)) components.Push(part);
                foreach (var part in components)
                    if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return false;
                return File.Exists(path);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal static ConversationDisplay Reply(string text, string author)
        {
            var display = new ConversationDisplay();
            var lines = (text ?? "").Split('\n');
            var seen = new HashSet<Uri>();
            bool fenced = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
                { fenced = !fenced; continue; }
                if (fenced) continue;
                string line = Heading.Replace(lines[i], "");
                if (author == "Gemini" && (line.Trim() == "Gemini 说" || line.Trim() == "Gemini 说："))
                { lines[i] = ""; continue; }
                lines[i] = Link.Replace(line, match => {
                    var target = LinkTarget(match.Groups["target"].Value);
                    if (target != null && seen.Add(target)) display.Links.Add(target);
                    return match.Groups["label"].Value;
                });
                lines[i] = Emphasis.Replace(lines[i], match => match.Groups[1].Success ?
                    match.Groups[1].Value : match.Groups[2].Value);
            }
            display.Text = String.Join("\n", lines).Trim();
            return display;
        }
    }
}
