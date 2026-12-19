using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

namespace DailyWorkDesk
{
    internal sealed partial class TaskKnowledge
    {
        internal const string TermsName = "核心术语表.md";
        internal const string RulesName = "写作硬规则.md";

        internal sealed class KnowledgeFile
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public int Version { get; set; }
            public string Digest { get; set; }
        }
        internal sealed class FileVersionSet
        {
            public KnowledgeFile[] Files { get; set; }
        }
        internal sealed class TermCard
        {
            internal string Key, Old, Note, LookupKey;
        }

        private static string FileKey(string name)
        {
            if (!KnowledgeFormats.Supported(name))
                throw new InvalidDataException("文件名或格式无效。支持 Markdown、CSV、TXT、PDF、Office 文档和 PNG/JPG。");
            return Hash(name.ToUpperInvariant()).Substring(0,24);
        }

        private string FileShelf(string work) { return CheckDir(Path.Combine(Scope(work),"files-v2")); }
        private static string FileManifest(string shelf) { return CheckFile(Path.Combine(shelf,"index.json")); }
        private static FileVersionSet ReadSet(string file)
        {
            return ParseSet(FileText(CheckFile(file),MaxSnapshotBytes));
        }
        private static FileVersionSet ParseSet(string json)
        {
            var set=Json().Deserialize<FileVersionSet>(json);
            if(set==null || set.Files==null || set.Files.Length>KnowledgeFormats.MaxFiles ||
                set.Files.Any(f=>f==null || f.Version<1 || !HashId.IsMatch(f.Digest??"") || f.Id!=FileKey(f.Name)) ||
                set.Files.Select(f=>f.Id).Distinct().Count()!=set.Files.Length)
                throw new InvalidDataException("知识库文件索引无效。");
            return set;
        }
        private static string FileBlob(string shelf, KnowledgeFile f)
        {
            if(f==null || f.Id!=FileKey(f.Name) || f.Version<1 || !HashId.IsMatch(f.Digest??""))
                throw new InvalidDataException("知识文件的标识、版本或摘要无效。");
            var dir=CheckDir(Path.Combine(shelf,f.Id));
            return CheckFile(Path.Combine(dir,"v"+f.Version+Path.GetExtension(f.Name).ToLowerInvariant()));
        }
        private static string ReadFileVersion(string shelf, KnowledgeFile f)
        {
            var file=FileBlob(shelf,f);
            if(new FileInfo(file).Length>MaxSnapshotBytes)throw new InvalidDataException("知识文件过长。");
            var bytes=File.ReadAllBytes(file);
            if(bytes.Length>MaxSnapshotBytes)throw new InvalidDataException("知识文件过长。");
            var text=Utf8.GetString(bytes);
            if(Hash(text)!=f.Digest)throw new InvalidDataException("知识文件的版本校验失败。");
            return text;
        }
        internal string ReadKnowledgeFile(string work,KnowledgeFile f)
        {
            if(!KnowledgeFormats.Text(f.Name)) throw new InvalidDataException("此格式请使用文档预览。");
            return ReadFileVersion(FileShelf(work),f);
        }
        internal KnowledgeFile[] KnowledgeVersions(string work,KnowledgeFile f)
        {
            var shelf=ShelfFor(work,f.Name);var latest=ReadSet(FileManifest(shelf)).Files.Single(x=>x.Id==f.Id);
            var versions=new Dictionary<int,KnowledgeFile>();
            versions.Add(latest.Version,latest);
            foreach(var history in Directory.EnumerateFiles(shelf,"index-*.json")){
                string digest=Path.GetFileNameWithoutExtension(history).Substring(6);
                if(!HashId.IsMatch(digest))continue;
                string json=FileText(CheckFile(history),MaxSnapshotBytes);
                if(Hash(json)!=digest)throw new InvalidDataException("知识版本索引校验失败。");
                var entry=ParseSet(json).Files.SingleOrDefault(x=>x.Id==f.Id);
                if(entry==null || entry.Version>=latest.Version)continue;
                KnowledgeFile known;
                if(versions.TryGetValue(entry.Version,out known) && known.Digest!=entry.Digest)
                    throw new InvalidDataException("同一知识版本存在多个摘要，请核对历史索引。");
                versions[entry.Version]=entry;
            }
            return versions.Values.OrderByDescending(x=>x.Version).ToArray();
        }
        private static string Esc(string s)
        { return (s??"").Replace("\\","\\\\").Replace("|","\\|").Replace("\r\n","<br>").Replace("\n","<br>").Replace("\r","<br>"); }

