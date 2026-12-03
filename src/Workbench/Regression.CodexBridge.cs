using System;
using System.Linq;

namespace DailyWorkDesk
{
    internal static partial class Regression
    {
        private static void CheckCodexBridgeApprovalGuidance()
        {
            const string start = "awaiting_local_approval";
            const string exec = "waiting_for_codex_approval";

            Assert(CodexBridge.NeedsLocalApproval(start) && CodexBridge.NeedsLocalApproval(exec) &&
                !CodexBridge.NeedsLocalApproval("running") && !CodexBridge.NeedsLocalApproval("completed") &&
                !CodexBridge.NeedsLocalApproval(null),
                "only the two approval statuses require local approval guidance");

            var startLabel = CodexBridge.StatusLabel(start);
            var execLabel = CodexBridge.StatusLabel(exec);
            Assert(startLabel.Contains("桌面端") && execLabel.Contains("桌面端") &&
                startLabel.Contains("待本机批准启动") && execLabel.Contains("待本机批准执行"),
                "approval labels name the desktop-side action for each approval stage");

            var startHint = CodexBridge.ApprovalHint(start);
            var execHint = CodexBridge.ApprovalHint(exec);
            Assert(startHint != null && execHint != null && startHint != execHint &&
                startHint.Contains("刷新回执") && execHint.Contains("刷新回执") &&
                startHint.Contains("不会授予执行权限") &&
                CodexBridge.ApprovalHint("running") == null &&
                CodexBridge.ApprovalHint(null) == null,
                "approval hints direct the user to the desktop approval and back to refresh, without claiming submission grants permission");

            var bridge = new CodexBridge(System.IO.Path.Combine(Root, "codex-bridge-guidance-test"));
            var receipt = new CodexBridge.Receipt {
                ProjectId = "prj-test", WorkId = "desk-codex-bridge-ui",
                Status = start, TaskId = "tsk-test", Model = "gpt-6.2-sol"
            };
            var startText = bridge.FormatForDisplay(receipt);
            Assert(startText.Contains(startHint) && startText.Contains(startLabel) && startText.Contains("gpt-6.2-sol"),
                "submission receipt detail carries the approval hint and preserves model");

            var running = new CodexBridge.Receipt {
                ProjectId = "prj-test", WorkId = "desk-codex-bridge-ui",
                Status = "running", TaskId = "tsk-test", Step = "读取合成样本", Result = "ok"
            };
            var runningText = bridge.FormatForDisplay(running);
            Assert(!runningText.Contains("刷新回执") && runningText.Contains("读取合成样本") && runningText.Contains("ok"),
                "non-approval receipts do not show approval guidance and keep their result");

            Assert(CodexBridge.RefreshLabel(start).Contains("本机已批准") &&
                CodexBridge.RefreshLabel(exec).Contains("本机已批准") &&
                CodexBridge.RefreshLabel("running") == "刷新回执" &&
                CodexBridge.RefreshLabel(null) == "刷新回执",
                "refresh button label asks for local approval only in approval states, via the production helper");

            Console.WriteLine("PASS: Codex Bridge approval statuses label the desktop-side action and receipts carry refresh guidance.");
        }
    }
}
