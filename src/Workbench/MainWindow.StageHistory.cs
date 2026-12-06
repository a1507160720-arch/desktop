using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private UIElement BuildStageHistory(IList<WorkEvent> history, CodexOutputProjection outputs)
        {
            if (history.Count == 0) return MakeEmptyTip("暂无阶段记录。");
            string workId = history[history.Count - 1].WorkId;
            var stages = history.Where(entry => entry.WorkId == workId).ToList();
            var ids = new HashSet<string>(stages.Select(entry => entry.EventId), StringComparer.Ordinal);
            var replies = outputs != null && outputs.WorkId == workId ? outputs.Replies : new List<ConversationMessage>();
            var artifacts = replies.ToLookup(reply => reply.ArtifactStageEventId != null && ids.Contains(reply.ArtifactStageEventId)
                ? reply.ArtifactStageEventId : "");
            var feedback = StageFeedbackFiles(workId, stages);
            var list = new StackPanel();
            var searchRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var label = new Label { Content = "查找阶段或文件", VerticalContentAlignment = VerticalAlignment.Center };
            var search = new TextBox { Padding = new Thickness(6, 4, 6, 4) };
            label.Target = search;
            AutomationProperties.SetName(search, "查找阶段或文件");
            searchRow.Children.Add(label);
            searchRow.Children.Add(search);
            list.Children.Add(searchRow);
            var index = new Dictionary<Border, string>();

            for (int i = stages.Count - 1; i >= 0; --i)
            {
                var entry = stages[i];
                var previous = i == 0 ? null : stages[i - 1];
                var body = new StackPanel();
                var header = new DockPanel();
                var details = MakeActionButton("查看记录", "#FFFFFF", "#334155", "#CBD5E1");
                details.Click += delegate { OpenWorkEventDetails(entry, previous == null ? null : previous.Status); };
                DockPanel.SetDock(details, Dock.Right);
                header.Children.Add(details);
                var labels = new StackPanel();
                labels.Children.Add(FollowHeading((i + 1) + " · " + (entry.VersionLabel ?? ProcessNoteHeading(entry.Note))));
                var subtitles = artifacts[entry.EventId]
                    .Select(reply => ReadApprovedArtifactLabel(outputs, reply))
                    .Where(title => title != null).Distinct().ToArray();
                foreach (var subtitle in subtitles)
                    labels.Children.Add(FollowCompact(subtitle, 12, "#1D4ED8"));
                string clock = FormatConversationClock(entry.RecordedAt, false);
                labels.Children.Add(FollowCompact(WorkEventStage(entry, previous == null ? null : previous.Status) + "   " + clock, 12, "#64748B"));
                header.Children.Add(labels);
                body.Children.Add(header);

                var links = new List<string>();
                if (entry.EvidenceLink != null) links.Add(entry.EvidenceLink);
                if (entry.Link != null && (previous == null || previous.Link != entry.Link)) links.Add(entry.Link);
                var oldMilestones = MilestoneDetail.FromWork(previous).ToDictionary(m => m.Title, m => m.Link);
                foreach (var milestone in MilestoneDetail.FromWork(entry))
                {
                    string oldLink;
                    if (milestone.Link != null && (!oldMilestones.TryGetValue(milestone.Title, out oldLink) || oldLink != milestone.Link))
                        links.Add(milestone.Link);
                }
                List<string> returns;
                if (feedback.TryGetValue(entry.EventId, out returns)) links.AddRange(returns);
                string names = AddStageDocuments(body, artifacts[entry.EventId], links);
                var card = FollowPanel(body);
                card.Tag = entry;
                list.Children.Add(card);
                index.Add(card, String.Join("\n", entry.VersionLabel, entry.Note, entry.Status, clock, String.Join(" ", subtitles), names));
            }
            List<string> pending;
            feedback.TryGetValue("", out pending);
            if (artifacts[""].Any() || pending != null)
            {
                var body = new StackPanel();
                body.Children.Add(FollowHeading("尚未定位到阶段的文档"));
                string names = AddStageDocuments(body, artifacts[""], pending ?? new List<string>());
                var card = FollowPanel(body);
                list.Children.Add(card);
                index.Add(card, "尚未定位到阶段的文档\n" + names);
            }
            var empty = MakeEmptyTip("没有匹配的阶段或文件。");
            empty.Visibility = Visibility.Collapsed;
            list.Children.Add(empty);
            search.TextChanged += delegate {
                string query = search.Text.Trim();
                bool any = false;
                foreach (var pair in index)
                {
                    bool match = pair.Value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    pair.Key.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                    any |= match;
                }
                empty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            };
            return list;
        }

        private string AddStageDocuments(Panel body, IEnumerable<ConversationMessage> replies, IEnumerable<string> links)
        {
            var files = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            var paths = new HashSet<Uri>();
            var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in replies.SelectMany(reply => reply.CodexArtifacts ?? new CodexArtifact[0]))
            {
                if (!versions.Add(file.Path + "|" + file.Sha256)) continue;
                paths.Add(new Uri(file.Path));
                files.Children.Add(BuildStageFileButton(new Uri(file.Path), file));
            }
            foreach (var link in links)
            {
                var uri = new Uri(link);
                if (!paths.Add(uri)) continue;
                files.Children.Add(BuildStageFileButton(uri));
            }
            if (files.Children.Count == 0) files.Children.Add(FollowCompact("此节点未登记文档", 12, "#64748B"));
            body.Children.Add(files);
            return String.Join("\n", paths.Select(uri => uri.IsFile ? Path.GetFileName(uri.LocalPath) : uri.GetLeftPart(UriPartial.Path)));
        }
        private Button BuildStageFileButton(Uri uri, CodexArtifact artifact = null, bool replyFile = false)
        {
            string path = uri.IsFile ? uri.LocalPath : null;
            string name = path == null ? uri.GetLeftPart(UriPartial.Path) : Path.GetFileName(path);
            string artifactPath = artifact == null ? null :
                CodexArtifacts.OpenablePath(artifact, _services.DataDirectory, _services.RelocatedDocuments);
            bool available = path == null || (artifact != null ? artifactPath != null :
                replyFile ? ConversationDisplay.CanOpenLocalFile(path) : IsLocalHistoryPath(path) && File.Exists(path));
            bool image = path != null && IsAttachmentImage(Path.GetExtension(path).ToLowerInvariant());
            var bitmap = available && image ? ReadAttachmentBitmap(artifactPath ?? path, null, 144) : null;
            FrameworkElement preview = bitmap == null ? null : new Image {
                Source = bitmap, Width = 106, Height = 64, Stretch = System.Windows.Media.Stretch.Uniform
            };
            const string unavailable = "文件不可用";
            var button = MakeActionButton("", "#F8FAFC", "#1D4ED8", "#D2DFF0");
            button.Height = Double.NaN;
            button.Padding = new Thickness(8, 4, 8, 4);
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Margin = new Thickness(0, 0, 0, 4);
            button.Content = BuildDocumentFileLabel(name, available, preview, path == null, true, unavailable);
            button.IsEnabled = available;
            button.ToolTip = name + "\n" + (artifactPath ?? path ?? uri.AbsoluteUri);
            if (available && path != null)
            {
                if (artifact == null) button.ToolTip += "\n拖到输入框可添加为附件";
                EnableAttachmentDrag(button, path, available: () =>
                    (artifact == null || CodexArtifacts.Current(artifact, _services.DataDirectory)) &&
                    (!replyFile || ConversationDisplay.CanOpenLocalFile(path)));
            }
            ToolTipService.SetShowOnDisabled(button, true);
            string action = replyFile ? (preview != null ? "预览返回图片 " : "打开返回文件 ") :
                (preview != null ? "预览图片 " : "打开资料 ");
            AutomationProperties.SetName(button, (available ? action : unavailable + " ") + name);
            button.Click += delegate {
                string target = artifact == null ? path : CodexArtifacts.OpenablePath(artifact, _services.DataDirectory, _services.RelocatedDocuments);
                if (path != null && (target == null || (replyFile && artifact == null && !ConversationDisplay.CanOpenLocalFile(path))))
                {
                    button.IsEnabled = false;
                    button.Content = BuildDocumentFileLabel(name, false, fullWidth: true, unavailable: unavailable);
                    AutomationProperties.SetName(button, unavailable + " " + name);
                    ShowBanner("本机文件暂不可用。", true);
                    return;
                }
                if (preview != null) ShowAttachmentPreview(name, target, null, Window.GetWindow(button));
                else UseWorkLink(artifact == null ? uri.AbsoluteUri : new Uri(target).AbsoluteUri, true);
            };
            return button;
        }

    }
}
