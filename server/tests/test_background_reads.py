import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import AsyncMock, Mock

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client

from server import main
from server.altium_transport import PendingCommand
from server.exchange_lock import ExchangeLock


class BackgroundReadTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = Path(directory.name)
        bridge = self.bridge = main.BackgroundReadBridge()
        bridge._pending = PendingCommand(root)
        bridge._exchange_lock = ExchangeLock(root / "bridge.lock", root / "command.lock")
        bridge._routing_inventory_receipt = root / "routing-inventory-pending.json"
        self.send = AsyncMock(return_value=None)
        bridge._try_managed_locked = self.send
        bridge._managed.response = AsyncMock(return_value=None)
        for name in ("_execute_command_locked", "_execute_watched", "_complete_routing_inventory"):
            setattr(bridge, name, Mock(side_effect=AssertionError("Entered a script or UI path")))

    async def read(self):
        return await self.bridge.execute_command("list_open_documents", {})

    async def test_unavailable_backend_never_falls_back(self):
        response = await self.read()
        self.assertEqual(response["execution_state"], "not_started")
        self.send.assert_awaited_once()

    async def test_disallowed_tools_watchers_and_preflights_never_dispatch(self):
        for name in ("query_objects", "which_rule", "focus_document", "run_altium_script", "get_screenshot"):
            with self.subTest(name=name):
                result = await self.bridge.execute_command(name, {})
                self.assertEqual(result["execution_state"], "not_started")
        for option in ("watcher", "preflight"):
            result = await self.bridge.execute_command("list_open_documents", {}, **{option: Mock()})
            self.assertEqual(result["execution_state"], "not_started")
        self.send.assert_not_awaited()

    async def test_unrelated_receipts_remain_intact(self):
        for transport, command in (("script", "list_open_documents"), ("managed", "save_current_document")):
            with self.subTest(transport=transport):
                receipt = {"request_id": "c" * 32, "transport": transport, "command": command}
                self.bridge._pending.write(receipt)
                self.assertEqual((await self.read())["execution_state"], "not_started")
                self.assertEqual(self.bridge._pending.load(), receipt)
        self.bridge._managed.response.assert_not_awaited()
        self.send.assert_not_awaited()

    async def test_pending_inventory_blocks_reads(self):
        self.bridge._routing_inventory_receipt.write_text("{}")
        self.assertEqual((await self.read())["execution_state"], "not_started")
        self.assertTrue(self.bridge._routing_inventory_receipt.is_file())
        self.send.assert_not_awaited()

    async def test_only_correlated_terminal_read_can_be_archived(self):
        rid = "d" * 32
        receipt = {"request_id": rid, "transport": "managed", "command": "inspect_library_components"}
        self.bridge._pending.write(receipt)
        for result in (None, {"request_id": rid, "execution_state": "unknown"},
                       {"request_id": "e" * 32, "success": True}):
            self.bridge._managed.response.return_value = result
            self.assertEqual((await self.read())["execution_state"], "not_started")
            self.assertEqual(self.bridge._pending.load(), receipt)
        self.send.assert_not_awaited()
        terminal = {"request_id": rid, "success": True}
        self.bridge._managed.response.return_value = terminal
        self.send.return_value = {"success": True, "result": {}}
        self.assertTrue((await self.read())["success"])
        self.assertIsNone(self.bridge._pending.load())
        self.assertEqual(self.bridge._pending.archived_response(rid), terminal)

    async def test_unknown_outcome_is_returned_without_replay(self):
        result = {"success": False, "execution_state": "unknown", "request_id": "f" * 32}
        self.send.return_value = result
        self.assertEqual(await self.read(), result)
        self.send.assert_awaited_once()

    async def test_stdio_background_catalog(self):
        # Exercise the real registration path without sending work to an editor.
        with tempfile.TemporaryDirectory() as directory:
            params = StdioServerParameters(
                command=sys.executable, args=["-B", str(Path(main.__file__)), "--background"],
                env={**os.environ, "ALTIUM_MCP_HOME": directory},
            )
            async with stdio_client(params) as (rx, tx), ClientSession(rx, tx) as client:
                await client.initialize()
                names = {tool.name for tool in (await client.list_tools()).tools}
                self.assertEqual(names, {"get_altium_command_status", "list_open_documents",
                                         "inspect_library_components", "get_board_summary",
                                         "get_all_nets", "get_pcb_layer_stackup"})
                rejected = await client.call_tool("get_screenshot", {})
                self.assertTrue(rejected.isError)
