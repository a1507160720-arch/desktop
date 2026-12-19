using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private sealed class AttachmentThumbnail
        {
            internal string Key;
            internal DateTime Modified;
            internal long Length;
            internal BitmapSource Image;
        }

        private const int ThumbnailLimit = 24;
        private static readonly LinkedList<AttachmentThumbnail> AttachmentThumbnails = new LinkedList<AttachmentThumbnail>();
        private static readonly Dictionary<string, LinkedListNode<AttachmentThumbnail>> ThumbnailIndex =
            new Dictionary<string, LinkedListNode<AttachmentThumbnail>>(StringComparer.OrdinalIgnoreCase);

        internal static bool IsAttachmentImage(string extension)
        {
            switch (extension)
            {
                case ".png": case ".jpg": case ".jpeg": case ".gif": case ".bmp": case ".tif": case ".tiff": case ".webp":
                    return true;
                default: return false;
            }
        }

        private static string AttachmentFamily(string extension)
        {
            switch (extension)
            {
                case ".doc": case ".docx": case ".wps": return "文字文档";
                case ".pdf": return "PDF 文档";
                case ".xls": case ".xlsx": case ".et": case ".csv": return "表格";
                case ".ppt": case ".pptx": case ".dps": return "演示文稿";
                case ".txt": case ".md": case ".rtf": return "文本";
                case ".zip": case ".rar": case ".7z": return "压缩包";
                default: return IsAttachmentImage(extension) ? "图片" : "文件";
            }
        }

        private static Brush AttachmentColor(string family)
        {
            switch (family)
            {
                case "PDF 文档": return CreateBrush("#B42335");
                case "表格": return CreateBrush("#157347");
                case "演示文稿": return CreateBrush("#A74316");
                case "图片": return CreateBrush("#6941C6");
                case "文字文档": return CreateBrush("#2459B2");
                default: return CreateBrush("#475569");
            }
        }

        private static BitmapSource ReadAttachmentBitmap(string path, byte[] bytes, int decodeWidth)
        {
            if (bytes != null || decodeWidth > 300) return DecodeAttachmentBitmap(path, bytes, decodeWidth);
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists) return null;
                string key = decodeWidth + "|" + file.FullName;
                DateTime modified = file.LastWriteTimeUtc;
                long length = file.Length;
                LinkedListNode<AttachmentThumbnail> hit;
                if (ThumbnailIndex.TryGetValue(key, out hit))
                {
                    AttachmentThumbnails.Remove(hit);
                    if (hit.Value.Modified == modified && hit.Value.Length == length)
                    {
                        AttachmentThumbnails.AddFirst(hit);
                        return hit.Value.Image;
                    }
                    ThumbnailIndex.Remove(key);
                }
                var image = DecodeAttachmentBitmap(file.FullName, null, decodeWidth);
                ThumbnailIndex.Add(key, AttachmentThumbnails.AddFirst(new AttachmentThumbnail {
                    Key = key, Modified = modified, Length = length, Image = image
                }));
                if (AttachmentThumbnails.Count > ThumbnailLimit)
                {
                    ThumbnailIndex.Remove(AttachmentThumbnails.Last.Value.Key);
                    AttachmentThumbnails.RemoveLast();
                }
                return image;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
        }

        private static BitmapSource DecodeAttachmentBitmap(string path, byte[] bytes, int decodeWidth)
        {
            try
            {
                using (Stream stream = bytes == null ? (Stream)RequestFileDraft.OpenSource(path) : new MemoryStream(bytes, false))
                {
                    var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    if (decoder.Frames.Count == 0) return null;
                    var frame = decoder.Frames[0];
                    int width = frame.PixelWidth, height = frame.PixelHeight;
                    if (!CanPreviewImage(width, height)) return null;
                    stream.Position = 0;
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.StreamSource = stream;
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    if (width >= height && width > decodeWidth) image.DecodePixelWidth = decodeWidth;
                    if (height > width && height > decodeWidth) image.DecodePixelHeight = decodeWidth;
                    image.EndInit();
                    image.Freeze();
                    return image;
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (FormatException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (ArgumentException) { return null; }
            catch (System.Runtime.InteropServices.COMException error)
            {
                if (error.HResult == unchecked((int)0x8007000E)) Program.LogRuntimeFailure(error);
                return null;
            }
            catch (OutOfMemoryException error) { Program.LogRuntimeFailure(error); return null; }
        }

        private static bool CanPreviewImage(int width, int height)
        {
            return width > 0 && height > 0 && width <= 16384 && height <= 16384 &&
                (long)width * height <= 24000000;
        }

        private static void EnableAttachmentDrop(TextBox input, Func<bool> available, Func<IDataObject, int> attach)
        {
            input.AllowDrop = true;
            input.ToolTip = "把文件或图片拖到这里添加为附件";
            DragEventHandler showEffect = (sender, args) => {
                if (!IsAttachmentDrop(args.Data)) return;
                args.Effects = available() ? args.AllowedEffects & DragDropEffects.Copy : DragDropEffects.None;
                args.Handled = true;
            };
            input.AddHandler(DragDrop.PreviewDragEnterEvent, showEffect, true);
            input.AddHandler(DragDrop.PreviewDragOverEvent, showEffect, true);
            input.AddHandler(DragDrop.PreviewDropEvent, new DragEventHandler((sender, args) => {
                if (!IsAttachmentDrop(args.Data)) return;
                args.Effects = DragDropEffects.None;
                args.Handled = true;
                if (available() && (args.AllowedEffects & DragDropEffects.Copy) != 0 && attach(args.Data) > 0)
                    args.Effects = DragDropEffects.Copy;
            }), true);
        }

        private const string NamedAttachmentDragFormat = "DailyWorkDesk.LocalAttachmentDrag";

        private static bool IsAttachmentDrop(IDataObject data)
        {
            return data != null && (data.GetDataPresent(NamedAttachmentDragFormat, false) || data.GetDataPresent(DataFormats.FileDrop, false) ||
                data.GetDataPresent(DataFormats.Bitmap));
        }

        private static int AddAttachmentDrop(List<RequestFileDraft> attachments, IDataObject data, Action<string> notice)
        {
            try
            {
                if (data.GetDataPresent(NamedAttachmentDragFormat, false))
                {
                    var file = data.GetData(NamedAttachmentDragFormat, false) as RequestFileDraft;
                    if (file != null && !String.IsNullOrWhiteSpace(file.Name) && !String.IsNullOrWhiteSpace(file.SourcePath))
                        return AddLocalAttachments(attachments, new[] { new RequestFileDraft { Name = file.Name, SourcePath = file.SourcePath } }, notice);
                }
                else if (data.GetDataPresent(DataFormats.FileDrop, false))
                {
                    var paths = data.GetData(DataFormats.FileDrop, false) as string[];
                    if (paths != null && paths.Length > 0)
                        return AddLocalAttachments(attachments, paths.Select(path => new RequestFileDraft { SourcePath = path }), notice);
                }
                else
                {
                    var bitmap = data.GetData(DataFormats.Bitmap) as BitmapSource;
                    if (bitmap != null)
                    {
                        var draft = EncodeBitmapAttachment(bitmap, "拖入图片", notice);
                        if (draft == null) return 0;
                        attachments.Add(draft);
                        return 1;
                    }
                }
                notice("没有可添加的文件或图片。");
            }
            catch (System.Runtime.InteropServices.ExternalException error) { notice("暂时无法读取拖入的附件：" + error.Message); }
            catch (OutOfMemoryException error)
            {
                Program.LogRuntimeFailure(error);
                notice("内存不足，未添加这张图片。");
            }
            return 0;
        }

        private static int AddLocalAttachments(List<RequestFileDraft> attachments, IEnumerable<RequestFileDraft> files, Action<string> notice)
        {
            int missing = 0, added = 0;
            foreach (var file in files)
                if (!File.Exists(file.SourcePath)) missing++;
                else if (!attachments.Any(item => String.Equals(item.SourcePath, file.SourcePath, StringComparison.OrdinalIgnoreCase)))
                {
                    if (file.Name == null) file.Name = Path.GetFileName(file.SourcePath);
                    attachments.Add(file);
                    added++;
                }
            notice(missing == 0 ? null : "已跳过 " + missing + " 个目录或不可用文件。");
            return added;
        }

        private static void TrackAttachmentDrag(FrameworkElement source, Action<MouseEventArgs> begin)
        {
            Point? start = null;
            source.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs args) { start = args.GetPosition(source); };
            source.PreviewMouseLeftButtonUp += delegate { start = null; };
            source.LostMouseCapture += delegate { start = null; };
            source.PreviewMouseMove += delegate(object sender, MouseEventArgs args) {
                if (args.LeftButton != MouseButtonState.Pressed) start = null;
                if (!start.HasValue) return;
                Vector offset = args.GetPosition(source) - start.Value;
                if (Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                start = null;
                if (source.IsEnabled) begin(args);
            };
        }

        private static void EnableAttachmentDrag(FrameworkElement source, string path, byte[] bytes = null, Func<bool> available = null, string displayName = null)
        {
            TrackAttachmentDrag(source, args => {
                if (available != null && !available()) return;
                DataObject data;
                if (File.Exists(path)) data = AttachmentDragData(path, displayName);
                else if (bytes != null)
                {
                    var bitmap = DecodeAttachmentBitmap(null, bytes, Int32.MaxValue);
                    if (bitmap == null) return;
                    data = new DataObject(DataFormats.Bitmap, bitmap);
                }
                else return;
                args.Handled = true;
                Mouse.Capture(null);
                DragDrop.DoDragDrop(source, data, DragDropEffects.Copy);
            });
        }

        private static DataObject AttachmentDragData(string path, string displayName)
        {
            if (String.IsNullOrWhiteSpace(displayName))
                return new DataObject(DataFormats.FileDrop, new[] { path });
            return new DataObject(NamedAttachmentDragFormat, new RequestFileDraft { SourcePath = path, Name = displayName });
        }

        private static Expander DeferredDetail(object header, Func<UIElement> build)
        {
            var detail = new Expander { Header = header };
            detail.Expanded += (sender, args) => {
                if (ReferenceEquals(args.OriginalSource, detail) && detail.Content == null)
                    detail.Content = build();
            };
            detail.Collapsed += (sender, args) => {
                if (ReferenceEquals(args.OriginalSource, detail)) detail.Content = null;
            };
            return detail;
        }

        private UIElement BuildWorkbenchAttachment(string name, string path, byte[] bytes, Action remove)
        {
            string ext = (Path.GetExtension(name) ?? "").ToLowerInvariant();
            string family = AttachmentFamily(ext);
            bool image = IsAttachmentImage(ext);
            var thumbnail = image ? ReadAttachmentBitmap(path, bytes, 300) : null;
            var tile = new Grid();
            var card = new Border { Width = thumbnail == null ? 194 : 174, Background = CreateBrush("#F8FAFC"),
                BorderBrush = CreateBrush("#D8E1EC"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9),
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 7, 6), ToolTip = name, Child = tile };
            var body = new StackPanel { Margin = new Thickness(6) };
            tile.Children.Add(body);
            if (thumbnail != null)
            {
                var graphic = new Image { Source = thumbnail, Stretch = Stretch.Uniform, Height = 65 };
                var view = new Button { Content = graphic, Padding = new Thickness(1), Background = Brushes.White,
                    BorderBrush = CreateBrush("#E2E8F0"), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 4) };
                AutomationProperties.SetName(view, "预览图片 " + name);
                view.Click += delegate { ShowAttachmentPreview(name, path, bytes, Window.GetWindow(view)); };
                EnableAttachmentDrag(view, path, bytes);
                body.Children.Add(view);
            }
            var details = new DockPanel { LastChildFill = true };
            var suffix = new TextBlock { Text = ext.Length <= 7 ? ext.TrimStart('.').ToUpperInvariant() : "文件",
                Foreground = AttachmentColor(family), FontSize = 9.5, FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(1, 0, 6, 0) };
            if (suffix.Text.Length == 0) suffix.Text = "文件";
            DockPanel.SetDock(suffix, Dock.Left);
            details.Children.Add(suffix);
            var nameLabel = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = CreateBrush("#17263D"), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, remove != null && thumbnail == null ? 22 : 1, 0) };
            details.Children.Add(nameLabel);
            if (path != null || bytes != null) EnableAttachmentDrag(nameLabel, path, bytes);
            body.Children.Add(details);
            if (thumbnail == null)
                body.Children.Add(new TextBlock { Text = family, FontSize = 10.5, Foreground = CreateBrush("#64748B"), Margin = new Thickness(1, 2, 0, 0) });
            if (remove != null)
            {
                var close = MakeActionButton("×", "#FFFFFF", "#475569", "#CBD5E1");
                close.HorizontalAlignment = HorizontalAlignment.Right;
                close.VerticalAlignment = VerticalAlignment.Top;
                close.Height = 21;
                close.Width = 21;
                close.Margin = new Thickness(0, 2, 2, 0);
                close.Padding = new Thickness(0);
                close.ToolTip = "移除此附件";
                AutomationProperties.SetName(close, "移除附件 " + name);
                close.Click += delegate { remove(); };
                tile.Children.Add(close);
            }
            return card;
        }

        private void ShowAttachmentPreview(string name, string path, byte[] bytes, Window owner = null)
        {
            var bitmap = ReadAttachmentBitmap(path, bytes, 1800);
            if (bitmap == null) { ShowBanner("这张图片暂时无法预览。", true); return; }
            var image = new Image { Source = bitmap, Stretch = Stretch.Uniform, Margin = new Thickness(10) };
            owner = owner ?? this;
            var dialog = new Window { Owner = owner, Title = name, Content = image, Background = Brushes.White,
                Width = Math.Min(950, owner.ActualWidth), Height = Math.Min(650, owner.ActualHeight),
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            dialog.ShowDialog();
        }

        private UIElement BuildSavedAttachments(string directory, System.Collections.Generic.IEnumerable<RequestAttachment> attachments)
        {
            var list = new WrapPanel();
            foreach (var item in attachments)
            {
                string key = item.StorageKey.Replace('/', Path.DirectorySeparatorChar);
                string path = Path.Combine(directory, Path.GetFileName(key));
                list.Children.Add(BuildWorkbenchAttachment(item.Name, path, null, null));
            }
            return list;
        }
    }
}
