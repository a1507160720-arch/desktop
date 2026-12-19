using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    // A reusable role contains no work ID, target, join state, thread ID or delivery instructions.
    internal interface IBotTemplates
    {
        BotTemplateSet Read();
        BotTemplateSet Save(BotTemplateSet shown, string name, string duties);
        BotTemplateSet Remove(BotTemplateSet shown, string id);
    }

    internal sealed class BotRoleTemplate
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Duties { get; set; }

        internal bool IsPersonal { get { return Id != null && Id.StartsWith("user-",StringComparison.Ordinal); } }
        internal bool Blank { get { return Id == "blank"; } }
        public override string ToString()
        {
            if (Blank) return String.IsNullOrEmpty(Name) ? "从空白开始" : Name;
            if (Id!=null && Id.StartsWith("draft-",StringComparison.Ordinal)) return "临时草稿 · "+Name;
            return (IsPersonal ? "我的 · " : "") + Name;
        }
    }

    internal sealed class BotTemplateSet
    {
        public int Version { get; set; }
        public string Revision { get; set; }
        public BotRoleTemplate[] Personal { get; set; }
        internal IEnumerable<BotRoleTemplate> Choices()
        {
            yield return new BotRoleTemplate { Id="blank", Name="", Duties="" };
            foreach (var item in Personal) yield return item;
            yield return new BotRoleTemplate { Id="research", Name="资料研究员", Duties="围绕交办的问题查找一手资料，标明出处与日期，区分已核实的事实和待核实的线索。" };
            yield return new BotRoleTemplate { Id="editor", Name="写作编辑", Duties="保留原意和数据，梳理论证顺序，精简重复表达。列出主要改动和需要作者确认的地方。" };
            yield return new BotRoleTemplate { Id="terms", Name="术语审校员", Duties="以本工作术语表为准，核对术语、缩写和上下文是否一致。逐项给出原句位置、建议用词和依据。" };
            yield return new BotRoleTemplate { Id="data", Name="数据核查员", Duties="核对原始来源、样本量、分母和统计口径，定位前后矛盾。缺少依据时标记待核实，不推算缺失值。" };
            yield return new BotRoleTemplate { Id="code", Name="代码审查员", Duties="只读检查代码改动，优先定位会引起数据丢失、错误投递和回归的问题。给出文件位置、触发步骤和验证建议。" };
        }

        internal static BotTemplateSet Empty()
        {
            return new BotTemplateSet { Version=1, Personal=new BotRoleTemplate[0] };
        }
    }

    internal sealed class WorkBotTemplates : IBotTemplates
    {
        private readonly string path;
        internal WorkBotTemplates(string directory)
        {
            path=Path.Combine(directory,"bot-role-templates-v1.json");
        }

        public BotTemplateSet Read()
        {
            string json;
            try { json=File.ReadAllText(path,Encoding.UTF8); }
            catch (FileNotFoundException) { return BotTemplateSet.Empty(); }
            catch (DirectoryNotFoundException) { return BotTemplateSet.Empty(); }
            BotTemplateSet set;
            try { set=new JavaScriptSerializer().Deserialize<BotTemplateSet>(json); }
            catch (ArgumentException e) { throw new InvalidDataException("个人模板文件格式有误。",e); }
            catch (InvalidOperationException e) { throw new InvalidDataException("个人模板文件格式有误。",e); }
            if (set==null || set.Version!=1 || set.Personal==null || !Regex.IsMatch(set.Revision ?? "", @"\A[a-f0-9]{32}\z"))
                throw new InvalidDataException("个人模板格式或版本无法识别。");
            var ids=new HashSet<string>();
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in set.Personal)
            {
                if (item==null || !Regex.IsMatch(item.Id ?? "",@"\Auser-[a-f0-9]{32}\z") || !ids.Add(item.Id) || !names.Add(item.Name))
                    throw new InvalidDataException("个人模板名称或编号重复。");
                WorkBots.ValidateDraft("Codex",item.Name,item.Duties ?? "",new string[0]);
            }
            return set;
        }

        public BotTemplateSet Save(BotTemplateSet shown,string name,string duties)
        {
            name=(name ?? "").Trim();
            duties=(duties ?? "").Trim();
            WorkBots.ValidateDraft("Codex",name,duties,new string[0]);
            return Change(shown, rows => {
                var match=rows.SingleOrDefault(t=>String.Equals(t.Name,name,StringComparison.OrdinalIgnoreCase));
                if (match!=null) rows.Remove(match);
                rows.Insert(0,new BotRoleTemplate { Id=match==null ? "user-"+Guid.NewGuid().ToString("N") : match.Id,
                    Name=name, Duties=duties });
            });
        }

        public BotTemplateSet Remove(BotTemplateSet shown,string id)
        {
            return Change(shown, rows => {
                if (rows.RemoveAll(t=>t.Id==id)!=1) throw new InvalidDataException("只能移除已保存的个人模板。");
            });
        }

        private BotTemplateSet Change(BotTemplateSet shown, Action<List<BotRoleTemplate>> change)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (File.Open(path+".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None))
            {
                var current=Read();
                if (shown==null || current.Revision!=shown.Revision) throw new InvalidDataException("模板已变更，请重新打开后核对。");
                var rows=current.Personal.ToList();
                change(rows);
                var next=new BotTemplateSet { Version=1, Revision=Guid.NewGuid().ToString("N"), Personal=rows.ToArray() };
                var temp=path+"."+next.Revision+".tmp";
                try {
                    File.WriteAllText(temp,new JavaScriptSerializer().Serialize(next),new UTF8Encoding(false));
                    if (current.Revision==null) File.Move(temp,path);
                    else File.Replace(temp,path,path+".bak");
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
                var saved=Read();
                if (saved.Revision!=next.Revision) throw new IOException("模板写入后未核实，请重新打开。");
                return saved;
            }
        }
    }
}
