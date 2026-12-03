using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed class DotWorkbenchDocument
    {
        public string ReplyId { get; set; }
        public string RecordedAt { get; set; }
        public bool ObservedOnly { get; set; }
        public string Requirement { get; set; }
        public string Summary { get; set; }
        public string StageEventId { get; set; }
        public CodexArtifact[] Artifacts { get; set; }
        public bool[] Available { get; set; }
    }

    internal sealed class DotWorkbenchWork
    {
        public string WorkId { get; set; }
        public string EventId { get; set; }
        public string CodexTarget { get; set; }
        public string CodexState { get; set; }
        public string CodexObservedAt { get; set; }
        public string GeminiTarget { get; set; }
        public string GeminiState { get; set; }
        public string GeminiObservedAt { get; set; }
        public bool Running { get; set; }
        public int? ProgressPercent { get; set; }
        public int CompletedMilestones { get; set; }
        public int? MilestoneTotal { get; set; }
        public DotWorkbenchDocument[] Documents { get; set; }
        public string CheckError { get; set; }
        public string GptEvidenceKey { get; set; }
        public string GptCheckedAt { get; set; }
        public string GptStatus { get; set; }
    }

    internal sealed class DotWorkbenchReport
    {
        public int Version { get; set; }
        public string CheckedAt { get; set; }
        public List<DotWorkbenchWork> Works { get; set; }
    }

    internal static class DotWorkbench
    {
        private static string PathFor(string directory) { return Path.Combine(directory, "dot-workbench.json"); }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024, RecursionLimit = 32 };
        }

        internal static string Revision(string directory)
        {
            var file = new FileInfo(PathFor(directory));
            return file.Exists ? file.Length + ":" + file.LastWriteTimeUtc.Ticks : null;
        }

        internal static DotWorkbenchReport Read(string directory)
        {
            var path = PathFor(directory);
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists || file.Length > 16 * 1024 * 1024) return null;
                var report = Serializer().Deserialize<DotWorkbenchReport>(File.ReadAllText(path, Encoding.UTF8));
                return report != null && report.Version == 1 && report.Works != null ? report : null;
            }
            catch (IOException) { return null; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        internal static TimeSpan UntilNextScan(string directory)
        {
            var report = new FileInfo(PathFor(directory));
            if (!report.Exists) return TimeSpan.Zero;
            var age = DateTime.UtcNow - report.LastWriteTimeUtc;
            var interval = TimeSpan.FromMinutes(10);
            return age < TimeSpan.Zero || age >= interval ? TimeSpan.Zero : interval - age;
        }

        internal static object Scan(WorkStore store, bool onlyIfDue = false, string reviewWorkId = null)
        {
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.DotWorkbench." + DispatchQueue.DotHash(store.DirectoryPath.ToUpperInvariant())))
            {
                bool entered;
                try { entered = gate.WaitOne(0); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered) return new { AlreadyRunning = true };
                try
                {
                    if (onlyIfDue && UntilNextScan(store.DirectoryPath) > TimeSpan.Zero)
                        return new { AlreadyCurrent = true };
                    return ScanLocked(store, reviewWorkId);
                }
                finally { gate.ReleaseMutex(); }
            }
        }

        private static object ScanLocked(WorkStore store, string reviewWorkId)
        {
            var coordination = new Coordination(store);
            var dispatch = new DispatchQueue(store);
            var conversation = new SharedConversation(store, coordination, dispatch);
            var worker = new ConversationWorker(store);
            var summary = store.Read(WorkStore.Now.Date);
            if (reviewWorkId != null && !summary.Work.Any(item => item.WorkId == reviewWorkId))
                throw new InvalidDataException("找不到要复核状态的工作。");
            var previous = Read(store.DirectoryPath);
            var priorChecks = previous == null ? new Dictionary<string, DotWorkbenchWork>() :
                previous.Works.GroupBy(row => row.WorkId).ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
            string model = ModelSettings.Read(store.DirectoryPath).Gpt;
            int reviewSlots = 6;
            var active = new HashSet<string>(coordination.ActiveWorkIds(), StringComparer.Ordinal);
            foreach (var item in dispatch.Read())
                if (item.WorkId != null && (item.State == "已转交" ||
                    (item.State == "处理中" && item.Destination != "Gemini" && item.Destination != "DeepSeek")))
                    active.Add(item.WorkId);

            var route = coordination.Route();
            var report = new DotWorkbenchReport {
                Version = 1, CheckedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture),
                Works = new List<DotWorkbenchWork>()
            };
            foreach (var item in summary.Work)
            {
                var stage = item;
                DotWorkbenchWork prior;
                priorChecks.TryGetValue(item.WorkId, out prior);
                if (reviewWorkId != null && reviewWorkId != item.WorkId && prior != null && prior.EventId == item.EventId)
                {
                    report.Works.Add(prior);
                    continue;
                }
                var result = new DotWorkbenchWork {
                    WorkId = item.WorkId, EventId = item.EventId, ProgressPercent = item.ProgressPercent,
                    MilestoneTotal = item.MilestoneTotal, Running = active.Contains(item.WorkId),
                    CompletedMilestones = item.Milestones == null ? 0 : item.Milestones.Count
                };
                if (prior != null && prior.EventId == item.EventId)
                {
                    result.GptEvidenceKey = prior.GptEvidenceKey;
                    result.GptCheckedAt = prior.GptCheckedAt;
                    result.GptStatus = prior.GptStatus;
                }
                report.Works.Add(result);
                if (reviewWorkId != null && reviewWorkId != item.WorkId) continue;
                try
                {
                    var contacts = WorkBindings.Describe(route, item).Contacts;
                    var codex = contacts.Single(contact => contact.Agent == "Codex");
                    var gemini = contacts.Single(contact => contact.Agent == "Gemini");
                    if (codex.Dedicated)
                    {
                        result.CodexTarget = codex.Target;
                        worker.RefreshCodexForDot(item.WorkId);
                        var source = conversation.Source(item.WorkId, "Codex");
                        if (source != null && source.Thread == codex.Target)
                        {
                            result.CodexObservedAt = source.ObservedAt;
                            result.CodexState = source.VerifiedCodexState ?? source.State;
                            result.Running |= source.VerifiedCodexState == "本轮生成中";
                        }
                    }
                    if (gemini.Dedicated)
                    {
                        result.GeminiTarget = gemini.Target;
                        var source = conversation.Source(item.WorkId, "Gemini");
                        if (source != null && source.Thread == gemini.Target)
                        {
                            result.GeminiState = source.State;
                            result.GeminiObservedAt = source.ObservedAt;
                            DateTimeOffset observed;
                            var now = WorkStore.Now;
                            result.Running |= source.State == "生成中" &&
                                SharedConversation.TryBeijingTime(source.ObservedAt, out observed) &&
                                observed <= now && now - observed <= TimeSpan.FromMinutes(10);
                        }
                    }
                    var projection = conversation.CodexOutputs(item.WorkId, summary.History[item.WorkId]);
                    result.CodexState = projection.State ?? result.CodexState;
                    result.Documents = DocumentsFor(store, projection);
                    if (result.Documents.Length != 0)
                    {
                        var latest = store.RecordDotDeliveries(item.WorkId, item.EventId, result.Documents);
                        if (latest != null) stage = latest;
                    }
                    ApplyStage(result, stage);
                    if (!store.IsDemo && codex.Dedicated && !result.Running && reviewSlots > 0 &&
                        (reviewWorkId == null || reviewWorkId == item.WorkId))
                    {
                        var evidence = WorkStatusReview.Read(stage, conversation.Source(item.WorkId, "Codex"), codex.Target);
                        if (evidence != null && evidence.Key != result.GptEvidenceKey)
                        {
                            reviewSlots--;
                            try
                            {
                                var decision = WorkStatusReview.Judge(stage, evidence, model);
                                var bound = coordination.CodexRouteFor(item.WorkId);
                                var current = WorkStatusReview.Read(stage, conversation.Source(item.WorkId, "Codex"), codex.Target);
                                if (bound == null || "codex://threads/" + bound.ThreadId != codex.Target ||
                                    current == null || current.Key != evidence.Key) continue;
                                bool advances = WorkStatusReview.CanAdvance(stage, decision.status);
                                if (advances)
                                {
                                    var updated = store.RecordGptStatus(item.WorkId, stage.EventId, decision.status);
                                    if (updated == null) continue;
                                    ApplyStage(result, updated);
                                }
                                result.GptEvidenceKey = evidence.Key;
                                result.GptCheckedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture);
                                result.GptStatus = "已复核 · " + (advances ? decision.status : "保持");
                            }
                            catch (Exception error)
                            {
                                if (!(error is IOException || error is InvalidDataException || error is InvalidOperationException ||
                                    error is ArgumentException || error is UnauthorizedAccessException)) throw;
                                result.GptStatus = "复核待重试";
                                result.GptCheckedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture);
                                // Give the current credential or service time to recover before spending on another work.
                                reviewSlots = 0;
                            }
                        }
                    }
                }
                catch (Exception error)
                {
                    if (!(error is IOException || error is InvalidDataException || error is InvalidOperationException || error is ArgumentException ||
                        error is UnauthorizedAccessException || error is System.ComponentModel.Win32Exception)) throw;
                    result.CheckError = error.GetType().Name;
                }
            }

            report.CheckedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture);
            string dest = PathFor(store.DirectoryPath);
            string temp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Directory.CreateDirectory(store.DirectoryPath);
            try
            {
                File.WriteAllText(temp, Serializer().Serialize(report), new UTF8Encoding(false));
                if (File.Exists(dest)) File.Replace(temp, dest, null);
                else File.Move(temp, dest);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return new { report.CheckedAt, WorkCount = report.Works.Count,
                DocumentCount = report.Works.Sum(item => item.Documents == null ? 0 : item.Documents.Length),
                ErrorCount = report.Works.Count(item => item.CheckError != null),
                StatusReview = reviewWorkId == null ? null : report.Works.Single(item => item.WorkId == reviewWorkId).GptStatus };
        }

        private static void ApplyStage(DotWorkbenchWork result, WorkEvent stage)
        {
            result.EventId = stage.EventId;
            result.ProgressPercent = stage.ProgressPercent;
            result.MilestoneTotal = stage.MilestoneTotal;
            result.CompletedMilestones = stage.Milestones == null ? 0 : stage.Milestones.Count;
        }

        internal static DotWorkbenchDocument[] DocumentsFor(WorkStore store, CodexOutputProjection projection)
        {
            return projection.Replies.Select(reply => new DotWorkbenchDocument {
                ReplyId = reply.Id, RecordedAt = reply.RecordedAt, ObservedOnly = reply.ObservedOnly,
                Requirement = MainWindow.FullDocumentNodeLabel(reply.ArtifactRequirement),
                Summary = MainWindow.DocumentReplySummary(reply.Text), StageEventId = reply.ArtifactStageEventId,
                Artifacts = reply.CodexArtifacts,
                Available = reply.CodexArtifacts.Select(file => CodexArtifacts.Current(file, store.DirectoryPath)).ToArray()
            }).ToArray();
        }
    }
}