        internal static IEnumerable<string[]> MarkdownRows(string text)
        {
            foreach(var line in Regex.Split(text??"", "\\r?\\n")){
                var row=line.Trim();
                if(row.Length<2 || !row.StartsWith("|") || !row.EndsWith("|"))continue;
                row=row.Substring(1,row.Length-2);
                var values=new List<string>();var cur=new StringBuilder();
                for(int i=0;i<row.Length;i++){
                    char c=row[i];
                    if(c=='\\' && i+1<row.Length && (row[i+1]=='\\'||row[i+1]=='|'))cur.Append(row[++i]);
                    else if(c=='|'){values.Add(cur.ToString().Trim().Replace("<br>","\n"));cur.Clear();}
                    else cur.Append(c);
                }
                values.Add(cur.ToString().Trim().Replace("<br>","\n"));
                if(values.All(x=>Regex.IsMatch(x,@"^:?-{2,}:?$")))continue;
                yield return values.ToArray();
            }
        }

        internal static TermCard[] ReadTerms(string text)
        {
            var rows=MarkdownRows(text).ToArray();
            if(rows.Length==0)return new TermCard[0];
            int term=Array.FindIndex(rows[0],x=>x=="规范词"||x.Contains("规范术语")||x=="推荐用语"||x=="规范表述");
            if(term<0)return new TermCard[0];
            int old=Array.FindIndex(rows[0],x=>x.Contains("停用")||x.Contains("旧称")||x.Contains("旧术语")||x.Contains("旧用词"));
            int note=Array.FindIndex(rows[0],x=>x.Contains("说明")||x.Contains("定义")||x.Contains("口径"));
            return rows.Skip(1).Where(r=>r.Length>term && r[term]!="").Select(r=>new TermCard{
                Key=r[term], Old=old>=0 && old<r.Length?r[old]:"",
                LookupKey=old>=0 && rows[0][old]=="原稿旧用词" && old<r.Length?r[old]:null,
                Note=note>=0 && note<r.Length?r[note]:""

            }).ToArray();
        }

        private static string TermValue(TermCard item)
        {
            return !String.IsNullOrWhiteSpace(item.LookupKey) ? item.Key+"；"+item.Note :
                String.IsNullOrWhiteSpace(item.Note)?item.Key:item.Note;
        }
        private static bool SameLegacyGlossary(string text,Dictionary<string,string> facts)
        {
            var terms=ReadTerms(text);
            return terms.Length==facts.Count && terms.Select(t=>t.LookupKey??t.Key).Distinct(StringComparer.Ordinal).Count()==facts.Count &&
                terms.All(t=>{string value;return facts.TryGetValue(t.LookupKey??t.Key,out value)&&value==TermValue(t);});
        }

        internal static string[][] CsvRows(string text)
        {
            using(var reader=new StringReader(text))
            using(var parser=new TextFieldParser(reader)){
                parser.TextFieldType=FieldType.Delimited;parser.SetDelimiters(",");parser.HasFieldsEnclosedInQuotes=true;
                var rows=new List<string[]>();
                while(!parser.EndOfData)rows.Add(parser.ReadFields());
                return rows.ToArray();
            }
        }

