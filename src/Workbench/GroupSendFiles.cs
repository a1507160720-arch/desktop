using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace DailyWorkDesk
{
    // During undo only read the selected sources. After release, validate and seal every
    // attachment before creating a post. Each route then copies from the same open snapshot.
    internal sealed class GroupSendFiles : IDisposable
    {
        private sealed class Source
        {
            internal readonly RequestFileDraft Draft;
            private readonly DateTime modified;
            private readonly long length;
            private byte[] digest;

            internal Source(RequestFileDraft item)
            {
                Draft=new RequestFileDraft { Name=item.Name,SourcePath=item.SourcePath,PinnedDigest=item.PinnedDigest,
                    ImageBytes=item.ImageBytes==null ? null : (byte[])item.ImageBytes.Clone() };
                if (Draft.PinnedDigest!=null && Draft.ImageBytes!=null) throw Changed();
                if (Draft.ImageBytes!=null) return;
                var file=new FileInfo(Draft.SourcePath);
                length=file.Length;
                modified=file.LastWriteTimeUtc;
            }

            private void Check(long bytes)
            {
                if (bytes!=length || File.GetLastWriteTimeUtc(Draft.SourcePath)!=modified)
                    throw Changed();
            }

            private IOException Changed()
            {
                return new IOException("附件「"+Draft.Name+"」已变化，请核对文件后重新发送。");
            }

            private byte[] Read(Stream source,Stream copy,CancellationToken token)
            {
                using (var hash=SHA256.Create()) {
                    Check(source.Length);
                    var block=new byte[81920];
                    int count;
                    while ((count=source.Read(block,0,block.Length))!=0) {
                        token.ThrowIfCancellationRequested();
                        if (copy!=null) copy.Write(block,0,count);
                        hash.TransformBlock(block,0,count,block,0);
                    }
                    Check(source.Position);
                    hash.TransformFinalBlock(block,0,0);
                    return hash.Hash;
                }
            }

            internal FileStream OpenForCheck()
            {
                return Draft.ImageBytes==null ? RequestFileDraft.OpenSource(Draft.SourcePath) : null;
            }

            internal void Identify(Stream source,CancellationToken token)
            {
                if (source==null) return;
                var value=Read(source,null,token);
                if (Draft.PinnedDigest!=null && !String.Equals(BitConverter.ToString(value).Replace("-",""),Draft.PinnedDigest,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("知识附件「"+Draft.Name+"」的副本已修改。请移除后从知识库重新添加，或先更新知识库版本。");
                digest=value;
            }

            internal void Seal(string directory)
            {
                if (Draft.ImageBytes!=null) return;
                if (digest==null || Draft.GroupSnapshot!=null) throw new InvalidOperationException("请重新确认附件。");
                var path=Path.Combine(directory,".group-"+Guid.NewGuid().ToString("N")+".tmp");
                var file=new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,81920,
                    FileOptions.DeleteOnClose | FileOptions.SequentialScan);
                Draft.GroupSnapshot=file;
                using (var input=OpenForCheck())
                    if (!Read(input,file,CancellationToken.None).SequenceEqual(digest)) throw Changed();
                file.Flush();
                Check(file.Length);
            }
        }

        private readonly Source[] sources;
        internal GroupSendFiles(IEnumerable<RequestFileDraft> files)
        {
            sources=files.Select(f=>new Source(f)).ToArray();
        }

        internal bool Matches(IList<RequestFileDraft> drafts)
        {
            if (drafts.Count!=sources.Length) return false;
            for (int i=0;i<drafts.Count;i++) {
                var live=drafts[i];
                var saved=sources[i].Draft;
                if (live.Name!=saved.Name || live.SourcePath!=saved.SourcePath || live.PinnedDigest!=saved.PinnedDigest ||
                    (live.ImageBytes==null)!=(saved.ImageBytes==null) ||
                    (live.ImageBytes!=null && !live.ImageBytes.SequenceEqual(saved.ImageBytes))) return false;
            }
            return true;
        }

        internal int Count { get { return sources.Length; } }

        internal async Task IdentifyAsync(CancellationToken token)
        {
            if (sources.Length==0) return;
            // Pin the entire selection before reading even the first file, so replacing a
            // later path cannot silently switch the version being fingerprinted.
            var inputs=new FileStream[sources.Length];
            try {
                for (int i=0;i<sources.Length;i++) inputs[i]=sources[i].OpenForCheck();
                await Task.Run(()=>{
                    for (int i=0;i<sources.Length;i++) {
                        token.ThrowIfCancellationRequested();
                        sources[i].Identify(inputs[i],token);
                    }
                },token).ConfigureAwait(false);
            } finally {
                foreach (var file in inputs) if (file!=null) file.Dispose();
            }
        }

        internal RequestFileDraft[] Seal(string directory)
        {
            foreach (var source in sources) source.Seal(directory);
            return sources.Select(s=>s.Draft).ToArray();
        }

        public void Dispose()
        {
            foreach (var source in sources) if (source.Draft.GroupSnapshot!=null) source.Draft.GroupSnapshot.Dispose();
        }
    }
}
