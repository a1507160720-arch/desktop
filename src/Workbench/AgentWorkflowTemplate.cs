using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed class AgentWorkflowTemplate
    {
        private const int MaxFileBytes = 65536;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        public string Implementer { get; set; }
        public string Reviewer { get; set; }
        public string[] Tasks { get; set; }
        public string ImplementationInstructions { get; set; }
        public string ReviewInstructions { get; set; }
        public int IntervalMinutes { get; set; }
        public int MaxRevisions { get; set; }
        public bool ManualOnly { get; set; }

        internal UiReviewLoopPlan DraftFor(string workId)
        {
            return new UiReviewLoopPlan {
                WorkId = workId, Reviewer = Reviewer, Implementer = Implementer,
                Pages = Tasks == null ? null : (string[])Tasks.Clone(),
                ReviewInstructions = ReviewInstructions, ImplementationInstructions = ImplementationInstructions,
                IntervalMinutes = IntervalMinutes, MaxRevisions = MaxRevisions
            };
        }

        internal static AgentWorkflowTemplate Default()
        {
            return new AgentWorkflowTemplate {
                Implementer = "Dot", Reviewer = "WorkBuddy", IntervalMinutes = 30, MaxRevisions = 2,
                Tasks = new[] { "首个待办" },
                ImplementationInstructions = "按群聊原帖要求处理{{当前任务}}，提交可定位的交付物和核验依据。{{修改意见}}",
                ReviewInstructions = "核对{{当前任务}}的交付是否符合原帖要求。结合{{上轮回执}}给出结论和依据。"
            };
        }

        internal static AgentWorkflowTemplate Read(string directory)
        {
            var path = TemplatePath(directory);
            if (!File.Exists(path)) return Default();
            if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException("协作模板记录过大。");
            var template = new JavaScriptSerializer().Deserialize<AgentWorkflowTemplate>(File.ReadAllText(path, Utf8));
            if (template == null) throw new InvalidDataException("协作模板内容为空。");
            UiReviewLoop.ValidateTaskDefinition(template.DraftFor(null));
            return template;
        }

        internal void Save(string directory)
        {
            UiReviewLoop.ValidateTaskDefinition(DraftFor(null));
            Directory.CreateDirectory(directory);
            var path = TemplatePath(directory);
            var next = Path.Combine(directory, ".agent-workflow-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                var bytes = Utf8.GetBytes(new JavaScriptSerializer().Serialize(this));
                if (bytes.Length > MaxFileBytes) throw new InvalidDataException("协作模板内容过长。");
                using (var stream = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(next, path, null);
                else File.Move(next, path);
            }
            finally { if (File.Exists(next)) File.Delete(next); }
        }

        private static string TemplatePath(string directory)
        {
            return Path.Combine(directory, "agent-workflow-template-v1.json");
        }
    }
}
