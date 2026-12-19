using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace DailyWorkDesk
{
    // No ledger write, attachment import, worker notification or external call before the decision.
    // Durations apply to the next group message. An active hold keeps its own deadline.
    internal static class GroupSendPolicy
    {
        internal const int DefaultSeconds = 10;
        // Keep the historical ledger and workflow limits. Human group sends also go to the ordinary queue.
        internal static readonly int BodyLimit=Math.Min(WorkGroupLedger.MessageLimit,
            Math.Min(DispatchQueue.RequestBodyLimit,WorkBuddyDelivery.BodyLimit));

        internal static void Validate(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) throw new System.IO.InvalidDataException("请填写正文或添加附件。");
            if (text.Length>BodyLimit) throw new System.IO.InvalidDataException("群消息含引用最多 "+BodyLimit+" 字，请精简后再发送。");
        }
        internal static readonly IList<int> Durations = Array.AsReadOnly(new[] {5,10,20,30});

        internal static int Read(string directory)
        {
            int value = ModelSettings.Read(directory).GroupUndoSeconds ?? DefaultSeconds;
            return Durations.Contains(value) ? value : DefaultSeconds;
        }

        internal static int Set(string directory, int seconds)
        {
            if (!Durations.Contains(seconds)) throw new ArgumentOutOfRangeException("seconds");
            ModelSettings.Update(directory, s => s.GroupUndoSeconds=seconds);
            return Read(directory);
        }
    }

    // Single writer: the window dispatcher serializes timeout, explicit send and undo.
    // Use monotonic elapsed time so a system-clock change cannot prematurely send a draft.
    internal sealed class GroupSendHold
    {
        private readonly Stopwatch clock = new Stopwatch();
        private readonly TaskCompletionSource<bool> decision = new TaskCompletionSource<bool>();
        private bool enterDown;
        internal readonly int Seconds;
        internal Task<bool> Decision { get { return decision.Task; } }
        internal double Remaining { get { return Math.Max(0, Seconds-clock.Elapsed.TotalSeconds); } }
        internal GroupSendHold(int seconds) : this(seconds,false) { }
        internal GroupSendHold(int seconds, bool preparing)
        {
            if (!GroupSendPolicy.Durations.Contains(seconds)) throw new ArgumentOutOfRangeException("seconds");
            Seconds = seconds;
            if (!preparing) StartCountdown();
        }
        internal void StartCountdown() { if (!Decision.IsCompleted) clock.Start(); }
        // The key that opened the strip may still be down when focus leaves the editor.
        internal void SyncEnter(bool down) { enterDown=down; }
        internal bool PressEnter(bool repeat, bool modified)
        {
            bool fresh=!enterDown && !repeat && !modified;
            enterDown=true;
            return fresh && Release();
        }
        internal bool Undo() { return decision.TrySetResult(false); }
        internal bool Release() { return clock.IsRunning && decision.TrySetResult(true); }
        internal bool Expire() { return Remaining<=0 && Release(); }
    }
}
