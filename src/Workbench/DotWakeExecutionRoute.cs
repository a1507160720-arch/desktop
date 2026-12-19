using System;

namespace DailyWorkDesk
{
    internal static class DotWakeExecutionRoute
    {
        // The business ticket stays bound to its work. Only the fixed Slack wake may use this receiver.
        internal static CoordinationRoute Select(CoordinationRoute work, CodexDotDesktopWorker.Receiver receiver,
            string codexRecipientTarget)
        {
            if (receiver == null) return null;
            Guid id;
            if (!Guid.TryParseExact(receiver.ThreadId, "D", out id) || id == Guid.Empty ||
                String.Equals(receiver.ThreadId, work.ThreadId, StringComparison.OrdinalIgnoreCase) ||
                String.Equals("codex://threads/" + receiver.ThreadId, codexRecipientTarget, StringComparison.OrdinalIgnoreCase) ||
                String.IsNullOrWhiteSpace(receiver.Title)) return null;
            return new CoordinationRoute { ThreadId = id.ToString("D"), ThreadTitle = receiver.Title, CodexExe = work.CodexExe };
        }
    }
}
