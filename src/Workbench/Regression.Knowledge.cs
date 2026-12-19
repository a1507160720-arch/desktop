using System;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    internal static partial class Regression
    {
        private static void RejectLibrary(Action test,string label)
        {
            try{test();}
            catch(InvalidDataException){return;}
            catch(IOException){return;}
            throw new InvalidOperationException("Expected blocked operation: "+label);
        }
        private static byte[] OfficeSample(string main,string part,string body)
        {
            using(var file=new MemoryStream()){
                using(var zip=new ZipArchive(file,ZipArchiveMode.Create,true)){
                    Action<string,string> add=(key,value)=>{
                        using(var s=zip.CreateEntry(key).Open())
                        using(var w=new StreamWriter(s))w.Write(value);
                    };
                    add("[Content_Types].xml","<Types/>");
                    if(main!=part)add(main,"<document/>");
                    add(part,body);
                }
                return file.ToArray();
            }
        }
        private static byte[] TinyPdf()
        {
            var b=new StringBuilder("%PDF-1.4\n");
            var records=new[]{ "1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj",
                "2 0 obj << /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] >> endobj",
                "3 0 obj << /Type /Page /Parent 2 0 R /MediaBox [0 0 150 200] /Resources << >> >> endobj",
                "4 0 obj << /Type /Page /Parent 2 0 R /MediaBox [0 0 220 200] /Resources << >> >> endobj"};
            var index=new StringBuilder("xref\n0 5\n0000000000 65535 f \n");
            foreach(var r in records){index.Append(b.Length.ToString("D10")).Append(" 00000 n \n");b.Append(r).Append("\n");}
            int offset=b.Length;
            return Encoding.ASCII.GetBytes(b.Append(index).Append("trailer << /Root 1 0 R /Size 5 >>\nstartxref\n").Append(offset).Append("\n%%EOF\n").ToString());
        }

        private static int RunKnowledgeLibrary()
        {
            var data=Path.Combine(Root,"library-"+Guid.NewGuid().ToString("N"),"data");
            var store=new WorkStore(data);
            store.ImportEvent(Sample(0),null);
            store.ImportEvent(Sample(1),null);
            var keys=store.Read(WorkStore.Now.Date).Work.Select(x=>x.WorkId).Take(2).ToArray();
            var work=keys[0];var other=keys[1];var kb=new TaskKnowledge(data);
            kb.MigrateExistingSnapshot(work);
            Assert(!kb.KnowledgeWorkingCopies(work).Any(),"opening empty library keeps legacy import available");
            kb.Save(work,new TaskKnowledge.Snapshot{SchemaVersion=1,
                Facts=new Dictionary<string,string>{{"校对","核对交付文件、表格及编号的一致性。"}},
                Rules=new TaskKnowledge.Rule[0],Documents=new[]{new TaskKnowledge.Document{Id="note",Title="协作手册",Text="# 整理资料\n保留既有版本与来源。"}}
            },"-");
            Assert(kb.Library(work,false).Length==0,"read-only list leaves existing snapshots untouched");
            var terms=kb.KnowledgeFiles(work).Single(x=>x.Name==TaskKnowledge.TermsName);
            var draft=kb.PinKnowledgeAttachment(work,terms);
            var original=File.ReadAllText(draft.SourcePath);
            var text=KnowledgeFormats.NewText(terms.Name)+
                "| 任务群聊 | 群窗口 | 同一工作下的成员、消息和相关文件。 |\n"+
                "| 绑定对话 | | 每位队友使用独立的对话，回复归入对应的原帖。 |\n"+
                "| 知识文件 | 公用素材 | 属于当前任务，可查看历史版本。 |\n"+
                "| 管理员 | | 群内负责协调与跟进的 Dot。 |\n"+
                "| 群监控 | | 记录自动通知和执行回复，保留来源。 |\n"+
                "| 校对 | | 核对交付文件、表格及编号的一致性。 |\n";
            var newer=kb.SaveKnowledgeFile(work,terms.Name,text,1);
            var v3=kb.RestoreKnowledgeFile(work,terms,2);
            string epoch;
            Assert(v3.Version==3 && kb.Edit(work,out epoch).Facts.Count==1,"historical restore appends");
            newer=kb.RestoreKnowledgeFile(work,newer,3);
            Assert(kb.Edit(work,out epoch).Facts.Count==6 && kb.KnowledgeVersions(work,newer).Length==4,"projection and history after restart");
            RejectLibrary(()=>kb.SaveKnowledgeFile(work,terms.Name,text,1),"stale version");
            RejectLibrary(()=>kb.SaveKnowledgeFile(work,"../escape.md","a",0),"traversal");
            RejectLibrary(()=>kb.SaveKnowledgeFile(work,"nul.txt","a",0),"device");
            RejectLibrary(()=>kb.SaveKnowledgeFile(work,terms.Name,"|",4),"invalid table");
            RejectLibrary(()=>kb.SaveKnowledgeFile(work,"无效.csv","a,b\n\"oops",0),"bad CSV");
            Assert(kb.SaveKnowledgeFile(work,terms.Name,text,4).Version==4 && File.ReadAllText(draft.SourcePath)==original,"stable bytes and no duplicate version");
            var rules=kb.SaveKnowledgeFile(work,TaskKnowledge.RulesName,KnowledgeFormats.NewText(TaskKnowledge.RulesName)+"| 原稿 | 校样 |\n",0);
            var csv=kb.SaveKnowledgeFile(work,"目录.csv","名称,备注\n校验,\"A,B\"\n",0);
            Assert(TaskKnowledge.CsvRows(kb.ReadKnowledgeFile(work,csv))[1][1]=="A,B","quoted comma");
            var local=kb.SaveKnowledgeFile(other,"base.txt","一版",0);
            var edit=kb.OpenKnowledgeWorkingCopy(other,local);
            File.WriteAllText(edit,"外部编辑",new UTF8Encoding(false));
            RejectLibrary(()=>kb.SaveKnowledgeFile(other,local.Name,"另一个版本",1),"preserve editor copy");
            local=kb.SaveKnowledgeFile(other,local.Name,TaskKnowledge.ReadWorkingText(edit),1);
            kb.AdvanceKnowledgeWorkingCopy(other,local);
            Assert(File.ReadAllText(edit)=="外部编辑" && kb.KnowledgeWorkingCopies(other).Single().Item1.Version==2,"working base.txt migration");
            Assert(kb.Library(other,true).Length==1 && kb.Library(work,true).All(x=>x.File.Name!="base.txt"),"separate groups");
            RejectLibrary(()=>kb.PinKnowledgeAttachment(other,newer),"cross-group draft");
            var file=Path.Combine(data,"群聊原件.docx");
            var word=OfficeSample("word/document.xml","word/document.xml","<document><p><t>版本保留</t></p></document>");
            File.WriteAllBytes(file,word);
            var doc=kb.ImportKnowledgeFile(work,"任务说明.docx",file,0);
            var pinned=kb.PinKnowledgeAttachment(work,doc);
            var next=OfficeSample("word/document.xml","word/document.xml","<document><p><t>第二版</t></p></document>");
            File.WriteAllBytes(file,next);
            RejectLibrary(()=>kb.ImportKnowledgeFile(work,doc.Name,file,0),"same name without selection");
            var doc2=kb.ImportKnowledgeFile(work,doc.Name,file,1);
            Assert(kb.ImportKnowledgeFile(work,doc.Name,file,2).Version==2 && kb.KnowledgeVersions(work,doc2).Length==2,"reference history");
            Assert(File.ReadAllBytes(pinned.SourcePath).SequenceEqual(word) && File.ReadAllBytes(file).SequenceEqual(next),"preserve group source and prior draft");
            var changed=(byte[])word.Clone();changed[changed.Length-1]^=1;
            var modified=File.GetLastWriteTimeUtc(pinned.SourcePath);
            File.WriteAllBytes(pinned.SourcePath,changed);File.SetLastWriteTimeUtc(pinned.SourcePath,modified);
            Assert(kb.VerifyVersion(work,doc).SequenceEqual(word),"dragging the attachment never exposes the version store");
            RejectLibrary(()=>pinned.CopyTo(Stream.Null),"unverified draft may not bypass snapshot");
            using(var batch=new GroupSendFiles(new[]{pinned})){
                RejectLibrary(()=>batch.IdentifyAsync(System.Threading.CancellationToken.None).GetAwaiter().GetResult(),
                    "same-size edit to export before clicking send");
            }
            var repinned=kb.PinKnowledgeAttachment(work,doc);
            Assert(repinned.SourcePath!=pinned.SourcePath && File.ReadAllBytes(pinned.SourcePath).SequenceEqual(changed),"edited export preserved");
            using(var batch=new GroupSendFiles(new[]{repinned})){
                batch.IdentifyAsync(System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                var sealedDraft=batch.Seal(data).Single();
                File.WriteAllBytes(repinned.SourcePath,next);
                using(var copy=new MemoryStream()){
                    sealedDraft.CopyTo(copy);
                    Assert(copy.ToArray().SequenceEqual(word),"all recipients use sealed version");
                }
            }
            var doc3=kb.RestoreKnowledgeFile(work,doc,2);
            Assert(KnowledgePreview.OfficeText(doc.Name,kb.VerifyVersion(work,doc3)).Contains("版本保留"),"docx readback");
            RejectLibrary(()=>kb.PinKnowledgeAttachment(other,doc),"cross-group reference");
            var temp=kb.OpenReferenceCopy(work,doc3);File.WriteAllBytes(temp,next);
            RejectLibrary(()=>kb.OpenReferenceCopy(work,doc3),"edited external reference");
            Assert(kb.Edit(work,out epoch).Documents.All(x=>!x.Title.EndsWith(".docx")),"reference is not a text document");
            var excel=OfficeSample("xl/workbook.xml","xl/worksheets/sheet1.xml","<sheet><row><c><v>123</v></c></row></sheet>");
            var slides=OfficeSample("ppt/presentation.xml","ppt/slides/slide1.xml","<slide><p><t>开场</t></p></slide>");
            KnowledgePreview.Validate("表.xlsx",excel);KnowledgePreview.Validate("页.pptx",slides);
            Assert(KnowledgePreview.OfficeText("表.xlsx",excel).Contains("123") && KnowledgePreview.OfficeText("页.pptx",slides).Contains("开场"),"office previews");
            RejectLibrary(()=>kb.ImportKnowledgeFile(work,"错误.pdf",file,0),"corrupt PDF");
            RejectLibrary(()=>kb.ImportKnowledgeFile(work,"错误.xlsx",file,0),"mismatched office file");
            var pdf=TinyPdf();File.WriteAllBytes(Path.Combine(data,"示例.pdf"),pdf);
            kb.ImportKnowledgeFile(work,"示例.pdf",Path.Combine(data,"示例.pdf"),0);
            var render=Task.Run(()=>KnowledgePreview.PdfPageImage(pdf,1));
            Assert(render.Wait(10000) && render.Result.Item2==2 && render.Result.Item1.Length>50,"actual Windows PDF renderer");
            var image=Path.Combine(data,"图示.png");
            File.WriteAllBytes(image,render.Result.Item1);
            var png=kb.ImportKnowledgeFile(work,"图示.png",image,0);
            Assert(File.ReadAllBytes(kb.PinKnowledgeAttachment(work,png).SourcePath).SequenceEqual(render.Result.Item1),"image draft exact bytes");
            RejectLibrary(()=>kb.ImportKnowledgeFile(work,"图示.jpg",image,0),"disguised image");
            Console.WriteLine("PASS knowledge storage, migration, integrity, restoration, PDF and Office previews");
            using(var services=new AppServices(store,startPolling:false)){
                if(Application.Current==null)new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
                var window=new MainWindow(services);
                System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
                var before=services.Dispatch.Read().Count;
                window.CheckKnowledgeBrowser(kb,work,Root,Assert);
                window.CheckKnowledgeDrag(kb,other,work,Root,Assert);
                Assert(before==services.Dispatch.Read().Count,"no dispatch");
                window.Close();
            }
            Console.WriteLine("PASS library controls, scoped draft, filtering, version binding, layout and no live dispatch");
            return 0;
        }
    }

    public partial class MainWindow
    {
        internal static void CaptureContract(FrameworkElement surface,string path,int width,int height)
        {
            var size=new Size(width,height);
            surface.Measure(size);surface.Arrange(new Rect(size));surface.UpdateLayout();
            surface.Measure(size);surface.Arrange(new Rect(size));surface.UpdateLayout();
            var pixels=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
            pixels.Render(surface);var png=new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(pixels));
            using(var stream=File.Create(path))png.Save(stream);
        }
        internal void CheckKnowledgeBrowser(TaskKnowledge kb,string work,string output,Action<bool,string> expect)
        {
            var browser=new KnowledgeBrowser(this,"协作示例",kb,work,
                (entry,a,b)=>{throw new InvalidOperationException("unexpected send");},null,
                entry=>"尚未发送",new TaskGroupMember[0],()=>new TaskGroupFile[0]);
            var draft=browser.Check(output,expect);
            expect(draft!=null && draft.Name==TaskKnowledge.TermsName && File.ReadAllText(draft.SourcePath).Contains("群监控"),"pin current file");
        }
        private sealed partial class KnowledgeBrowser
        {
            private void AwaitPreview()
            {
                var loop=new DispatcherFrame();
                var deadline=DateTime.UtcNow.AddSeconds(12);
                var tick=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(20)};
                tick.Tick+=delegate{
                    if(!content.Children.OfType<TextBlock>().Any(b=>b.Text=="正在打开预览…") || DateTime.UtcNow>deadline)
                        loop.Continue=false;
                };
                tick.Start();Dispatcher.PushFrame(loop);tick.Stop();
            }

            internal RequestFileDraft Check(string output,Action<bool,string> expect)
            {
                var terms=kb.Library(work,false).Single(x=>x.Kind=="术语表").File;
                Start(-1,terms.Id);
                expect(current.Id==terms.Id && content.Children.Count==6 && !save.IsEnabled,"visual terminology view");
                var surface=(FrameworkElement)Window.Content;
                surface.Measure(new Size(1200,722));surface.Arrange(new Rect(0,0,1200,722));surface.UpdateLayout();
                files.ScrollToBottom();
                CaptureContract(surface,Path.Combine(output,"knowledge-preview.png"),1200,722);
                files.ScrollToBottom();
                CaptureContract(surface,Path.Combine(output,"knowledge-compact.png"),802,566);
                search.Text="不匹配的字串";
                expect(current==null && !send.IsEnabled,"empty filter disables prior version");
                search.Text="任务说明";expect(current!=null && current.Name=="任务说明.docx" && !source.IsEnabled,"document selection");
                AwaitPreview();
                expect(content.Children.OfType<TextBlock>().Any(b=>b.Text=="版本保留"),"rendered Word document");
                search.Text="示例.pdf";AwaitPreview();
                expect(content.Children.OfType<Image>().Any() && result.Text=="第 1 / 2 页","rendered PDF");
                content.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().Last().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                AwaitPreview();
                expect(content.Children.OfType<Image>().Any() && result.Text=="第 2 / 2 页","next PDF page");
                search.Text="图示.png";AwaitPreview();
                expect(content.Children.OfType<Image>().Any() && result.Text=="","rendered PNG");
                search.Text="示例.pdf";
                search.Clear();Filter(terms.Id);
                expect(content.Children.Count==6,"switch clears prior asynchronous preview");
                find.Text="公用素材";Render();expect(content.Children.Count==1,"search by old term");
                find.Clear();Render();
                var selected=items.Single(x=>x.File.Id==terms.Id);
                Select(selected,kb.KnowledgeVersions(work,terms).Last());
                expect(Historical && restore.IsEnabled && editor.IsReadOnly && !update.IsEnabled,"read-only history");
                Select(selected,terms);
                source.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var old=editor.Text;
                editor.AppendText("\n| 新增 | | 描述 |\n");
                expect(Dirty && !side.IsEnabled && save.IsEnabled,"unsaved state guard");
                visual.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                expect(content.Children.Count==7 && !editing && !send.IsEnabled,"live visual preview");
                editor.Text=old;
                return kb.PinKnowledgeAttachment(work,current);
            }
        }
    }
}
