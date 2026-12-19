from base64 import b64encode
from hashlib import sha256
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

import ConversationWebReader as reader


class DailyGeminiFallbackTest(unittest.TestCase):
    def setUp(self):
        self.target = "https://gemini.google.com/app/example"
        self.page = {"Thread": self.target, "State": "已同步", "ReceiptHistorySafe": True,
                     "Messages": [{"Author": "用户", "Id": "用户:abc", "Text": "上一条", "AttachmentNames": ["e.docx"]},
                                  {"Author": "Gemini", "Id": "Gemini:abc", "QuestionId": "用户:abc", "Text": "上一条回复"}]}
        self.anchor = reader.daily_fallback_anchor(self.page)
        self.request = {"target": self.target, "workId": "test", "executable": str(Path("DailyWorkDesk.exe").absolute()),
                        "direct": {"Id": "next", "Anchor": None, "QuestionId": None, "ReplaceDraftText": True},
                        "autoReconnect": True, "autoReconnectLimit": 4, "autoReconnectIntervalSeconds": 180,
                        "dailyBackupAfterRetries": 2}
        self.conn = SimpleNamespace(awaiting_extension=False, extension_attach_id=None, process=SimpleNamespace(poll=lambda: None))
        self.channel = Mock()
        self.channel.select.return_value = True
        self.channel.draft_state.return_value = True
        self.actions = SimpleNamespace(BoundGeminiCommand=Mock(return_value=self.channel),
                                       snapshot=Mock(return_value={**self.page}), gemini_action=Mock(return_value=(
                                           {**self.page}, "已点击发送，等待原对话消息回执")))

    def test_daily_connector_does_not_run_the_dedicated_cdp_wrapper(self):
        with TemporaryDirectory() as root:
            cli = Path(root) / "cli.js"
            cli.touch()
            configured = {"command": "node.exe", "args": ["Gemini-Playwright-CDP.cjs", str(cli)],
                          "env": {"PLAYWRIGHT_MCP_CDP_ENDPOINT": "dedicated", "KEEP": "1"}}
            with patch.object(reader, "connector", return_value=configured):
                daily = reader.daily_chrome_connector("config")
                remembered = reader.daily_chrome_connector("config", "test-only-connection")
            self.assertEqual(daily["args"], [str(cli), "--extension"])
            self.assertEqual(daily["env"]["PLAYWRIGHT_MCP_CDP_ENDPOINT"], "")
            self.assertEqual(daily["env"]["KEEP"], "1")
            self.assertEqual(configured["env"]["PLAYWRIGHT_MCP_CDP_ENDPOINT"], "dedicated")
            self.assertNotIn("PLAYWRIGHT_MCP_EXTENSION_TOKEN", daily["env"])
            self.assertEqual(remembered["env"]["PLAYWRIGHT_MCP_EXTENSION_TOKEN"], "test-only-connection")
            self.assertNotIn("test-only-connection", remembered["args"])
            self.assertIn("--redact-url-params", remembered["args"])

    def test_first_recovery_does_not_switch_and_second_allows_after_new_page(self):
        dedicated = SimpleNamespace(profile="dedicated", debug_endpoint="ws://localhost:1111/devtools")
        with patch.object(reader, "is_default_chrome", return_value=False), \
             patch.object(reader, "local_debug_json", return_value=[{"type": "page", "url": self.target, "id": "new"}]), \
             patch.object(reader, "ExistingConversationTab") as tabs, \
             patch.object(reader, "gemini_recovery_history", side_effect=[(1, None), (2, None)]):
            tabs.return_value.read.return_value = (None, {"turn": "abc", "complete": True, "hasDraft": False,
                "safe": True, "active": False, "refused": False, "hasAnswer": True, "hash": "h"})
            fault = "工作台已选中文件，等待本轮附件预览"
            self.assertIsNone(reader.automatically_reconnect_gemini(dedicated, self.request, self.page, fault))
            self.assertEqual(reader.automatically_reconnect_gemini(dedicated, self.request, self.page, fault),
                             reader.DAILY_FALLBACK_READY)

    def test_new_primary_generation_invalidates_previous_completed_anchor(self):
        key = ("test", self.target)
        cache = {}
        reader.remember_primary_anchor(cache, key, self.page)
        self.assertEqual(cache[key], self.anchor)
        reader.remember_primary_anchor(cache, key, None, "Gemini 正在生成上一条回复")
        self.assertNotIn(key, cache)
        reader.remember_primary_anchor(cache, key, self.page)
        reader.remember_primary_anchor(cache, key, self.page, "已点击发送，等待原对话消息回执")
        self.assertNotIn(key, cache)
        reader.remember_primary_anchor(cache, key, self.page)
        reader.remember_primary_anchor(cache, key, {**self.page, "State": "生成中"})
        self.assertNotIn(key, cache)

    def test_disconnected_dedicated_waits_two_intervals_and_attempts_real_recovery(self):
        with TemporaryDirectory() as root:
            request = {**self.request, "executable": str(Path(root) / "DailyWorkDesk.exe")}
            with patch.object(reader.time, "monotonic", return_value=179), patch.object(reader.time, "time", return_value=179),                  patch.object(reader, "ensure_dedicated_chrome") as reconnect:
                self.assertNotEqual(reader.recover_offline_dedicated("dedicated", request, 0), reader.DAILY_FALLBACK_READY)
                reconnect.assert_not_called()
            with patch.object(reader.time, "monotonic", return_value=180), patch.object(reader.time, "time", return_value=180),                  patch.object(reader, "ensure_dedicated_chrome") as reconnect:
                self.assertIn("第 1/2 次", reader.recover_offline_dedicated("dedicated", request, 0))
                reconnect.assert_called_once_with("dedicated", background=True)
            with patch.object(reader.time, "monotonic", return_value=360), patch.object(reader.time, "time", return_value=360),                  patch.object(reader, "ensure_dedicated_chrome") as reconnect:
                self.assertIn("第 2/2 次", reader.recover_offline_dedicated("dedicated", request, 0))
                reconnect.assert_called_once_with("dedicated", background=True)
                self.assertEqual(reader.recover_offline_dedicated("dedicated", request, 0), reader.DAILY_FALLBACK_READY)

    def test_no_switch_on_click_or_after_native_receipt(self):
        dedicated = SimpleNamespace(profile="dedicated", debug_endpoint="ws://localhost:1111/devtools")
        self.assertIsNone(reader.automatically_reconnect_gemini(dedicated, self.request, self.page, "已点击发送"))
        for field in ("Anchor", "QuestionId"):
            request = {**self.request, "direct": {**self.request["direct"], field: "用户:abc"}}
            self.assertIsNone(reader.fallback_send_request(request))

    def test_verified_daily_route_preserves_ticket_without_replacement_permission(self):
        result, status, anchor = reader.send_via_daily_backup(self.conn, self.actions, self.request, self.anchor)
        self.assertTrue(result["DailyBackup"])
        self.assertEqual(anchor, "用户:abc")
        self.assertIn("日常 Chrome 后备", status)
        sent = self.actions.gemini_action.call_args.args[1]
        self.assertEqual(sent["direct"]["Id"], "next")
        self.assertTrue(sent["direct"]["ReplaceDraftText"])
        self.assertEqual(sent["dailyFallbackAnchor"], reader.daily_fallback_anchor(self.page))

    def test_primary_route_uses_daily_without_an_automatic_consent(self):
        result, status = reader.use_daily_primary(None, self.actions, self.request)
        self.assertTrue(result["DailyBackup"])
        self.assertIn("未连接", status)
        self.actions.gemini_action.assert_not_called()
        routed = {**self.request, "preferDaily": True}
        result, status = reader.use_daily_primary(self.conn, self.actions, routed)
        self.assertTrue(result["DailyBackup"])
        self.assertTrue(status.startswith("日常 Chrome"))
        expected = self.actions.gemini_action.call_args.args[1]
        self.assertTrue(expected["direct"]["ReplaceDraftText"])
        self.assertTrue(expected["preferDaily"])
        self.assertTrue(routed["direct"]["ReplaceDraftText"])

    def test_primary_can_finish_an_already_explicitly_requested_connection(self):
        self.conn.awaiting_extension = True
        self.conn.extension_attach_id = 1
        def accepted(wait):
            self.conn.awaiting_extension = False
        self.conn.extension_result = Mock(side_effect=accepted)
        result, _ = reader.use_daily_primary(self.conn, self.actions, self.request)
        self.conn.extension_result.assert_called_once_with(0)
        self.assertTrue(result["DailyBackup"])
        self.actions.gemini_action.assert_called_once()

    def test_open_primary_only_shows_existing_bound_tab(self):
        self.conn.tool = Mock()
        result, _ = reader.use_daily_primary(self.conn, self.actions, self.request, True)
        self.assertEqual(result["State"], "已显示日常 Chrome 原对话")
        self.channel.select_explicit.assert_called_once_with(self.target, repair_external=True)
        self.conn.tool.assert_called_once()
        self.actions.gemini_action.assert_not_called()
        self.channel.select_explicit.return_value = False
        self.channel.selection_status.return_value = "日常 Chrome 连接内的绑定原对话有 2 个，等待唯一标签"
        self.conn.tool.reset_mock()
        result, _ = reader.use_daily_primary(self.conn, self.actions, self.request, True)
        self.assertIn("等待唯一标签", result["State"])
        self.conn.tool.assert_not_called()

    def test_daily_tab_selection_accepts_tracking_query_only_for_same_conversation(self):
        connection = Mock()
        channel = reader.BoundGeminiCommand(connection)
        connection.tool.return_value = (
            "### Tabs\n- 0: (current) Another Gemini (https://gemini.google.com/app/other?is_sa=1)\n"
            "- 1: Manuscript (" + self.target + "?is_sa=1&android-min-version=301)\n"
            "- 2: Wrong origin (https://other.example/app/example)\n"
        )
        self.assertTrue(channel.select(self.target))
        connection.tool.assert_called_with("browser_tabs", {"action": "select", "index": 1})
        connection.tool.return_value += "- 3: Same conversation (" + self.target + "/?is_sa=2)\n"
        connection.tool.reset_mock()
        self.assertFalse(channel.select(self.target))
        connection.tool.assert_called_once_with("browser_tabs", {"action": "list"})

    @patch.object(reader, "daily_external_tabs", return_value=False)
    def test_credential_connection_opens_only_the_bound_conversation_and_only_once(self, _):
        connection = Mock()
        connection.opened_bound_conversations = set()
        connection.daily_open_attempts = {}
        connection.daily_inventory_hold = {}
        connection.tool.side_effect = [
            "### Tabs\n- 0: (current) (about:blank)",
            "",
            "",
            "### Tabs\n- 1: (current) Manuscript (" + self.target + "?is_sa=1)",
        ]
        channel = reader.BoundGeminiCommand(connection)
        self.assertTrue(channel.select(self.target, open_missing=True))
        self.assertEqual(connection.tool.call_args_list[1].args,
                         ("browser_tabs", {"action": "select", "index": 0}))
        self.assertIn(self.target, connection.tool.call_args_list[2].args[1]['code'])
        connection.tool.reset_mock(side_effect=True)
        connection.tool.return_value = "### Tabs\n- 0: (current) (about:blank)"
        self.assertFalse(channel.select(self.target, open_missing=True))
        connection.tool.assert_called_once_with("browser_tabs", {"action": "list"})

    @patch.object(reader, "daily_external_tabs", return_value=False)
    def test_explicit_open_restores_missing_managed_tab_once(self, _):
        from types import SimpleNamespace
        from unittest.mock import Mock
        blank = '### Tabs\n- 0: (current) (about:blank)'
        visible = '### Tabs\n- 1: (current) Original (' + self.target + ')'
        conn = SimpleNamespace(profile='daily', opened_bound_conversations={self.target}, initialize=Mock(),
                               tool=Mock(side_effect=[blank, '', '', visible, blank,
                                                      visible + '\n- 2: Other (' + self.target + ')']))
        channel = reader.BoundGeminiCommand(conn)
        self.assertTrue(channel.select(self.target, True, True))
        self.assertFalse(channel.select(self.target, True, True))
        self.assertFalse(channel.select(self.target, True, True))
        self.assertEqual(channel.match_count, 2)
        self.assertEqual(sum(call.args[0] == 'browser_run_code_unsafe' for call in conn.tool.call_args_list), 1)

    def test_outside_groups_reconcile_only_the_requested_url_before_one_open(self):
        blank = '### Tabs\n- 0: (current) Blank (about:blank)'
        original = '### Tabs\n- 0: (current) Original (' + self.target + ')'
        connection = SimpleNamespace(profile='daily', opened_bound_conversations=set(), initialize=Mock(),
                                     tool=Mock(side_effect=[blank, blank, '', '', original, original]))
        channel = reader.BoundGeminiCommand(connection)
        with patch.object(reader, 'daily_external_tabs', return_value=True), \
             patch.object(reader, 'close_bound_tabs', return_value=0) as repair:
            self.assertTrue(channel.select(self.target, open_missing=True, repair_external=True,
                                           allow_visible_inventory=True))
            self.assertTrue(channel.select(self.target, open_missing=True, repair_external=True,
                                           allow_visible_inventory=True))
            repair.assert_called_once_with('daily', 'Gemini', self.target, timeout=12, require_idle=True)
        navigations = [call for call in connection.tool.call_args_list if call.args[0] == 'browser_run_code_unsafe']
        self.assertEqual(len(navigations), 1)
        self.assertIn(self.target, navigations[0].args[1]['code'])

    def test_outside_target_close_not_confirmed_never_opens_new_page(self):
        connection = SimpleNamespace(profile='daily', opened_bound_conversations=set(), initialize=Mock(),
                                     tool=Mock(return_value='### Tabs\n- 0: (current) Blank (about:blank)'))
        channel = reader.BoundGeminiCommand(connection)
        with patch.object(reader, 'daily_external_tabs', return_value=True), \
             patch.object(reader, 'close_bound_tabs', side_effect=reader.ModelUnavailable('绑定原页有未发送草稿')):
            self.assertFalse(channel.select(self.target, open_missing=True, repair_external=True,
                                            allow_visible_inventory=True))
        self.assertIn('未发送草稿', channel.selection_status())
        connection.tool.assert_called_once_with('browser_tabs', {'action': 'list'})

    def test_open_checks_for_a_copy_outside_the_managed_group(self):
        original = '### Tabs\n- 0: (current) Original (' + self.target + ')'
        blank = '### Tabs\n- 0: (current) Blank (about:blank)'
        connection = SimpleNamespace(profile='daily', opened_bound_conversations={self.target}, initialize=Mock(),
                                     tool=Mock(side_effect=[original, blank, '', '', original]))
        channel = reader.BoundGeminiCommand(connection)
        with patch.object(reader, 'daily_tab_operation', return_value=2) as inspect_tabs, \
             patch.object(reader, 'close_bound_tabs', return_value=2) as repair:
            self.assertTrue(channel.select_explicit(self.target, repair_external=True))
            inspect_tabs.assert_called_once_with('daily', 'Gemini', self.target, 10, inspect=True)
            repair.assert_called_once_with('daily', 'Gemini', self.target, timeout=12, require_idle=True)
        self.assertEqual(sum(call.args[0] == 'browser_run_code_unsafe' for call in connection.tool.call_args_list), 1)

    def test_established_daily_page_errors_are_not_connection_errors(self):
        connection = SimpleNamespace(awaiting_extension=False, process=SimpleNamespace(poll=lambda: None))
        self.assertTrue(reader.daily_page_error(connection, reader, TimeoutError()))
        self.assertTrue(reader.daily_page_error(connection, reader, reader.BrowserActionError()))
        self.assertFalse(reader.daily_page_error(connection, reader, RuntimeError('connector disconnected')))
        connection.awaiting_extension = True
        self.assertFalse(reader.daily_page_error(connection, reader, TimeoutError()))

    def test_credential_connection_never_opens_third_tab_for_duplicate_bound_conversations(self):
        connection = Mock()
        connection.opened_bound_conversations = set()
        connection.tool.return_value = ("### Tabs\n- 0: A (" + self.target + ")\n- 1: B ("
                                        + self.target + "?is_sa=1)")
        self.assertFalse(reader.BoundGeminiCommand(connection).select(self.target, open_missing=True))
        connection.tool.assert_called_once_with("browser_tabs", {"action": "list"})

    def test_registered_review_leaves_unowned_draft_and_attachments_in_place(self):
        channel = reader.BoundGeminiCommand(Mock(), background=True)
        channel.waiting_for_earlier_click = Mock(return_value=False)
        channel.has_pending_upload = Mock(return_value=False)
        channel.has_prepared_draft = Mock(return_value=False)
        channel.release_owned_draft = Mock()
        channel.draft_state = Mock(return_value=True)
        channel.apply_model = Mock()
        channel.begin_preparation = Mock(return_value=True)
        channel.send_checked = Mock(return_value="原页有人工草稿或附件，保留原内容")
        with TemporaryDirectory() as folder:
            staged = Path(folder) / "review.docx"
            data = b"registered document fixture"
            staged.write_bytes(data)
            pending = {"BatchId": "registered", "Text": "review", "Files": [str(staged)], "RegisteredUpload": True,
                       "UploadHashes": [b64encode(sha256(data).digest()).decode("ascii")]}
            status = channel.deliver(dict(self.request, pending=pending), self.page)
        self.assertEqual(status, "原页有人工草稿或附件，保留原内容")
        channel.release_owned_draft.assert_not_called()
        channel.draft_state.assert_not_called()
        self.assertFalse(channel.send_checked.call_args.kwargs["replace_text"])

    def test_daily_file_input_only_uses_payload_for_the_bound_page(self):
        channel = reader.BoundGeminiCommand(Mock())
        channel.evaluate = Mock(return_value='"DWD_FILES_SELECTED"')
        with TemporaryDirectory() as folder:
            path = Path(folder) / "test.docx"
            path.write_bytes(b"test fixture")
            channel.upload_daily_files(self.target, [str(path)], True)
            target, script = channel.evaluate.call_args.args
            self.assertEqual(target, self.target)
            self.assertIn(path.name, script)
            self.assertIn("new DataTransfer()", script)
            self.assertNotIn(str(path), script)
            channel.click_upload_item = Mock()
            channel.evaluate.side_effect = ['"DWD_FILE_INPUT_MISSING"', '"DWD_FILES_SELECTED"']
            channel.upload_daily_files(self.target, [str(path)], True)
            channel.click_upload_item.assert_called_once()
            channel.evaluate.side_effect = None
            channel.evaluate.return_value = '"DWD_FILE_INPUT_UNVERIFIED"'
            with self.assertRaises(reader.AttachmentUploadError):
                channel.upload_daily_files(self.target, [str(path)], True)

    def test_daily_file_input_waits_for_menu_created_input_and_verifies_selected_files(self):
        channel = reader.BoundGeminiCommand(Mock())
        channel.evaluate = Mock(side_effect=['"DWD_FILE_INPUT_MISSING"', '"DWD_FILE_INPUT_MISSING"',
                                              '"DWD_FILES_SELECTED"'])
        with TemporaryDirectory() as folder:
            first = Path(folder) / "a.docx"
            second = Path(folder) / "b.docx"
            first.write_bytes(b"a")
            second.write_bytes(b"bb")
            with patch.object(reader.time, "sleep") as sleep:
                channel.upload_daily_files(self.target, [str(first), str(second)], False)
            self.assertEqual(channel.evaluate.call_count, 3)
            self.assertEqual(sleep.call_count, 1)
            script = channel.evaluate.call_args_list[-1].args[1]
            self.assertIn("Composer ownership", script)
            self.assertNotIn("!input.getClientRects().length", script)
            self.assertIn("const actual = [...input.files]", script)
            self.assertIn("composed:true", script)

    def test_missing_handshake_never_touches_daily_chrome(self):
        self.conn.awaiting_extension = True
        result, status, anchor = reader.send_via_daily_backup(self.conn, self.actions, self.request, self.anchor)
        self.assertIsNone(result)
        self.assertIsNone(anchor)
        self.assertEqual(status, reader.DAILY_FALLBACK_WAIT)
        self.actions.BoundGeminiCommand.assert_not_called()

    def test_changed_history_or_active_generation_never_clicks(self):
        for history in ({"State": "生成中"}, {"ReceiptHistorySafe": False}, {"Messages": [
            self.page["Messages"][0], {**self.page["Messages"][1], "Text": "另一个回复"}]}):
            self.actions.snapshot.return_value = {**self.page, **history}
            self.assertIsNone(reader.send_via_daily_backup(self.conn, self.actions, self.request, self.anchor)[2])
        self.actions.gemini_action.assert_not_called()

    def test_sidecar_respects_user_priority_and_can_replace_a_draft_after_history_matches(self):
        request = {**self.request, "direct": None, "pending": {"BatchId": "reply", "Files": ["draft.docx"]}}
        self.assertIsNone(reader.fallback_send_request({**request, "deferSidecar": True}))
        self.channel.draft_state.return_value = False
        self.channel.has_pending_upload.return_value = False
        self.assertEqual(reader.send_via_daily_backup(self.conn, self.actions, request, self.anchor)[2], self.anchor[0])
        self.channel.has_pending_upload.assert_not_called()
        self.assertEqual(self.actions.gemini_action.call_args.args[1]["pending"]["Files"], ["draft.docx"])

    def test_daily_readback_checks_known_anchor_and_only_positive_receipt(self):
        request = {**self.request, "direct": {**self.request["direct"], "Anchor": "用户:abc"}}
        self.assertEqual(reader.read_daily_backup(self.conn, self.actions, request, "用户:abc"), (None, None))
        self.channel.direct.reset_mock()
        self.channel.direct.side_effect = lambda request, page: page.update(DirectQuestion="用户:def")
        result, _ = reader.read_daily_backup(self.conn, self.actions, request, "用户:abc")
        self.assertTrue(result["DailyBackup"])
        self.assertFalse(result["ReceiptHistorySafe"])
        self.channel.direct.assert_called_once()
        self.assertEqual(reader.read_daily_backup(self.conn, self.actions, request, "用户:unknown"), (None, None))
        delivered = {**request, "direct": {**request["direct"], "QuestionId": "用户:def"}}
        self.assertEqual(reader.read_daily_backup(self.conn, self.actions, delivered, "用户:abc"), (None, None))
        self.channel.direct.side_effect = lambda request, page: page.update(DirectQuestion="用户:def", DirectAnswer="答复")
        answer, _ = reader.read_daily_backup(self.conn, self.actions, delivered, "用户:abc")
        self.assertEqual(answer["DirectAnswer"], "答复")


if __name__ == "__main__":
    unittest.main()
