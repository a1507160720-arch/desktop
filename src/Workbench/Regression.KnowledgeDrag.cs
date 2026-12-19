using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        // WPF keeps this constructor internal. Exercise the real preview route
        // through the composer without moving the user's mouse or opening a window.
        private static DragDropEffects RouteKnowledgeDrag(UIElement target, RoutedEvent action, IDataObject data,
            DragDropEffects effects = DragDropEffects.Copy)
        {
            var args = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs),
                BindingFlags.NonPublic | BindingFlags.Instance, null,
                new object[] { data, DragDropKeyStates.LeftMouseButton, effects, target, new Point(5, 5) }, null);
            args.RoutedEvent = action;
            target.RaiseEvent(args);
            return args.Effects;
        }

        internal void CheckKnowledgeDrag(TaskKnowledge kb, string work, string other, string output, Action<bool,string> expect)
        {
            var original = KnowledgeFormats.NewText(TaskKnowledge.TermsName) + "| 样例 | | 最初版本 |\n";
            var file = kb.SaveKnowledgeFile(work, TaskKnowledge.TermsName, original, 0);
            string current = work;
            var audience = new GroupRecipientsBar(this);
            var peer = GroupMemberOption(new TaskGroupMember { Key="Gemini", Name="校对", Provider="Gemini", Available=true });
            audience.Choices.Children.Add(peer);
            var draft = GroupDraftComposer(audience, new List<CheckBox> { peer }, () => null, () => true);
            var target = BuildComposer(draft);
            draft.Work = new WorkEvent { WorkId = work };
            draft.Body.Text = "请按这份术语表核对用词。";
            peer.IsChecked = true;
            var card = BuildGroupKnowledgeCard();
            card.Drag = new KnowledgeCardDrag(this, kb, draft, () => current);
            int clicks = 0;
            card.Open = (id, key) => { expect(id == work && key == file.Id, "click opens selected file"); clicks++; };
            var loaded=new System.Windows.Threading.DispatcherFrame();
            card.Loaded=()=>loaded.Continue=false;
            card.Update(kb, work);
            System.Windows.Threading.Dispatcher.PushFrame(loaded);
            var row = new DockPanel { Background = Brushes.White, Margin = new Thickness(12) };
            card.Root.Width = 214;
            DockPanel.SetDock(card.Root, Dock.Left);
            row.Children.Add(card.Root);
            target.Margin = new Thickness(12,7,4,10);
            target.VerticalAlignment = VerticalAlignment.Top;
            row.Children.Add(target);
            row.Measure(new Size(930,335));
            row.Arrange(new Rect(0,0,930,335));
            row.UpdateLayout();
            var link = GroupBotControls<Button>(card.Root).Single(b => AutomationProperties.GetName(b).StartsWith("打开知识文件 "+file.Name));
            expect(AutomationProperties.GetHelpText(link).Contains("拖到本群输入框") && target.AllowDrop, "sidebar drag affordance");
            link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            expect(clicks == 1 && draft.Files.Count == 0, "click without attachment");
            var initial = draft.Body.Background;
            IDataObject marker = null;
            card.Drag.Run(work, file, data => {
                marker = data;
                expect(!IsAttachmentDrop(data) && !data.GetDataPresent(DataFormats.Text) && !data.GetDataPresent(DataFormats.UnicodeText),
                    "private drag exposes neither file nor text");
                expect(RouteKnowledgeDrag(draft.Body, DragDrop.PreviewDragEnterEvent, data) == DragDropEffects.Copy &&
                    draft.Body.Background != initial, "input highlights on entry");
                RouteKnowledgeDrag(draft.Body, DragDrop.PreviewDragLeaveEvent, data);
                expect(draft.Body.Background == initial, "leave clears feedback");
                RouteKnowledgeDrag(draft.Body, DragDrop.PreviewDragOverEvent, data);
            });
            expect(marker != null && draft.Files.Count == 0 && draft.Body.Background == initial, "cancel clears feedback");
            expect(RouteKnowledgeDrag(draft.Body, DragDrop.PreviewDropEvent, marker) == DragDropEffects.None, "inactive marker refused");
            card.Drag.Run(work, file, data => {
                current = other;
                expect(RouteKnowledgeDrag(target, DragDrop.PreviewDropEvent, data) == DragDropEffects.None, "cross-group drop");
                current = work;
                draft.GroupDraftVersion++;
                expect(RouteKnowledgeDrag(draft.Body, DragDrop.PreviewDropEvent, data) == DragDropEffects.None, "stale draft after return");
            });
            card.Drag.Run(work, file, data => {
                draft.Sending = true;
                expect(RouteKnowledgeDrag(draft.Body, DragDrop.PreviewDropEvent, data) == DragDropEffects.None, "send locked");
                draft.Sending = false;
                draft.Body.IsReadOnly = true;
                expect(RouteKnowledgeDrag(draft.Body, DragDrop.PreviewDropEvent, data) == DragDropEffects.None, "read-only locked");
                draft.Body.IsReadOnly = false;
                expect(RouteKnowledgeDrag(target, DragDrop.PreviewDropEvent, data, DragDropEffects.Move) == DragDropEffects.None, "copy only");
            });
            expect(draft.Files.Count == 0, "rejected drags leave draft intact");
            card.Drag.Run(work, file, data => {
                kb.SaveKnowledgeFile(work, file.Name, original.Replace("最初版本", "新版本"), 1);
                expect(RouteKnowledgeDrag(draft.Body, DragDrop.PreviewDropEvent, data) == DragDropEffects.Copy, "drop on textbox");
                expect(RouteKnowledgeDrag(target, DragDrop.PreviewDropEvent, data) == DragDropEffects.None, "one operation per drag");
            });
            var pin = draft.Files.Single();
            expect(pin.Name == file.Name && pin.PinnedDigest == file.Digest && File.ReadAllText(pin.SourcePath) == original &&
                draft.FileTiles.Children.Count == 1, "original displayed version pinned even after update");
            expect(peer.IsChecked == true && draft.Body.Text == "请按这份术语表核对用词。" && clicks == 1, "unchanged message and recipients");
            CaptureContract(row, Path.Combine(output, "knowledge-drag.png"), 930, 335);
            card.Drag.Run(work, file, data => expect(RouteKnowledgeDrag(target, DragDrop.PreviewDropEvent, data) == DragDropEffects.None, "no duplicate"));
            var invalid = new TaskKnowledge.KnowledgeFile { Id = file.Id, Name = file.Name, Version = file.Version, Digest = "invalid" };
            card.Drag.Run(work, invalid, data => expect(RouteKnowledgeDrag(target, DragDrop.PreviewDropEvent, data) == DragDropEffects.None, "digest mismatch"));
            expect(draft.Files.Single() == pin && draft.Notice.Text.Contains("未添加"), "refusal preserves other files");
            var note = kb.Library(work,false).Single(x => x.File.Name == "base.txt").File;
            card.Drag.Run(work, note, data => expect(RouteKnowledgeDrag(target, DragDrop.PreviewDropEvent, data) == DragDropEffects.Copy, "drop on frame"));
            var path = Path.Combine(output,"knowledge-drag.png");
            expect(RouteKnowledgeDrag(draft.Body, DragDrop.PreviewDropEvent, new DataObject(DataFormats.FileDrop, new[] { path })) == DragDropEffects.Copy &&
                draft.Files.Count == 3 && draft.Files.Last().SourcePath == path, "ordinary file drop remains independent");
            Console.WriteLine("PASS knowledge sidebar click, group drag, cancel, draft switch, lock, version pin, digest, deduplication, frame and normal file drops");
        }
    }
}
