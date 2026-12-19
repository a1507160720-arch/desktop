using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FileEntry=DailyWorkDesk.TaskKnowledge.KnowledgeFile;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private sealed partial class KnowledgeBrowser
        {
            private void Render()
            {
                int token=++renderId;
                debounce.Stop();
                preview.ScrollToTop();
                content.Children.Clear();
                result.Text="";
                EnableControls();
                preview.Visibility=editing?Visibility.Collapsed:Visibility.Visible;
                editor.Visibility=editing?Visibility.Visible:Visibility.Collapsed;
                visual.Background=CreateBrush(editing?Panel:Blue);
                source.Background=CreateBrush(editing?Blue:Panel);
                if(current==null){
                    Empty();
                    return;
                }
                if(editing){
                    caption.Text=Historical?"源文件 · 只读":"源文件 · 编辑";
                    result.Text="UTF-8";
                    return;
                }
                var format=KnowledgeFormats.Format(current.Name);
                caption.Text=format+" 预览";
                if(KnowledgeFormats.Text(current.Name)){
                    RenderText(editor.Text,format);
                }else{
                    RenderFile(current,token,0);
                }
            }

            private void Empty()
            {
                bool empty=items.Length==0;
                caption.Text=empty?"为当前群建立知识库":"未选择文件";
                content.Children.Add(Paragraph(empty?"将常用文档、术语表和写作规则放在这里。更新会保留旧版，不影响群聊原附件。":
                    "请尝试切换分类、清空搜索，或从列表选择其他文件。"));
                var options=new WrapPanel();
                Action<string,Action> choice=(text,action)=>{
                    var b=ActionButton(text,options.Children.Count==0);
                    b.Margin=new Thickness(0,10,9,0);b.Click+=delegate{Guard(action);};options.Children.Add(b);
                };
                if(!empty)choice("显示全部文件",()=>Refresh(null,true));
                choice("导入本地文件",ChooseLocal);
                choice("从群聊文件添加",ChooseGroup);
                choice("新建文档",NewText);
                content.Children.Add(options);
            }

            private static TextBlock Paragraph(string value,bool strong=false)
            {
                var text=Label(value,strong?14:13,strong?Ink:"#DAE4F7");
                text.TextWrapping=TextWrapping.Wrap;text.TextTrimming=TextTrimming.None;
                text.LineHeight=22;text.Margin=new Thickness(0,10,0,1);
                if(strong)text.FontWeight=FontWeights.SemiBold;
                return text;
            }

            private static UIElement Row(string key,string detail,string badge,string old)
            {
                var entry=new StackPanel{Margin=new Thickness(0,13,0,13)};
                var first=new WrapPanel();
                var title=Paragraph(key,true);title.Margin=new Thickness(0,0,12,0);
                first.Children.Add(title);
                if(!String.IsNullOrWhiteSpace(badge))first.Children.Add(Tag(badge,3));
                if(!String.IsNullOrWhiteSpace(old))first.Children.Add(Tag("停用词  "+old,4));
                entry.Children.Add(first);
                if(!String.IsNullOrWhiteSpace(detail)){
                    var note=Paragraph(detail);note.Margin=new Thickness(0,5,0,0);entry.Children.Add(note);
                }
                return new Border{Child=entry,BorderThickness=new Thickness(0,0,0,1),BorderBrush=CreateBrush(Line)};
            }

            private void Fill<T>(T[] rows,Func<T,UIElement> create)
            {
                if(rows.Length==0){
                    content.Children.Add(Paragraph(String.IsNullOrWhiteSpace(find.Text)?
                        "暂无可预览的内容。":"当前预览没有匹配内容。"));
                    return;
                }
                int next=0;
                var more=ActionButton("");
                more.HorizontalAlignment=HorizontalAlignment.Left;
                more.Margin=new Thickness(0,12,0,4);
                Action append=()=>{
                    content.Children.Remove(more);
                    int stop=Math.Min(rows.Length,next+45);
                    while(next<stop)content.Children.Add(create(rows[next++]));
                    if(next<rows.Length){
                        more.Content="加载更多  ·  余 "+(rows.Length-next)+" 条";
                        content.Children.Add(more);
                    }
                };
                more.Click+=delegate{append();};
                append();
            }

            private void RenderText(string text,string format)
            {
                var query=find.Text.Trim();
                Func<string,bool> match=s=>query.Length==0 || (s??"").IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0;
                var kindName=KnowledgeFormats.Kind(current.Name);
                if(kindName=="术语表"){
                    var terms=TaskKnowledge.ReadTerms(text);
                    var hits=terms.Where(t=>match(t.Key)||match(t.Old)||match(t.Note)).ToArray();
                    caption.Text="术语表预览  ·  共 "+terms.Length+" 条词条";
                    if(query.Length>0)result.Text="匹配 "+hits.Length+" 条";
                    Fill(hits,t=>Row(t.Key,t.Note,"规范词",t.Old));
                    return;
                }
                if(kindName=="硬规则" || format=="CSV"){
                    try{
                        var rows=kindName=="硬规则"?TaskKnowledge.MarkdownRows(text).ToArray():TaskKnowledge.CsvRows(text);
                        if(rows.Length!=0){
                            var fields=rows[0];
                            var hits=rows.Skip(1).Where(r=>r.Any(cell=>match(cell))).ToArray();
                            caption.Text=(kindName=="硬规则"?"硬规则":"CSV")+" 预览  ·  共 "+(rows.Length-1)+" 条";
                            if(query.Length>0)result.Text="匹配 "+hits.Length+" 条";
                            Fill(hits,r=>kindName=="硬规则" && r.Length==2 ? Row(r[1],"","替换为",r[0]) :
                                Row(r.FirstOrDefault()??"",String.Join("\n",r.Skip(1).Select((s,i)=>
                                    (i+1<fields.Length?fields[i+1]:"第 "+(i+2)+" 列")+"    "+s)),fields.FirstOrDefault(),null));
                            return;
                        }
                    }catch(Microsoft.VisualBasic.FileIO.MalformedLineException){caption.Text="CSV 格式待核对 · 原文预览";}
                }
                var lines=text.Split(new[]{'\n','\r'},StringSplitOptions.RemoveEmptyEntries).Where(match).ToArray();
                if(query.Length>0)result.Text="匹配 "+lines.Length+" 行";
                Fill(lines,line=>{
                    var trimmed=line.TrimStart();
                    bool header=format=="Markdown" && trimmed.StartsWith("#");
                    return Paragraph(header?trimmed.TrimStart('#',' '):line,header);
                });
            }

            private async void RenderFile(FileEntry entry,int token,int page)
            {
                var format=KnowledgeFormats.Format(entry.Name);
                content.Children.Clear();
                preview.ScrollToTop();
                content.Children.Add(Paragraph("正在打开预览…"));
                try{
                    var bytes=await Task.Run(()=>kb.VerifyVersion(work,entry));
                    if(token!=renderId || closed)return;
                    if(format!="图片" && format!="PDF"){
                        var text=await Task.Run(()=>KnowledgePreview.OfficeText(entry.Name,bytes));
                        if(token!=renderId || closed)return;
                        caption.Text=format+(format=="Excel"?" · 单表内容预览":" · 文本预览");
                        content.Children.Clear();
                        RenderText(text,format);
                        return;
                    }
                    int pages=0;
                    if(format=="PDF"){
                        var rendered=await Task.Run(()=>KnowledgePreview.PdfPageImage(bytes,page));
                        if(token!=renderId || closed)return;
                        pages=rendered.Item2;bytes=rendered.Item1;
                    }
                    var bitmap=await Task.Run(()=>DecodeAttachmentBitmap(null,bytes,1440));
                    if(token!=renderId || closed)return;
                    if(bitmap==null)throw new InvalidDataException("图像尺寸或编码不支持预览。");
                    content.Children.Clear();
                    if(pages>0){
                        var nav=new WrapPanel{Margin=new Thickness(0,9,0,0)};
                        var back=ActionButton("上一页");var forward=ActionButton("下一页");
                        back.Margin=new Thickness(0,0,6,0);back.IsEnabled=page>0;forward.IsEnabled=page+1<pages;
                        back.Click+=delegate{RenderFile(entry,++renderId,page-1);};
                        forward.Click+=delegate{RenderFile(entry,++renderId,page+1);};
                        nav.Children.Add(back);nav.Children.Add(forward);
                        content.Children.Add(nav);
                        result.Text="第 "+(page+1)+" / "+pages+" 页";
                    }
                    content.Children.Add(new Image{Source=bitmap,Stretch=Stretch.Uniform,StretchDirection=StretchDirection.DownOnly,
                        Margin=new Thickness(0,12,0,0)});
                }catch(Exception ex){
                    if(token!=renderId || closed)return;
                    content.Children.Clear();
                    content.Children.Add(Paragraph("预览无法打开。"+ex.Message));
                    Tell("请检查文件，必要时用「更新文件」选择可读版本。",true);
                }
            }
        }
    }
}
