using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace DailyWorkDesk
{
    internal static class KnowledgePreview
    {
        private const int MaxDocumentCharacters=4*1024*1024;
        private const int PreviewLength=24000;

        private static string EntryName(string format)
        {
            return format=="Word" ? "word/document.xml" : format=="Excel" ? "xl/workbook.xml" : "ppt/presentation.xml";
        }
        internal static void Validate(string name,byte[] data)
        {
            var format=KnowledgeFormats.Format(name);
            if(format=="PDF"){
                if(!Encoding.ASCII.GetString(data,0,Math.Min(1024,data.Length)).Contains("%PDF-"))
                    throw new InvalidDataException("没有找到 PDF 文件头。");
            } else if(format=="图片"){
                bool png=Path.GetExtension(name).Equals(".png",StringComparison.OrdinalIgnoreCase);
                byte[] header=png ? new byte[]{137,80,78,71,13,10,26,10}:new byte[]{255,216,255};
                if(!data.Take(header.Length).SequenceEqual(header)) throw new InvalidDataException("图片格式与扩展名不一致。");
            } else {
                using(var archive=new ZipArchive(new MemoryStream(data,false),ZipArchiveMode.Read)){
                    if(archive.GetEntry(EntryName(format))==null || archive.GetEntry("[Content_Types].xml")==null ||
                        archive.Entries.Any(x=>x.FullName.EndsWith("vbaProject.bin",StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("请使用格式匹配且不含宏的 Office 文件。");
                }
            }
        }

        // Never invoke Office or resolve external relationships for previews.
        private static XmlDocument Part(ZipArchiveEntry part)
        {
            if(part==null || part.Length>MaxDocumentCharacters)throw new InvalidDataException("此部分过大或不存在，请用本地应用查看。");
            var options=new XmlReaderSettings { DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=MaxDocumentCharacters };
            var xml=new XmlDocument { XmlResolver=null };
            using(var stream=part.Open())
            using(var reader=XmlReader.Create(stream,options))xml.Load(reader);
            return xml;
        }
        private static string Runs(XmlNode n)
        {
            return String.Concat(n.SelectNodes(".//*[local-name()='t']").Cast<XmlNode>().Select(x=>x.InnerText));
        }
        internal static string OfficeText(string name,byte[] data)
        {
            var format=KnowledgeFormats.Format(name);
            var text=new StringBuilder();
            using(var zip=new ZipArchive(new MemoryStream(data,false),ZipArchiveMode.Read)){
                if(format=="Excel"){
                    var shared=zip.GetEntry("xl/sharedStrings.xml");
                    var strings=shared==null ? new List<string>() :
                        Part(shared).SelectNodes("//*[local-name()='si']").Cast<XmlNode>().Select(Runs).ToList();
                    var sheet=zip.Entries.Where(x=>x.FullName.StartsWith("xl/worksheets/sheet",StringComparison.Ordinal)
                        && x.FullName.EndsWith(".xml",StringComparison.Ordinal)).OrderBy(x=>x.FullName.Length).ThenBy(x=>x.FullName).FirstOrDefault();
                    foreach(XmlNode row in Part(sheet).SelectNodes("//*[local-name()='row']")){
                        foreach(XmlElement cell in row.SelectNodes("./*[local-name()='c']")){
                            var value=cell.SelectSingleNode("./*[local-name()='v']");
                            var field=value==null ? Runs(cell) : value.InnerText;
                            int i;
                            if(cell.GetAttribute("t")=="s" && Int32.TryParse(field,out i) && i>=0 && i<strings.Count)field=strings[i];
                            text.Append(field).Append('\t');
                            if(text.Length>=PreviewLength)break;
                        }
                        text.AppendLine();
                        if(text.Length>=PreviewLength)break;
                    }
                } else {
                    var entries=format=="Word" ? new[]{zip.GetEntry("word/document.xml")} :
                        zip.Entries.Where(x=>x.FullName.StartsWith("ppt/slides/slide",StringComparison.Ordinal) && x.FullName.EndsWith(".xml",StringComparison.Ordinal))
                            .OrderBy(x=>x.FullName.Length).ThenBy(x=>x.FullName).Take(20).ToArray();
                    foreach(var entry in entries){
                        foreach(XmlNode p in Part(entry).SelectNodes("//*[local-name()='p']")){
                            var line=Runs(p);
                            if(!String.IsNullOrWhiteSpace(line))text.AppendLine(line);
                            if(text.Length>=PreviewLength)break;
                        }
                        if(text.Length>=PreviewLength)break;
                        text.AppendLine();
                    }
                }
            }
            if(text.Length>PreviewLength)text.Length=PreviewLength;
            return text.ToString().Trim();
        }

        private static Task<T> ReadAsync<T>(IAsyncOperation<T> op)
        {
            var result=new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            op.Completed=(item,status)=>{
                try { result.TrySetResult(item.GetResults()); }
                catch(Exception ex) { result.TrySetException(ex); }
            };
            return result.Task;
        }
        private static Task RenderAsync(IAsyncAction op)
        {
            var result=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            op.Completed=(item,status)=>{
                try { item.GetResults(); result.TrySetResult(true); }
                catch(Exception ex) { result.TrySetException(ex); }
            };
            return result.Task;
        }

        internal static async Task<Tuple<byte[],int>> PdfPageImage(byte[] bytes,int page)
        {
            using(var data=new InMemoryRandomAccessStream()){
                using(var writer=new DataWriter(data)){
                    writer.WriteBytes(bytes);
                    await ReadAsync<uint>(writer.StoreAsync()).ConfigureAwait(false);
                    writer.DetachStream();
                }
                data.Seek(0);
                var pdf=await ReadAsync(PdfDocument.LoadFromStreamAsync(data)).ConfigureAwait(false);
                if(page<0 || page>=pdf.PageCount)throw new InvalidDataException("页码无效。");
                using(var p=pdf.GetPage((uint)page))
                using(var target=new InMemoryRandomAccessStream()){
                    var opts=new PdfPageRenderOptions();
                    if(p.Size.Width>=p.Size.Height)opts.DestinationWidth=1440;else opts.DestinationHeight=1600;
                    await RenderAsync(p.RenderToStreamAsync(target,opts)).ConfigureAwait(false);
                    if(target.Size>KnowledgeFormats.ReferenceBytes)throw new InvalidDataException("此页尺寸超出预览限制。");
                    target.Seek(0);
                    var image=new byte[(int)target.Size];
                    using(var reader=new DataReader(target)){
                        await ReadAsync<uint>(reader.LoadAsync((uint)image.Length)).ConfigureAwait(false);
                        reader.ReadBytes(image);
                    }
                    return Tuple.Create(image,checked((int)pdf.PageCount));
                }
            }
        }
    }
}