        private Snapshot Project(string shelf,FileVersionSet set)
        {
            var facts=new Dictionary<string,string>(StringComparer.Ordinal);
            var rules=new List<Rule>();
            var docs=new List<Document>();
            foreach(var f in set.Files){
                string body=ReadFileVersion(shelf,f);
                if(f.Name.Equals(TermsName,StringComparison.OrdinalIgnoreCase)){
                    foreach(var item in ReadTerms(body)){
                        var key=String.IsNullOrWhiteSpace(item.LookupKey)?item.Key:item.LookupKey;
                        var note=TermValue(item);
                        if(facts.ContainsKey(key))throw new InvalidDataException("核心术语表存在重复检索词："+key);
                        facts.Add(key,note);
                    }
                    var header=MarkdownRows(body).FirstOrDefault();
                    if(header==null||!header.Any(x=>x=="规范词"||x.Contains("规范术语")||x=="推荐用语"||x=="规范表述"))
                        throw new InvalidDataException("核心术语表需包含「规范词」表头。");
                }
                if(f.Name.Equals(RulesName,StringComparison.OrdinalIgnoreCase)){
                    var rows=MarkdownRows(body).ToArray();
                    if(rows.Length==0 || rows[0].Length!=2 || rows[0][0]!="停用词" || rows[0][1]!="改为")
                        throw new InvalidDataException("写作硬规则需保留「停用词 | 改为」表头。");
                    var seen=new HashSet<string>(StringComparer.Ordinal);
                    foreach(var row in rows.Skip(1)){
                        if(row.Length!=2 || String.IsNullOrWhiteSpace(row[0]) || String.IsNullOrWhiteSpace(row[1]) || row[0]==row[1] || !seen.Add(row[0]))
                            throw new InvalidDataException("写作硬规则有无效或重复的替换项。");
                        rules.Add(new Rule{Id=Hash(row[0]).Substring(0,24),Literal=row[0],Replacement=row[1]});
                    }
                }
                docs.Add(new Document{Id=f.Id,Title=f.Name,Text=body});
            }
            return new Snapshot{SchemaVersion=1,Facts=facts,Rules=rules.ToArray(),Documents=docs.ToArray()};
        }

