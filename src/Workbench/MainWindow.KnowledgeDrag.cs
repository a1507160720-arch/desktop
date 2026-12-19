using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        // The drag object carries only a marker. The source version stays in this
        // group view and is exported through the knowledge store only on drop.
        private sealed class KnowledgeCardDrag
        {
            private const string Format = "DailyWorkDesk.GroupKnowledgeCard";
            private readonly MainWindow owner;
            private readonly TaskKnowledge library;
            private readonly ComposerState draft;
            private readonly Func<string> currentGroup;
            private readonly Brush accent = CreateBrush(WorkspacePalette.Accent);
            private readonly Brush tint = CreateBrush(WorkspacePalette.Selected);
            private Brush outline, background;
            private string group;
            private int generation;
            private TaskKnowledge.KnowledgeFile active;

            internal KnowledgeCardDrag(MainWindow owner, TaskKnowledge library, ComposerState draft, Func<string> currentGroup)
            {
                this.owner = owner;
                this.library = library;
                this.draft = draft;
                this.currentGroup = currentGroup;
                var target = draft.Frame;
                target.AllowDrop = true;
                target.AddHandler(DragDrop.PreviewDragEnterEvent, new DragEventHandler(Over), true);
                target.AddHandler(DragDrop.PreviewDragOverEvent, new DragEventHandler(Over), true);
                target.AddHandler(DragDrop.PreviewDragLeaveEvent, new DragEventHandler((s,e) => Highlight(false)), true);
                target.AddHandler(DragDrop.PreviewDropEvent, new DragEventHandler(Drop), true);
            }

            internal void Bind(Button card, string work, TaskKnowledge.KnowledgeFile file)
            {
                const string hint = "单击查看，拖到本群输入框添加附件";
                card.ToolTip += "\n" + hint;
                AutomationProperties.SetHelpText(card, hint);
                TrackAttachmentDrag(card, args => {
                    args.Handled = true;
                    Mouse.Capture(null);
                    Run(work, file, data => DragDrop.DoDragDrop(card, data, DragDropEffects.Copy));
                });
            }

            private bool Available(string work)
            {
                return draft.IsTaskGroup && work != null && draft.Work != null && draft.Work.WorkId == work &&
                    currentGroup() == work && !draft.Sending && !draft.Checking && draft.Frame.IsEnabled &&
                    draft.Body.IsEnabled && !draft.Body.IsReadOnly;
            }

            internal void Run(string work, TaskKnowledge.KnowledgeFile file, Action<IDataObject> drag)
            {
                if (active != null || !Available(work)) return;
                group = work;
                generation = draft.GroupDraftVersion;
                active = file;
                try { drag(new DataObject(Format, "1", false)); }
                catch (System.Runtime.InteropServices.ExternalException ex)
                {
                    if (Available(work)) owner.SetHandoffNotice(draft, "无法拖动文件。" + ex.Message);
                }
                finally
                {
                    Highlight(false);
                    active = null;
                    group = null;
                }
            }

            private bool CanDrop(DragEventArgs e)
            {
                return active != null && generation == draft.GroupDraftVersion && Available(group) &&
                    (e.AllowedEffects & DragDropEffects.Copy) != 0;
            }

            private void Highlight(bool show)
            {
                if (show == (outline != null)) return;
                if (show)
                {
                    outline = draft.Frame.BorderBrush;
                    background = draft.Body.Background;
                    draft.Frame.BorderBrush = accent;
                    draft.Body.Background = tint;
                }
                else
                {
                    draft.Frame.BorderBrush = outline;
                    draft.Body.Background = background;
                    outline = background = null;
                }
            }

            private void Over(object sender, DragEventArgs e)
            {
                if (!e.Data.GetDataPresent(Format, false)) return;
                bool ready = CanDrop(e);
                e.Handled = true;
                e.Effects = ready ? DragDropEffects.Copy : DragDropEffects.None;
                Highlight(ready);
            }

            private void Drop(object sender, DragEventArgs e)
            {
                if (!e.Data.GetDataPresent(Format, false)) return;
                Highlight(false);
                e.Handled = true;
                e.Effects = DragDropEffects.None;
                if (!CanDrop(e)) return;
                var file = active;
                active = null;
                if (draft.Files.Any(f => f.PinnedDigest == file.Digest && String.Equals(f.Name, file.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    owner.SetHandoffNotice(draft, "草稿中已有这份附件。如需重新添加，请先移除原附件。");
                    return;
                }
                RequestFileDraft pinned;
                try { pinned = library.PinKnowledgeAttachment(group, file); }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is InvalidOperationException)) throw;
                    owner.SetHandoffNotice(draft, "知识文件未添加。" + ex.Message);
                    return;
                }
                if (draft.Files.Any(f => String.Equals(f.SourcePath, pinned.SourcePath, StringComparison.OrdinalIgnoreCase)))
                {
                    owner.SetHandoffNotice(draft, "草稿中已有同路径文件。请先移除原附件，再从知识库拖入。");
                    return;
                }
                if (owner.AddComposerFiles(draft, new[] { pinned }) == 1)
                {
                    e.Effects = DragDropEffects.Copy;
                    draft.Body.Focus();
                }
            }
        }
    }
}
