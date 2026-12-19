using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace DailyWorkDesk
{
    internal sealed partial class TaskKnowledge
    {
        private string ReferenceShelf(string work) { return CheckDir(Path.Combine(Scope(work),"references-v1")); }
        private string ShelfFor(string work,string name)
        {
            return KnowledgeFormats.Text(name) ? FileShelf(work) : ReferenceShelf(work);
        }
        private static string DigestBytes(byte[] bytes)
        {
            using(var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
        }
        private static byte[] ReadBytes(string path,int limit)
        {
            using(var source=RequestFileDraft.OpenSource(CheckFile(path))){
                var modified=File.GetLastWriteTimeUtc(path);
                if(source.Length<=0 || source.Length>limit)
                    throw new InvalidDataException("文件为空或过大，单个文件最多 "+KnowledgeFormats.Size(limit)+"。");
                var data=new byte[(int)source.Length];
                int n=0;
                while(n<data.Length){
                    int read=source.Read(data,n,data.Length-n);
                    if(read==0)throw new EndOfStreamException("读取时文件已变化，请重新选择。");
                    n+=read;
                }
                if(source.Length!=data.Length || File.GetLastWriteTimeUtc(path)!=modified)
                    throw new IOException("文件正在保存，请稍后再试。");
                return data;
            }
        }

        private static string TextBody(byte[] bytes)
        {
            var text=Utf8.GetString(bytes);
            return text.StartsWith("\uFEFF",StringComparison.Ordinal) ? text.Substring(1) : text;
        }
        internal static string ReadWorkingText(string path) { return TextBody(ReadBytes(path,MaxSnapshotBytes)); }

        private static void WriteNewBlob(string path,byte[] bytes)
        {
            var part=Path.Combine(Path.GetDirectoryName(path),".kb-"+Guid.NewGuid().ToString("N")+".tmp");
            try {
                using(var stream=new FileStream(part,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    stream.Write(bytes,0,bytes.Length);
                    stream.Flush(true);
                }
                File.Move(part,path);
            } finally { if(File.Exists(part)) File.Delete(part); }
        }

        private static KnowledgeFile[] ReadShelf(string shelf)
        {
            string index=FileManifest(shelf);
            return File.Exists(index) ? ReadSet(index).Files : new KnowledgeFile[0];
        }

        // The expected version belongs to the selected destination, not the source's basename.
        private KnowledgeFile CommitVersion(string work,string name,byte[] bytes,int expected)
        {
            string id=FileKey(name);
            bool reference=!KnowledgeFormats.Text(name);
            if(!reference)KnowledgeFiles(work);
            string shelf=ShelfFor(work,name);
            Directory.CreateDirectory(shelf);
            using(var gate=new FileStream(CheckFile(Path.Combine(shelf,"edit.lock")),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None)){
                var entries=ReadShelf(shelf).ToList();
                var old=entries.SingleOrDefault(x=>x.Id==id);
                if((old==null?0:old.Version)!=expected)
                    throw new InvalidDataException(expected==0?"已存在同名文件，请选中它后用「更新文件」。":"文件已更新，未覆盖新版。请刷新后重试。");
                if(old==null && entries.Count>=KnowledgeFormats.MaxFiles)
                    throw new InvalidDataException("当前分区文件已达上限，未写入新文件。");
                string digest=DigestBytes(bytes);
                if(old!=null){
                    if(old.Digest==digest){ ReadVerifiedBytes(shelf,old);return old; }
                    ReadVerifiedBytes(shelf,old);
                    if(!reference)GuardWorkingCopy(work,old,digest);
                }
                var next=new KnowledgeFile { Id=id,Name=old==null ? name : old.Name,Version=checked(expected+1),Digest=digest };
                Directory.CreateDirectory(CheckDir(Path.Combine(shelf,id)));
                var blob=FileBlob(shelf,next);
                bool fresh=!File.Exists(blob);
                if(fresh) WriteNewBlob(blob,bytes);
                else if(DigestBytes(ReadBytes(blob,bytes.Length))!=digest)throw new IOException("下一版本文件已存在，已保留，请核对。");
                try {
                    if(old==null)entries.Add(next);else entries[entries.IndexOf(old)]=next;
                    PublishSet(shelf,new FileVersionSet{Files=entries.ToArray()},reference);
                    return next;
                } catch {
                    if(fresh && !ReadShelf(shelf).Any(x=>x.Id==id && x.Version==next.Version))File.Delete(blob);
                    throw;
                }
            }
        }

        private void GuardWorkingCopy(string work,KnowledgeFile old,string incoming)
        {
            var folder=CheckDir(Path.Combine(FileShelf(work),"edit-"+old.Id));
            var path=CheckFile(Path.Combine(folder,old.Name));
            if(!File.Exists(path))return;
            var marker=WorkingMarker(folder,old);
            int baseline;
            if(!File.Exists(marker) || !Int32.TryParse(FileText(marker,32),out baseline))
                throw new InvalidDataException("本地编辑副本缺少基准版本，已保留原件，请先核对。");
            var prior=baseline==old.Version ? old : KnowledgeVersions(work,old).FirstOrDefault(x=>x.Version==baseline);
            var digest=Hash(ReadWorkingText(path));
            if(prior==null || (digest!=prior.Digest && (baseline!=old.Version || digest!=incoming)))
                throw new InvalidDataException("本地有尚未同步的编辑，未覆盖。请先核对本地副本。");
        }

        internal KnowledgeFile ImportKnowledgeFile(string work,string name,string source,int expected)
        {
            FileKey(name);
            if(!Path.IsPathRooted(source) || new Uri(Path.GetFullPath(source)).IsUnc)
                throw new InvalidDataException("请选择本机文件。");
            if(KnowledgeFormats.Text(name))return SaveKnowledgeFile(work,name,ReadWorkingText(source),expected);
            var data=ReadBytes(source,KnowledgeFormats.ReferenceBytes);
            KnowledgePreview.Validate(name,data);
            return CommitVersion(work,name,data,expected);
        }
        private static byte[] ReadVerifiedBytes(string shelf,KnowledgeFile f)
        {
            var data=ReadBytes(FileBlob(shelf,f),KnowledgeFormats.Text(f.Name)?MaxSnapshotBytes:KnowledgeFormats.ReferenceBytes);
            if(DigestBytes(data)!=f.Digest)throw new InvalidDataException("文件摘要不一致，未使用该版本。");
            return data;
        }
        internal byte[] VerifyVersion(string work,KnowledgeFile f)
        {
            if(f==null || FileKey(f.Name)!=f.Id)throw new InvalidDataException("文件标识无效。");
            var shelf=ShelfFor(work,f.Name);
            var latest=ReadSet(FileManifest(shelf)).Files.SingleOrDefault(x=>x.Id==f.Id);
            if(latest==null || latest.Name!=f.Name || latest.Version<f.Version)
                throw new InvalidDataException("此文件不属于当前任务。");
            var actual=latest.Version==f.Version ? latest : KnowledgeVersions(work,latest).SingleOrDefault(v=>v.Version==f.Version);
            if(actual==null || actual.Digest!=f.Digest)throw new InvalidDataException("此版本不属于当前任务。");
            return ReadVerifiedBytes(shelf,actual);
        }
        internal KnowledgeFile RestoreKnowledgeFile(string work,KnowledgeFile prior,int expected)
        {
            if(prior==null || prior.Version>=expected)throw new InvalidDataException("请选择较早的历史版本。");
            var bytes=VerifyVersion(work,prior);
            return KnowledgeFormats.Text(prior.Name)
                ? SaveKnowledgeFile(work,prior.Name,Utf8.GetString(bytes),expected)
                : CommitVersion(work,prior.Name,bytes,expected);
        }
        internal string OpenReferenceCopy(string work,KnowledgeFile file)
        {
            if(KnowledgeFormats.Text(file.Name))throw new InvalidDataException("文本请使用本地编辑副本。");
            var data=VerifyVersion(work,file);
            var shelf=ReferenceShelf(work);
            var folder=CheckDir(Path.Combine(shelf,"view-"+file.Id+"-"+file.Version));
            Directory.CreateDirectory(folder);
            var path=CheckFile(Path.Combine(folder,file.Name));
            if(!File.Exists(path))WriteNewBlob(path,data);
            if(DigestBytes(ReadBytes(path,KnowledgeFormats.ReferenceBytes))!=file.Digest)
                throw new InvalidDataException("预览副本已被修改，未覆盖。请先保留更改并通过「更新文件」发布。");
            return path;
        }

        // Read-only projection for the sidebar and CLI. Switching groups must not migrate legacy snapshots.
        internal void MigrateExistingSnapshot(string work)
        {
            if(!File.Exists(FileManifest(FileShelf(work))) && Active(Scope(work))!=null)KnowledgeFiles(work);
        }

        internal KnowledgeItem[] Library(string work,bool withText)
        {
            return ReadShelf(FileShelf(work)).Concat(ReadShelf(ReferenceShelf(work)))
                .Select(file=>Describe(work,file,withText)).OrderByDescending(x=>x.Updated)
                .ThenBy(x=>x.File.Name,StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        internal KnowledgeItem Describe(string work,KnowledgeFile file,bool withText)
        {
            var item=new KnowledgeItem { File=file,Kind=KnowledgeFormats.Kind(file.Name),Format=KnowledgeFormats.Format(file.Name) };
            try {
                var shelf=ShelfFor(work,file.Name);
                var path=FileBlob(shelf,file);
                var info=new FileInfo(path);
                item.Bytes=info.Length;
                item.Updated=info.LastWriteTime;
                if(withText && KnowledgeFormats.Text(file.Name))item.Text=ReadFileVersion(shelf,file);
            } catch(Exception ex) {
                if(!(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException || ex is DecoderFallbackException))throw;
                item.Issue=ex.Message;
            }
            return item;
        }

        internal object LibraryStatus(string work)
        {
            var rows=Library(work,false);
            return new { WorkId=work, HasFileIndex=File.Exists(FileManifest(FileShelf(work))),
                Files=rows.Select(x=>new { FileId=x.File.Id,x.File.Name,x.File.Version,x.File.Digest,
                    x.Kind,x.Format,x.Bytes,UpdatedAt=x.Updated==DateTime.MinValue?null:x.Updated.ToString("o"),x.Issue }).ToArray() };
        }
    }
}
