import base64
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

import ConversationWebReader as web


class DailyStallRecovery(unittest.TestCase):
    def test_only_confirmed_daily_process_absence_opens_the_bound_conversation(self):
        absent = web.DAILY_BROWSER_ABSENT
        with patch.object(web.time, "monotonic", return_value=100), patch.object(web.subprocess, "run") as launch:
            launch.return_value.returncode = 0
            for key in ("autoReconnect", "preferDaily"):
                self.assertEqual((absent, 0), web.recover_absent_daily_browser(dict(self.request, **{key: False}), absent, 0))
            self.assertEqual(("unreadable", 0), web.recover_absent_daily_browser(self.request, "unreadable", 0))
            launch.assert_not_called()
            status, until = web.recover_absent_daily_browser(self.request, absent, 0)
            self.assertIn("已请求启动", status)
            self.assertEqual(launch.call_args.args[0], [self.request["executable"], "--recover-absent-daily-chrome", "test", self.target])
            self.assertIn("等待", web.recover_absent_daily_browser(self.request, absent, until)[0])
            launch.assert_called_once()

    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.target = "https://gemini.google.com/app/abcd1234"
        self.request = dict(target=self.target, workId="test", preferDaily=True, autoReconnect=True,
                            autoReconnectLimit=4, autoReconnectIntervalSeconds=180,
                            executable=str(Path(temp.name) / "desk.exe"),
                            pending={"BatchId": "batch", "Text": "review both files"})
        self.reader = SimpleNamespace(profile="daily", opened_bound_conversations={self.target},
                                      tool=Mock(return_value='"DWD_CLOSED"'))
        self.channel = Mock()
        self.channel.select.return_value = True
        self.channel.harvest_native_clicks.return_value = False
        self.channel.waiting_for_earlier_click.return_value = False
        self.state = dict(safe=True, busy=False, epoch=1, turn="abcdef01", hash=[1], previews=[], progress=[])
        self.clock = 0
        self.channel.evaluate.side_effect = lambda *args: "DWD_SHARED_JSON_" + base64.b64encode(
            json.dumps(self.state).encode()).decode()

    def poll(self, seconds, page=None):
        with patch.object(web, "BoundGeminiCommand", return_value=self.channel), patch.object(
                web, "daily_bound_tab_count", return_value=1), patch.object(
                web.time, "monotonic", return_value=seconds), patch.object(web.time, "time", return_value=seconds):
            return web.reconnect_daily_if_stalled(self.reader, self.request, page or {}, "工作台已选中文件，等待本轮附件预览")

    def test_same_tab_after_180_seconds_and_receipt_gate(self):
        self.poll(0)
        self.poll(179)
        self.reader.tool.assert_not_called()
        self.assertIn("已自动重开", self.poll(180))
        self.reader.tool.assert_called_once()
        self.channel.select.assert_called_with(self.target, open_missing=True, restore_missing=True,
                                               require_current=True, allow_visible_inventory=False, auto_foreground=False)
        self.assertIn("await page.close()", self.reader.tool.call_args.args[1]["code"])
        page = {"State": "已同步", "Messages": [], "ReceiptHistorySafe": True, "ReceiptUnsafeThrough": -1}
        self.assertTrue(web.daily_history_gate(self.request, page))
        page["Messages"].append(dict(Author="用户", Id="用户:abcdef01", Text="first", ReceiptOrdinal=0))
        self.assertIsNone(web.daily_history_gate(self.request, page))
        page["Messages"].append(dict(Author="用户", Id="用户:abcd0022", Text="review both files"))
        self.assertIn("尚未归属的原生编号", web.daily_history_gate(self.request, page))
        self.request["recoveryReturnIds"] = {"用户:abcd0022": ["batch"]}
        self.assertIsNone(web.daily_history_gate(self.request, page))
        page["ReceiptHistorySafe"] = False
        self.assertIn("等待核对", web.daily_history_gate(self.request, page))

    def test_generation_progress_and_other_draft(self):
        self.poll(0)
        self.state["progress"] = [40]
        self.poll(170)
        self.poll(200)
        self.poll(349, {"State": "生成中"})
        self.state["busy"] = True
        self.poll(540)
        self.state.update(busy=False, safe=False)
        self.poll(1000)
        self.reader.tool.assert_not_called()
        self.state["safe"] = True
        self.poll(1010)
        self.poll(1189)
        self.assertIn("已自动重开", self.poll(1190))

    def test_sequential_upload_waits_for_preview_and_resumes(self):
        channel = web.BoundGeminiCommand(Mock())
        channel.select_one_daily_file = Mock()
        with TemporaryDirectory() as folder, patch.object(web.time, "sleep"):
            files = [Path(folder) / name for name in ("review.png", "chapter.docx")]
            for file in files:
                file.write_bytes(b"preview")
            channel.verified_daily_attachment_prefix = Mock(side_effect=[0, -1, 1, -1, 2])
            channel.upload_daily_files(self.target, files, False, "direct:request")
            calls = channel.select_one_daily_file.call_args_list
            self.assertEqual([(call.args[2], call.args[3].name) for call in calls], [(0, "review.png"), (1, "chapter.docx")])
            channel.select_one_daily_file.reset_mock()
            channel.verified_daily_attachment_prefix.side_effect = [1,2]
            channel.upload_daily_files(self.target, files, False, "direct:request")
            self.assertEqual(channel.select_one_daily_file.call_count,1)
            self.assertEqual(channel.select_one_daily_file.call_args.args[3].name, "chapter.docx")
            channel.select_one_daily_file.reset_mock()
            channel.verified_daily_attachment_prefix.side_effect = [0] + [-1]*16
            with self.assertRaises(web.AttachmentUploadError):
                channel.upload_daily_files(self.target, files, False, "direct:request")
            self.assertEqual(channel.select_one_daily_file.call_count,1)

    def test_mcp_file_chooser_error_exposes_only_the_category(self):
        raw = "Error: File chooser dialog can only be handled by browser_file_upload. SECRET_PATH"
        bridge = Mock()
        bridge.call.return_value = {"isError": True, "content": [{"type": "text", "text": raw}]}
        with self.assertRaises(web.BrowserActionError) as seen:
            web.Reader.tool(bridge, "browser_evaluate", {})
        self.assertEqual(str(seen.exception), "网页操作未确认 · browser_evaluate · 文件选择器占用")

    def test_two_pending_direct_turns_through_hot_loaded_daily_entry(self):
        # An existing broker may keep a Reader instantiated by an earlier module.
        old_error = type("BrowserActionError", (RuntimeError,), {})("网页操作未确认 · browser_evaluate")
        self.reader.profile = "daily"
        self.reader.debug_endpoint = None
        self.reader.awaiting_extension = False
        self.reader.close = Mock()
        self.reader.process = Mock()
        self.reader.process.poll.return_value = None
        old = dict(self.request, pending=None, direct=dict(Id="old", Text="old question", Anchor=None, Attachments=[]))
        new = dict(old, direct=dict(Id="new", Text="new question", Anchor=None, Attachments=[]))
        recovered_probe = self.channel.evaluate.side_effect
        self.channel.evaluate.side_effect = old_error
        with patch.object(web, "is_default_chrome", return_value=True), patch.object(
                web, "BoundGeminiCommand", return_value=self.channel), patch.object(
                web, "snapshot", side_effect=old_error) as history, patch.object(
                web, "GeminiSidecarReader"), patch.object(web.time, "monotonic", side_effect=lambda: self.clock):
            for ticket, seconds in ((old, 0), (new, 60), (new, 179)):
                self.clock = seconds
                self.assertIn(f"{seconds}/180", web.use_daily_primary(self.reader, web, ticket)[1])
            self.reader.close.assert_not_called()
            self.clock = 180
            self.assertIn("已断开控制连接", web.use_daily_primary(self.reader, web, new)[1])
            self.reader.close.assert_called_once()
            self.reader.tool.assert_not_called()
            self.channel.direct.assert_not_called()
            self.channel.select.assert_any_call(self.target, require_current=True)
            for ticket in (old, new):
                self.assertTrue(web.daily_history_checkpoint(ticket, web.daily_recovery_item(ticket)).is_file())
            # The next broker poll uses a fresh authorized queue item and reads native history first.
            history.side_effect = None
            self.channel.evaluate.side_effect = recovered_probe
            page = dict(Thread=self.target, State="生成中", Messages=[], ReceiptHistorySafe=False)
            history.return_value = page
            self.assertIn("正在生成", web.use_daily_primary(self.reader, web, new)[1])
            self.channel.direct.assert_not_called()
            # A proven pre-reconnect anchor must not allow an unexplained native turn.
            web.daily_history_checkpoint(new, web.daily_recovery_item(new)).write_text("用户:000", encoding="utf-8")
            page.update(State="已同步", ReceiptHistorySafe=True, ReceiptUnsafeThrough=-1, Messages=[
                dict(Author="用户", Id="用户:000", Text="earlier prompt", ReceiptOrdinal=0),
                dict(Author="用户", Id="用户:001", Text="new question", ReceiptOrdinal=1)])
            self.assertIn("尚未归属的原生编号", web.use_daily_primary(self.reader, web, new)[1])
            self.channel.direct.assert_not_called()
            old["direct"]["Text"] = "你好？"
            old["recoveryRequestIds"] = {"用户:003": ["a-previous-user-send"]}
            page["Messages"].extend([
                dict(Author="用户", Id="用户:002", Text="可以发送你好？", ReceiptOrdinal=1),
                dict(Author="用户", Id="用户:003", Text="你好？", ReceiptOrdinal=2)])
            self.channel.direct.return_value = "可继续处理旧消息"
            self.assertIn("可继续处理旧消息", web.use_daily_primary(self.reader, web, old)[1])
            self.channel.direct.assert_called_once_with(old, page)