        internal KnowledgeFile[] KnowledgeFiles(string work)
        {
            string shelf=FileShelf(work);
            var index=FileManifest(shelf);
            if(File.Exists(index))return ReadSet(index).Files;
            Directory.CreateDirectory(shelf);
            using(var legacy=new FileStream(CheckFile(Path.Combine(Scope(work),"write.lock")),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
            using(var gate=new FileStream(CheckFile(Path.Combine(shelf,"edit.lock")),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None)){
                if(File.Exists(index))return ReadSet(index).Files;
                string version;var old=Edit(work,out version);
                var entries=new List<KnowledgeFile>();
                var candidates=old.Facts.Count==0?new Document[0]:old.Documents.Where(d=>SameLegacyGlossary(d.Text,old.Facts)).ToArray();
                var canonical=candidates.Length==1?candidates[0]:null;
                if(canonical!=null)Seed(shelf,entries,TermsName,canonical.Text);
                else if(old.Facts.Count!=0){
                    var knownOld=old.Documents.SelectMany(d=>ReadTerms(d.Text)).Where(t=>!String.IsNullOrWhiteSpace(t.Old))
                        .GroupBy(t=>t.Key,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.Select(t=>t.Old).Distinct(StringComparer.Ordinal).ToArray(),StringComparer.Ordinal);
                    Seed(shelf,entries,TermsName,"# 核心术语表\n\n| 规范词 | 停用词 | 说明 |\n| --- | --- | --- |\n"+
                        String.Join("\n",old.Facts.Select(x=>{
                            string[] aliases;
                            string alias=knownOld.TryGetValue(x.Key,out aliases)&&aliases.Length==1?aliases[0]:"";
                            return "| "+Esc(x.Key)+" | "+Esc(alias)+" | "+Esc(x.Value)+" |";
                        }))+"\n");
                }
                if(old.Rules.Length!=0)
                    Seed(shelf,entries,RulesName,"# 写作硬规则\n\n| 停用词 | 改为 |\n| --- | --- |\n"+
                      String.Join("\n",old.Rules.Select(x=>"| "+Esc(x.Literal)+" | "+Esc(x.Replacement)+" |"))+"\n");
                foreach(var doc in old.Documents){
                    if(doc==canonical)continue;
                    string clean=new string(doc.Title.Select(c=>Path.GetInvalidFileNameChars().Contains(c)?'_':c).Take(78).ToArray()).Trim().TrimEnd('.');
                    if(clean=="")clean="参考文档";
                    string candidate=clean.EndsWith(".md",StringComparison.OrdinalIgnoreCase)||clean.EndsWith(".txt",StringComparison.OrdinalIgnoreCase)?clean:clean+".md";
                    if(entries.Any(f=>String.Equals(f.Name,candidate,StringComparison.OrdinalIgnoreCase)) ||
                       candidate.Equals(TermsName,StringComparison.OrdinalIgnoreCase) || candidate.Equals(RulesName,StringComparison.OrdinalIgnoreCase))
                        candidate=Path.GetFileNameWithoutExtension(candidate)+"-"+doc.Id.Substring(0,Math.Min(8,doc.Id.Length))+Path.GetExtension(candidate);
                    try{FileKey(candidate);}catch(InvalidDataException){candidate="参考-"+Hash(doc.Id).Substring(0,12)+".md";}
                    Seed(shelf,entries,candidate,doc.Text);
                }
                PublishSet(shelf,new FileVersionSet{Files=entries.ToArray()});
                return entries.ToArray();
            }
        }
        private static void Seed(string shelf,List<KnowledgeFile> entries,string name,string body)
        {
            var f=new KnowledgeFile{Id=FileKey(name),Name=name,Version=1,Digest=Hash(body)};
            Directory.CreateDirectory(CheckDir(Path.Combine(shelf,f.Id)));
            var path=FileBlob(shelf,f);
            if(!File.Exists(path))AtomicWrite(path,body,false);
            else if(ReadFileVersion(shelf,f)!=body)throw new IOException("已有不同的文件版本，未覆盖。");
            entries.Add(f);
        }
        private void PublishSet(string shelf,FileVersionSet set,bool reference=false)
        {
            if(set.Files.Length>KnowledgeFormats.MaxFiles)throw new InvalidDataException("当前分区文件已达上限，未写入新文件。");
            if(set.Files.Any(f=>KnowledgeFormats.Text(f.Name)==reference))throw new InvalidDataException("文件类型与知识库分区不匹配。");
            if(!reference)Project(shelf,set);
            string json=Json().Serialize(set);
            ParseSet(json);
            // Archive only committed states. An unsuccessful replacement must never publish a phantom version.
            var index=FileManifest(shelf);
            if(File.Exists(index)){
                string previous=FileText(index,MaxSnapshotBytes);
                var history=CheckFile(Path.Combine(shelf,"index-"+Hash(previous)+".json"));
                if(!File.Exists(history))AtomicWrite(history,previous,false);
                else if(FileText(history,MaxSnapshotBytes)!=previous)throw new InvalidDataException("旧版索引校验失败，未更新。");
            }
            AtomicWrite(index,json,File.Exists(index));
        }
        internal KnowledgeFile SaveKnowledgeFile(string work,string name,string body,int expected)
        {
            if(!KnowledgeFormats.Text(name))throw new InvalidDataException("仅支持编辑 Markdown、CSV 或 TXT 正文。");
            if(String.IsNullOrWhiteSpace(body)||Utf8.GetByteCount(body)>MaxSnapshotBytes||body.IndexOf('\0')>=0)
                throw new InvalidDataException("文件为空、过长或包含无效字符。");
            if(Path.GetExtension(name).Equals(".csv",StringComparison.OrdinalIgnoreCase)){
                try {CsvRows(body);}
                catch(Microsoft.VisualBasic.FileIO.MalformedLineException ex){
                    throw new InvalidDataException("CSV 第 "+ex.LineNumber+" 行的引号或分隔符有误，未写入。",ex);
                }
            }
            return CommitVersion(work,name,Utf8.GetBytes(body),expected);
        }
        internal RequestFileDraft PinKnowledgeAttachment(string work,KnowledgeFile f)
        {
            var bytes=VerifyVersion(work,f);
            // Dragging a draft to an editor must never expose the version store itself.
            var exports=CheckDir(Path.Combine(Scope(work),"attachment-exports"));
            var folder=CheckDir(Path.Combine(exports,f.Id+"-"+f.Version));
            Directory.CreateDirectory(folder);
            var path=CheckFile(Path.Combine(folder,f.Name));
            if(File.Exists(path) && (new FileInfo(path).Length!=bytes.Length || DigestBytes(ReadBytes(path,bytes.Length))!=f.Digest)){
                // Preserve the user's edits to an earlier export when reattaching the same version.
                folder=CheckDir(Path.Combine(exports,Guid.NewGuid().ToString("N")));
                Directory.CreateDirectory(folder);
                path=CheckFile(Path.Combine(folder,f.Name));
            }
            if(!File.Exists(path)) WriteNewBlob(path,bytes);
            return new RequestFileDraft{Name=f.Name,SourcePath=path,PinnedDigest=f.Digest};
        }
        internal string OpenKnowledgeWorkingCopy(string work, KnowledgeFile f)
        {
            var b=ReadKnowledgeFile(work,f);var shelf=FileShelf(work);
            var folder=CheckDir(Path.Combine(shelf,"edit-"+f.Id));Directory.CreateDirectory(folder);
            var path=CheckFile(Path.Combine(folder,f.Name));
            var marker=WorkingMarker(folder,f);
            if(File.Exists(path)&&File.Exists(marker)){
                int sourceVersion;
                if(!Int32.TryParse(FileText(marker,32),out sourceVersion))throw new InvalidDataException("本地编辑副本的版本记录无效。");
                if(sourceVersion!=f.Version){
                    var prior=KnowledgeVersions(work,f).Single(x=>x.Version==sourceVersion);
                    if(FileText(path,MaxSnapshotBytes)!=ReadKnowledgeFile(work,prior))
                        throw new InvalidDataException("本地副本有尚未同步的编辑；不会覆盖它。");
                }
            }
            else if(File.Exists(path))throw new InvalidDataException("已存在编辑副本，缺少基准版本；未被覆盖。");
            if(!File.Exists(path)||FileText(marker,32)!=f.Version.ToString()){
                AtomicWrite(path,b,File.Exists(path));AtomicWrite(marker,f.Version.ToString(),File.Exists(marker));
            }
            return path;
        }

        internal IEnumerable<Tuple<KnowledgeFile,string>> KnowledgeWorkingCopies(string work)
        {
            var shelf=FileShelf(work);
            foreach(var f in ReadShelf(shelf)){
                var folder=CheckDir(Path.Combine(shelf,"edit-"+f.Id));
                var marker=WorkingMarker(folder,f);var path=CheckFile(Path.Combine(folder,f.Name));
                int baseVersion;
                if(!File.Exists(path)||!File.Exists(marker)||!Int32.TryParse(FileText(marker,32),out baseVersion))continue;
                var known=baseVersion==f.Version?f:KnowledgeVersions(work,f).FirstOrDefault(v=>v.Version==baseVersion);
                if(known!=null)yield return Tuple.Create(known,path);
            }
        }
        internal void AdvanceKnowledgeWorkingCopy(string work,KnowledgeFile file)
        {
            var marker=WorkingMarker(CheckDir(Path.Combine(FileShelf(work),"edit-"+file.Id)),file);
            AtomicWrite(marker,file.Version.ToString(),true);
        }

        private static string WorkingMarker(string folder, KnowledgeFile file)
        {
            return CheckFile(Path.Combine(folder,String.Equals(file.Name,"base.txt",StringComparison.OrdinalIgnoreCase)
                ? ".dwd-base-version" : "base.txt"));
        }

        private bool TryFileProjection(string work,string expected,out string version,out Snapshot snapshot)
        {
            version=null;snapshot=null;
            var shelf=FileShelf(work);var index=FileManifest(shelf);
            if(!File.Exists(index))return false;
            var json=FileText(index,MaxSnapshotBytes);
            version=Hash(json);
            if(expected!=null&&version!=expected){
                if(!HashId.IsMatch(expected))throw new InvalidDataException("知识版本号无效。");
                index=CheckFile(Path.Combine(shelf,"index-"+expected+".json"));
                if(!File.Exists(index))return false;
                if(Hash(FileText(index,MaxSnapshotBytes))!=expected)throw new InvalidDataException("知识版本索引校验失败。");
                version=expected;
            }
            if(index!=FileManifest(shelf))json=FileText(index,MaxSnapshotBytes);
            snapshot=Project(shelf,ParseSet(json));
            return true;
        }
    }
}
