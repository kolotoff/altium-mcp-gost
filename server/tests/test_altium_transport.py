"""Exercise the production bridge with simulated Altium responses."""

import asyncio
import json
import os
import tempfile
import unittest
from datetime import datetime, timezone
from pathlib import Path
from unittest.mock import AsyncMock, patch

from server import main
from server.altium_transport import ResidentSession, atomic_json
from server.managed_altium import ManagedEndpoint, ManagedOutcomeUnknown


class TransportTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.request = self.root / "request.json"
        self.response = self.root / "response.json"
        self.start_patch(patch.multiple(
            main, EXCHANGE_DIR=self.root, REQUEST_FILE=self.request,
            RESPONSE_FILE=self.response, PROGRESS_FILE=self.root / "progress.txt",
            STUCK_MARKER=self.root / "mcp_script_stuck.txt", START_TIMEOUT=0.08,
            EXCHANGE_POLL=0.005, ROUTING_MUTATION_TIMEOUT=0.25,
            ROUTING_NATIVE_DRC_TIMEOUT=0.25, RESIDENT_POLL=0.005,
            RESIDENT_PICKUP_TIMEOUT=0.04, RESIDENT_DRAIN_TIMEOUT=0.04,
        ))
        self.start_patch(patch.dict(main.os.environ, {"ALTIUM_MCP_REUSE_BRIDGE": "0"}))
        self.start_patch(patch.object(main, "altium_limit_problem", return_value=None))
        self.start_patch(patch.object(main.sandbox, "altium_hung", return_value=False))
        self.start_patch(patch.object(main, "_dismiss_altium_dialogs"))
        self.start_patch(patch.object(main.AltiumBridge, "ensure_paths", new=AsyncMock(return_value=None)))
        self.start_patch(patch.object(main.AltiumBridge, "_altium_running", return_value=True))
        self.start_patch(patch.object(main.AltiumBridge, "stop_script_debugger", new=AsyncMock()))

    def start_patch(self, patcher):
        patcher.start()
        self.addCleanup(patcher.stop)

    def claim(self, path=None):
        path = self.request if path is None else path
        request = json.loads(path.read_text(encoding="utf-8-sig"))
        path.unlink()
        return request

    def reply(self, request):
        atomic_json(self.response, dict(success=True, request_id=request["request_id"], result=request["command"]))

    def enable_resident(self, bridge):
        bridge._resident_enabled = True
        bundle = self.root / "Altium_API_123456abcdef.pas"
        self.start_patch(patch.object(main.script_bundle, "ensure_bundle", return_value=bundle))
        bridge.config.script_path = str(main.DEFAULT_SCRIPT_PATH)
        return bundle

    async def test_specialization_failure_and_custom_projects_use_the_full_bundle(self):
        bridge = main.AltiumBridge()
        bridge.config.altium_exe_path = main.sys.executable
        bridge.config.script_path = str(main.DEFAULT_SCRIPT_PATH)
        bundle = self.root / "full.pas"
        bundle_dir = self.root / "bridge"
        with patch.object(main.script_bundle, "ensure_bundle",
                          side_effect=[ValueError("unknown branch"), bundle]) as build, \
                patch.object(bridge, "_launch_bridge_file", return_value=True) as launch:
            self.assertTrue(await bridge.run_altium_script("missing_branch"))
            self.assertEqual(build.call_args_list[0].kwargs, {"command": "missing_branch"})
            build.assert_called_with(bridge.config.script_path, bundle_dir)
            launch.assert_called_once_with(bundle, "Run")

        project = self.root / "custom.PrjScr"
        project.touch()
        bridge.config.script_path = str(project)
        with patch.object(main.script_bundle, "ensure_bundle", return_value=bundle) as build, \
                patch.object(bridge, "_launch_bridge_file", return_value=True) as launch:
            self.assertTrue(await bridge.run_altium_script("get_board_summary"))
            build.assert_called_once_with(str(project), bundle_dir)
            launch.assert_called_once_with(bundle, "Run")

    async def test_managed_timeout_reconciles_before_any_script_fallback(self):
        bridge = main.AltiumBridge()
        bridge._managed_enabled = True
        bridge.config.script_path = str(main.DEFAULT_SCRIPT_PATH)
        command = "pcb_routing"
        params = {"operation": "batch", "operation_directory": str(self.root)}
        sdk_command = "pcb_routing_batch"
        endpoint = ManagedEndpoint(42, "b" * 32, "test-build", "26.11", frozenset({sdk_command}))

        async def timeout(_endpoint, request_id, native_command, actual_params, timeout, before_send):
            self.assertEqual(native_command, sdk_command)
            self.assertEqual(actual_params, params)
            self.assertEqual(timeout, main.ROUTING_MUTATION_TIMEOUT)
            before_send()
            self.assertEqual(bridge._pending.load()["command"], sdk_command)
            self.assertEqual(bridge._pending.load()["request_id"], request_id)
            raise ManagedOutcomeUnknown("lost response")

        sdk_status = AsyncMock(return_value=None)
        script = AsyncMock(return_value={"success": True})
        with patch.object(bridge._managed, "endpoint", new=AsyncMock(return_value=endpoint)), \
                patch.object(bridge._managed, "execute", side_effect=timeout) as execute, \
                patch.object(bridge._managed, "response", new=sdk_status), \
                patch.object(bridge, "_execute_command_locked", new=script):
            result = await bridge.execute_command(command, params, timeout=0.01)
            self.assertEqual(result["execution_state"], "unknown")
            self.assertFalse((await bridge.inspect_command_status())["terminal_response_available"])
            self.assertEqual((await bridge.execute_command(command, params))["execution_state"], "unknown")
            self.assertEqual((await bridge.execute_command("get_schematic_data", {}))["execution_state"], "unknown")
            script.assert_not_awaited()
            receipt = bridge._pending.load()
            sdk_status.return_value = {"success": True, "request_id": receipt["request_id"]}
            self.assertTrue((await bridge.inspect_command_status())["terminal_response_available"])
            self.assertTrue((await bridge.execute_command("get_schematic_data", {}))["success"])
            script.assert_awaited_once()
            execute.assert_awaited_once()
            self.assertIsNone(bridge._pending.load())

    async def test_guarded_batch_retires_the_resident_bridge_and_keeps_terminal_failure(self):
        bridge = main.AltiumBridge()
        bridge._managed_enabled = True
        bundle = self.enable_resident(bridge)
        resident = ResidentSession.start(self.root, bundle.stem.rsplit("_", 1)[-1],
                                         bridge.config.altium_exe_path)
        endpoint = ManagedEndpoint(42, "b" * 32, "test-build", "26.11", frozenset({"pcb_routing_batch"}))

        async def execute(_endpoint, _id, command, _params, _timeout, before_send):
            self.assertEqual(command, "pcb_routing_batch")
            self.assertFalse(resident.lease.exists())
            before_send()
            return "terminal", {"success": False, "error": "PCB changed since baseline snapshot; refresh and replan."}

        with patch.object(bridge._managed, "endpoint", new=AsyncMock(return_value=endpoint)), \
                patch.object(bridge._managed, "execute", side_effect=execute), \
                patch.object(bridge, "_execute_command_locked", new=AsyncMock()) as script:
            response = await bridge.execute_command("pcb_routing", {"operation": "batch"})
            self.assertFalse(response["success"])
            self.assertIn("PCB changed since baseline snapshot", response["error"])
            script.assert_not_awaited()
            self.assertIsNone(bridge._pending.load())

    async def test_managed_decline_releases_pending_before_script_fallback(self):
        bridge = main.AltiumBridge()
        bridge._managed_enabled = True
        bridge.config.script_path = str(main.DEFAULT_SCRIPT_PATH)
        endpoint = ManagedEndpoint(42, "b" * 32, "test-build", "26.11", frozenset({"pcb_routing_batch"}))
        params = {"operation": "batch"}

        async def decline(_endpoint, _id, command, _params, _timeout, before_send):
            self.assertEqual(command, "pcb_routing_batch")
            before_send()
            return "not_started", {"success": False, "error": "unsupported native inventory"}

        async def fallback(command, actual_params, _timeout):
            self.assertIsNone(bridge._pending.load())
            self.assertEqual((command, actual_params), ("pcb_routing", params))
            return {"success": True, "result": "script"}

        with patch.object(bridge._managed, "endpoint", new=AsyncMock(return_value=endpoint)), \
                patch.object(bridge._managed, "execute", side_effect=decline), \
                patch.object(bridge, "_execute_command_locked", side_effect=fallback):
            self.assertEqual((await bridge.execute_command("pcb_routing", params))["result"], "script")

    async def test_managed_archive_recovers_from_the_durable_reply_when_the_editor_is_gone(self):
        bridge = main.AltiumBridge()
        request_id = "a" * 32
        receipt = {"request_id": request_id, "command": "focus_document", "transport": "managed"}
        response = {"success": True, "request_id": request_id, "result": {"focused_document": "A.PcbDoc"}}
        bridge._pending.write(receipt)
        # Stop after writing the reply but before moving the pending receipt.
        atomic_json(self.root / f"response-{request_id}.json", response)

        sdk_status = AsyncMock(return_value=None)
        with patch.object(bridge._managed, "response", new=sdk_status), \
                patch.object(bridge, "_execute_command_locked", new=AsyncMock(return_value={"success": True})):
            self.assertTrue((await bridge.inspect_command_status())["terminal_response_available"])
            self.assertTrue((await bridge.execute_command("list_open_documents", {}))["success"])
        self.assertIsNone(bridge._pending.load())
        self.assertEqual(bridge._pending.archived_response(request_id), response)
        self.assertTrue((self.root / f"completed-{request_id}.json").is_file())
        sdk_status.assert_not_awaited()

    async def test_managed_query_retries_only_selection_restoration_under_the_owner(self):
        bridge = main.AltiumBridge()
        bridge._managed_enabled = True
        bridge.config.script_path = str(main.DEFAULT_SCRIPT_PATH)
        endpoint = ManagedEndpoint(42, "b" * 32, "test-build", "26.11", frozenset({"query_objects", "query_restore"}))
        board = str(self.root / "Exact.PcbDoc")
        query_id = None

        async def execute(_endpoint, request_id, command, params, _timeout, before_send):
            nonlocal query_id
            self.assertTrue(bridge._command_lock.locked())
            self.assertIsNone(bridge._pending.load())
            before_send()
            if command == "query_objects":
                query_id = request_id
                return "terminal", {"success": False, "error": "Selection verification failed.",
                                    "result": {"selection_restore_board": board}}
            self.assertEqual(command, "query_restore")
            self.assertEqual(params["board_path"], board)
            self.assertTrue((self.root / f"completed-{query_id}.json").is_file())
            return "terminal", {"success": True, "result": {"restored": True}}

        with patch.object(bridge._managed, "endpoint", new=AsyncMock(return_value=endpoint)), \
                patch.object(bridge._managed, "execute", side_effect=execute) as managed, \
                patch.object(bridge, "_execute_command_locked", new=AsyncMock()) as script:
            result = await bridge.execute_command("query_objects", {"expr_mm": "IsComponent"})
        self.assertFalse(result["success"])
        self.assertEqual(result["request_id"], query_id)
        self.assertIn("restored the selection on retry", result["error"])
        self.assertIsNone(bridge._pending.load())
        self.assertEqual(managed.await_count, 2)
        script.assert_not_awaited()

    async def test_watched_managed_timeout_keeps_receipt_and_ignores_resident_response(self):
        bridge = main.AltiumBridge()
        bridge._managed_enabled = True
        bridge.config.script_path = str(main.DEFAULT_SCRIPT_PATH)
        capabilities = frozenset({"run_drc"})
        endpoint = ManagedEndpoint(42, "b" * 32, "test-build", "26.11", capabilities, capabilities)
        observed = asyncio.Event()

        async def watch(abort):
            self.assertEqual(main._managed_watch_pid.get(), endpoint.pid)
            abort.set()
            observed.set()

        async def execute(_endpoint, request_id, _command, _params, _timeout, before_send, **options):
            self.assertIn("heartbeat", options)
            before_send()
            await asyncio.wait_for(observed.wait(), 1)
            atomic_json(self.response, {"success": True, "request_id": request_id})
            raise ManagedOutcomeUnknown("lost response")

        ready = AsyncMock(side_effect=[False, True])
        with patch.object(bridge._managed, "endpoint", new=AsyncMock(return_value=endpoint)), \
                patch.object(bridge._managed, "native_started", new=ready), \
                patch.object(bridge._managed, "execute", side_effect=execute), \
                patch.object(bridge._managed, "response", new=AsyncMock(return_value=None)), \
                patch.object(bridge, "_execute_watched", new=AsyncMock()) as script:
            result = await bridge.execute_command("run_drc", {}, watcher=watch)
            self.assertEqual(result["execution_state"], "unknown")
            self.assertEqual(ready.await_count, 2)
            self.assertFalse((await bridge.inspect_command_status())["terminal_response_available"])
            self.assertEqual((await bridge.execute_command("run_drc", {}, watcher=watch))["execution_state"], "unknown")
            script.assert_not_awaited()

    async def test_managed_silk_export_binds_distinct_files_to_their_receipts(self):
        bridge = main.AltiumBridge()
        bridge._managed_enabled = True
        bridge.config.script_path = str(main.DEFAULT_SCRIPT_PATH)
        command = "export_silkscreen_data"
        endpoint = ManagedEndpoint(42, "b" * 32, "test-build", "26.11", frozenset({command}))
        remembered = str(self.root / "Remembered.PcbDoc")
        (self.root / "last_board.txt").write_text(remembered + "\n", encoding="utf-8-sig")

        async def execute(_endpoint, request_id, native_command, params, _timeout, before_send):
            self.assertEqual(native_command, command)
            output = self.root / f"silk_data-{request_id}.txt"
            self.assertEqual(params, {"silkscreen_output_file": str(output), "remembered_board_path": remembered})
            before_send()
            self.assertEqual(bridge._pending.load()["silkscreen_output_file"], str(output))
            return "terminal", {"success": True, "result": {"file": str(output)}}

        with patch.object(bridge._managed, "endpoint", new=AsyncMock(return_value=endpoint)), \
                patch.object(bridge._managed, "execute", side_effect=execute), \
                patch.object(bridge, "_execute_command_locked", new=AsyncMock()) as script:
            first = await bridge.execute_command(command, {})
            second = await bridge.execute_command(command, {})
        self.assertNotEqual(first["result"]["file"], second["result"]["file"])
        script.assert_not_awaited()
        self.assertIsNone(bridge._pending.load())

    async def test_silk_check_and_geometry_export_share_the_owner(self):
        bridge = main.AltiumBridge()
        board = str(self.root / "Exact.PcbDoc")
        export = self.root / "silk_data.txt"
        commands = []

        async def execute(command, _params):
            self.assertTrue(bridge._command_lock.locked())
            commands.append(command)
            if command == "check_silkscreen":
                return {"success": True, "result": {"board": board, "checked_count": 0}}
            main.write_altium_text(export, f"V|1\nB|{board}\n")
            return {"success": True, "result": {"file": str(export)}}

        with patch.object(main, "altium_bridge", bridge), \
                patch.object(main, "_silk_snapshot", {"board": None, "time": 0.0}), \
                patch.object(bridge, "_execute_under_owner", side_effect=execute):
            result = json.loads(await main.check_silkscreen(None))
        self.assertEqual(result["board"], board)
        self.assertEqual(commands, ["check_silkscreen", "export_silkscreen_data"])

    async def test_unresolved_temporary_native_spec_is_retained_for_reconciliation(self):
        bridge = main.AltiumBridge()
        bridge._managed_enabled = True
        bridge.config.script_path = str(main.DEFAULT_SCRIPT_PATH)
        command = "place_copper"
        endpoint = ManagedEndpoint(42, "b" * 32, "test-build", "26.11", frozenset({command}))

        async def timeout(_endpoint, request_id, native_command, params, _timeout, before_send):
            self.assertEqual(native_command, command)
            before_send()
            held = bridge._pending.load()
            self.assertEqual(held["request_id"], request_id)
            self.assertEqual(held["temporary_spec_file"], params["copper_spec_file"])
            raise ManagedOutcomeUnknown("lost response")

        with patch.object(bridge._managed, "endpoint", new=AsyncMock(return_value=endpoint)), \
                patch.object(bridge._managed, "execute", side_effect=timeout):
            result = await bridge.execute_with_temporary_spec(command, {}, "copper_spec_file", "copper_spec_", "exact input\n")
        spec = Path(result["pending_command"]["temporary_spec_file"])
        self.assertEqual(main.read_altium_text(spec), "exact input\n")
        terminal = {"success": True, "request_id": result["request_id"]}
        with patch.object(bridge._managed, "response", new=AsyncMock(return_value=terminal)):
            self.assertIsNone(await bridge._reconcile_pending_command())
        self.assertFalse(spec.exists())

    def test_pcb_library_cannot_replace_the_remembered_board(self):
        board = str(self.root / "Exact.PcbDoc")
        main.AltiumBridge._remember_managed_target({"managed_board_path": board})
        main.AltiumBridge._remember_managed_target({"managed_board_path": str(self.root / "Parts.PcbLib")})
        self.assertEqual(main.read_altium_text(self.root / "last_board.txt"), board + "\n")

    def stage_inventory_tables(self, directory):
        staging = directory / "native-inventory"
        staging.mkdir()
        for table in ("layers", "connections", "nets", "rules", "tracks", "vias"):
            (staging / f"{table}.tsv").write_text(table, encoding="utf-8")

    async def test_late_managed_undo_formats_the_original_capture_under_owner(self):
        bridge = main.AltiumBridge()
        directory = self.root / "undo"
        directory.mkdir()
        self.stage_inventory_tables(directory)
        operation_id = "a" * 32
        capture_id = "b" * 32
        params = {"operation": "undo", "operation_directory": str(directory), "snapshot_id": "new-inventory",
                  "expected_board": r"D:\fixtures\OnlyThisBoard.PcbDoc"}
        atomic_json(directory / "operation-status.json", {
            "phase": "native_undo_complete_inventory_pending", "completed_rows": 1, "request_id": operation_id,
        })
        terminal = {"success": True, "request_id": operation_id,
                    "result": {"undo_requested": 1, "saved": False, "needs_routing_format": True,
                               "snapshot_id": params["snapshot_id"]}}
        endpoint = ManagedEndpoint(42, "b" * 32, "test-build", "26.11", frozenset({"pcb_routing_undo"}))
        bridge._pending.write({"request_id": operation_id, "transport": "managed", "command": "pcb_routing_undo",
                               "pid": endpoint.pid, "instance_id": endpoint.instance_id, "build": endpoint.build,
                               "routing_inventory_context": params})

        async def capture(command, arguments, _timeout):
            self.assertTrue(bridge._command_lock.locked())
            self.assertEqual(command, "pcb_routing")
            self.assertEqual(arguments, {**params, "operation": "format_managed_inventory"})
            atomic_json(directory / "format-result.json", {"request_id": capture_id, "snapshot_id": params["snapshot_id"]})
            return {"success": True, "request_id": capture_id,
                    "result": {"formatted": True, "snapshot_id": params["snapshot_id"]}}

        inventory = {"board": {"board_file": params["expected_board"], "snapshot_id": params["snapshot_id"]}}
        with patch.object(bridge._managed, "response", new=AsyncMock(return_value=terminal)), \
                patch.object(bridge._managed, "endpoint", new=AsyncMock(return_value=endpoint)), \
                patch.object(bridge, "_execute_command_locked", side_effect=capture) as script, \
                patch.object(main.routing_audit, "read_inventory", return_value=inventory):
            async with bridge.exclusive_execution(bridge_script=True) as problem:
                self.assertIsNone(problem)
            script.assert_awaited_once()
        status = json.loads((directory / "operation-status.json").read_text(encoding="utf-8-sig"))
        self.assertEqual(bridge.command_status(), {"pending": False})
        self.assertEqual(status["format_request_id"], capture_id)
        self.assertEqual(status["phase"], "complete_compare_restoration_required")

    async def test_managed_snapshot_formats_the_existing_capture_without_reading_the_board_again(self):
        bridge = main.AltiumBridge()
        capture_id, format_id = "a" * 32, "b" * 32
        params = {"operation": "snapshot", "operation_directory": str(self.root),
                  "snapshot_id": "d" * 32, "expected_board": r"D:\fixtures\Snapshot.PcbDoc"}
        status_path = self.root / "operation-status.json"
        self.stage_inventory_tables(self.root)
        atomic_json(status_path, {"request_id": capture_id, "phase": "native_snapshot_complete_format_pending"})
        captured = {"success": True, "request_id": capture_id, "result": {
            "exported": True, "snapshot_id": params["snapshot_id"], "needs_routing_format": True}}
        endpoint = ManagedEndpoint(42, "b" * 32, "test-build", "26.11", frozenset({"pcb_routing_snapshot"}))
        inventory = {"board": {"board_file": params["expected_board"], "snapshot_id": params["snapshot_id"]}}

        async def format_capture(command, arguments, _timeout):
            self.assertTrue(bridge._command_lock.locked())
            self.assertEqual(command, "pcb_routing")
            self.assertEqual(arguments, {**params, "operation": "format_managed_inventory"})
            atomic_json(self.root / "format-result.json", {"request_id": format_id, "snapshot_id": params["snapshot_id"]})
            return {"success": True, "request_id": format_id,
                    "result": {"formatted": True, "snapshot_id": params["snapshot_id"]}}

        bridge._pending.write({"request_id": capture_id, "transport": "managed", "command": "pcb_routing_snapshot",
                               "pid": endpoint.pid, "instance_id": endpoint.instance_id, "build": endpoint.build,
                               "routing_inventory_context": params})
        with patch.object(bridge._managed, "response", new=AsyncMock(return_value=captured)), \
                patch.object(bridge._managed, "endpoint", new=AsyncMock(return_value=endpoint)), \
                patch.object(bridge, "_execute_command_locked", side_effect=format_capture) as script, \
                patch.object(main.routing_audit, "read_inventory", return_value=inventory):
            async with bridge.exclusive_execution(bridge_script=True) as problem:
                self.assertIsNone(problem)
            script.assert_awaited_once()
        self.assertEqual(bridge.command_status(), {"pending": False})
        status = json.loads(status_path.read_text(encoding="utf-8-sig"))
        self.assertEqual((status["phase"], status["format_request_id"]), ("complete", format_id))

    async def test_late_formatter_reply_publishes_without_the_original_editor(self):
        bridge = main.AltiumBridge()
        self.stage_inventory_tables(self.root)
        capture_id, format_id = "a" * 32, "b" * 32
        params = {"operation": "snapshot", "operation_directory": str(self.root),
                  "snapshot_id": "d" * 32, "expected_board": r"D:\fixtures\Snapshot.PcbDoc"}
        status_path = self.root / "operation-status.json"
        atomic_json(status_path, {"request_id": capture_id, "phase": "native_snapshot_complete_format_pending"})
        endpoint = ManagedEndpoint(42, "c" * 32, "test-build", "26.11", frozenset({"pcb_routing_snapshot"}))
        bridge._stage_routing_inventory(params, {"success": True, "request_id": capture_id, "result": {
            "exported": True, "snapshot_id": params["snapshot_id"], "needs_routing_format": True}},
            {"pid": endpoint.pid, "instance_id": endpoint.instance_id, "build": endpoint.build})
        bridge._pending.write({"request_id": format_id, "command": "pcb_routing", "operation": "format_managed_inventory",
                               "operation_directory": str(self.root)})
        atomic_json(self.root / "format-result.json", {"request_id": format_id, "snapshot_id": params["snapshot_id"]})
        atomic_json(self.response, {"success": True, "request_id": format_id,
                                    "result": {"formatted": True, "snapshot_id": params["snapshot_id"]}})
        inventory = {"board": {"board_file": params["expected_board"], "snapshot_id": params["snapshot_id"]}}
        probe = AsyncMock(return_value=None)
        with patch.object(bridge._managed, "endpoint", new=probe), \
                patch.object(bridge, "_execute_command_locked", new=AsyncMock()) as script, \
                patch.object(main.routing_audit, "read_inventory", return_value=inventory):
            async with bridge.exclusive_execution(bridge_script=True) as problem:
                self.assertIsNone(problem)
            script.assert_not_awaited()
        probe.assert_not_awaited()
        self.assertEqual(bridge.command_status(), {"pending": False})
        self.assertEqual(json.loads(status_path.read_text(encoding="utf-8-sig"))["format_request_id"], format_id)
        self.assertEqual((self.root / "vias.tsv").read_bytes(), (self.root / "native-inventory" / "vias.tsv").read_bytes())

    async def test_capture_keeps_editor_owner_until_focus_is_restored(self):
        bridge = main.AltiumBridge()
        pixels_started, finish_pixels = asyncio.Event(), asyncio.Event()
        commands = []

        async def editor(command, params, _timeout):
            self.assertTrue(bridge._command_lock.locked())
            commands.append((command, params))
            return {"success": True}

        async def capture(*, execute):
            await execute("focus_document", {"path": "capture.PcbDoc"})
            pixels_started.set()
            await finish_pixels.wait()
            await execute("focus_document", {"path": "previous.SchDoc"})
            return "captured"

        with patch.object(main, "altium_bridge", bridge), \
                patch.object(bridge, "_execute_command_locked", side_effect=editor):
            screenshot = asyncio.create_task(main._capture_with_editor_owner(capture))
            await asyncio.wait_for(pixels_started.wait(), 1)
            competing = asyncio.create_task(bridge.execute_command("list_open_documents", {}))
            await asyncio.sleep(0)
            self.assertEqual(len(commands), 1)
            finish_pixels.set()
            self.assertEqual(await screenshot, "captured")
            self.assertTrue((await competing)["success"])
        self.assertEqual(commands, [("focus_document", {"path": "capture.PcbDoc"}),
                                    ("focus_document", {"path": "previous.SchDoc"}), ("list_open_documents", {})])

    async def test_guarded_batch_disconnect_keeps_its_receipt_and_owner(self):
        bridge = main.AltiumBridge()
        bridge._managed_enabled = True
        bridge.config.script_path = str(main.DEFAULT_SCRIPT_PATH)
        endpoint = ManagedEndpoint(42, "b" * 32, "test-build", "26.11", frozenset({"pcb_routing_batch"}))
        sent, release = asyncio.Event(), asyncio.Event()

        async def execute(_endpoint, _id, _command, _params, _timeout, before_send):
            before_send()
            sent.set()
            await release.wait()
            raise ManagedOutcomeUnknown("lost response")

        with patch.object(bridge._managed, "endpoint", new=AsyncMock(return_value=endpoint)), \
                patch.object(bridge._managed, "execute", side_effect=execute) as managed, \
                patch.object(bridge._managed, "response", new=AsyncMock(return_value=None)), \
                patch.object(bridge, "_execute_command_locked", new=AsyncMock()) as script:
            params = {"operation": "batch"}
            caller = asyncio.create_task(bridge.execute_command("pcb_routing", params))
            await asyncio.wait_for(sent.wait(), 1)
            try:
                caller.cancel()
                with self.assertRaises(asyncio.CancelledError):
                    await caller
                self.assertTrue(bridge._command_lock.locked())
                self.assertTrue(bridge.command_status()["pending"])
            finally:
                release.set()
            retry = await bridge.execute_command("pcb_routing", params)
            self.assertEqual(retry["execution_state"], "unknown")
            self.assertEqual(retry["pending_command"], bridge._pending.load())
            managed.assert_awaited_once()
            script.assert_not_awaited()

    async def test_managed_mode_keeps_the_loaded_guarded_routing_bundle(self):
        bridge = main.AltiumBridge()
        bridge._managed_enabled = True
        bundle = self.enable_resident(bridge)
        resident = ResidentSession.start(self.root, bundle.stem.rsplit("_", 1)[-1],
                                         bridge.config.altium_exe_path)
        resident.ready.touch()
        sdk_endpoint = AsyncMock()
        script = AsyncMock(return_value={"success": True})
        with patch.object(bridge, "_resident_may_own_marker", return_value=True), \
                patch.object(bridge._managed, "endpoint", new=sdk_endpoint), \
                patch.object(bridge, "_execute_command_locked", new=script):
            result = await bridge.execute_command("get_unrouted_connections", {})
        self.assertTrue(result["success"])
        self.assertTrue(resident.lease.exists())
        sdk_endpoint.assert_not_awaited()
        script.assert_awaited_once()

    def test_resident_build_uses_the_command_group_for_the_default_bridge(self):
        bridge = main.AltiumBridge()
        bridge._resident_enabled = True
        bridge.config.script_path = str(main.DEFAULT_SCRIPT_PATH)
        bundle = self.root / "bridge.pas"
        with patch.object(main.script_bundle, "ensure_bundle", return_value=bundle) as build:
            for command, group in (
                ("get_layout", "placement"), ("check_placement", "placement"),
                ("get_component_pins", "placement"), ("get_net_connections", "placement"),
                ("get_schematic_pins", "schematic"), ("create_symbols_batch", "symbols"),
                ("list_open_documents", "routing"),
            ):
                self.assertEqual(bridge._resident_bundle(command), bundle)
                build.assert_called_with(bridge.config.script_path, self.root / "bridge",
                                         resident=True, resident_group=group)
            build.reset_mock()
            self.assertIsNone(bridge._resident_bundle("save_current_document"))
            build.assert_not_called()

    def test_resident_build_failure_only_disables_the_failed_group(self):
        bridge = main.AltiumBridge()
        self.enable_resident(bridge)
        routing_bundle = self.root / "routing_123456abcdef.pas"
        with patch.object(main.script_bundle, "ensure_bundle", side_effect=[
            ValueError("bad symbols unit"), routing_bundle,
        ]) as build:
            self.assertIsNone(bridge._resident_bundle("create_schematic_symbol"))
            self.assertIsNone(bridge._resident_bundle("get_symbol_primitives"))
            self.assertEqual(bridge._resident_bundle("pcb_routing"), routing_bundle)
        self.assertEqual(build.call_count, 2)

    async def test_resident_start_failure_only_disables_the_failed_group(self):
        bridge = main.AltiumBridge()
        bundle = self.enable_resident(bridge)

        async def one_shot(command):
            self.reply(self.claim())
            return True

        with patch.object(bridge, "_launch_bridge_file", return_value=False), \
                patch.object(bridge, "run_altium_script", side_effect=one_shot):
            result = await bridge.execute_command("create_symbols_batch", {})
        self.assertTrue(result["success"])
        self.assertIsNone(bridge._resident_bundle("get_symbol_primitives"))
        self.assertEqual(bridge._resident_bundle("pcb_routing"), bundle)

    async def test_resident_reused_by_separate_servers_and_drained_for_sandbox(self):
        first, second = main.AltiumBridge(), main.AltiumBridge()
        bundle = self.enable_resident(first)
        second._resident_enabled = True
        second.config.script_path = str(main.DEFAULT_SCRIPT_PATH)
        leases = []

        async def native():
            session = ResidentSession.load(self.root)
            leases.append(session)
            session.ready.touch()
            try:
                while session.lease.exists():
                    if session.request.exists():
                        self.reply(self.claim(session.request))
                    await asyncio.sleep(.001)
            finally:
                session.ready.unlink()

        workers = []

        def launch(path, entry):
            self.assertEqual((path, entry), (bundle, "RunResident"))
            workers.append(asyncio.create_task(native()))
            return True

        with patch.object(first, "_launch_bridge_file", side_effect=launch) as boot, \
                patch.object(second, "_launch_bridge_file") as unexpected:
            try:
                self.assertTrue((await first.execute_command("list_open_documents", {}))["success"])
                self.assertTrue((await second.execute_command("pcb_routing", {"operation": "snapshot"}))["success"])
                async with second.exclusive_execution() as problem:
                    self.assertIsNone(problem)
                    self.assertFalse(leases[0].lease.exists())
                    self.assertFalse(leases[0].ready.exists())
                boot.assert_called_once()
                unexpected.assert_not_called()
            finally:
                for worker in workers:
                    worker.cancel()
                await asyncio.gather(*workers, return_exceptions=True)

    async def test_stale_resident_mailbox_withdrawn_before_one_shot_fallback(self):
        bridge = main.AltiumBridge()
        self.enable_resident(bridge)
        executable = os.path.normcase(os.path.normpath(bridge.config.altium_exe_path))
        stale = ResidentSession.start(self.root, "123456abcdef", executable)
        stale.ready.touch()

        async def launch(command):
            self.assertEqual(command, "pcb_routing")
            self.assertFalse(stale.request.exists())
            self.assertFalse(stale.lease.exists())
            self.reply(self.claim())
            return True

        with patch.object(bridge, "run_altium_script", side_effect=launch) as one_shot, \
                patch.object(main.AltiumBridge, "_resident_may_own_marker", return_value=False), \
                patch.object(bridge, "_launch_bridge_file") as resident_launch:
            result = await bridge.execute_command("pcb_routing", {"operation": "batch"})
        self.assertTrue(result["success"])
        one_shot.assert_awaited_once()
        resident_launch.assert_not_called()

    async def test_live_resident_can_finish_ui_work_before_claiming_next_request(self):
        bridge = main.AltiumBridge()
        self.enable_resident(bridge)
        executable = os.path.normcase(os.path.normpath(bridge.config.altium_exe_path))
        session = ResidentSession.start(self.root, "123456abcdef", executable)
        session.ready.touch()
        settling = session.settling
        settling.touch()

        async def resume_polling():
            while not session.request.exists():
                await asyncio.sleep(.002)
            await asyncio.sleep(.1)
            settling.unlink(missing_ok=True)
            if session.request.exists():
                self.reply(self.claim(session.request))

        async def launch(command):
            self.reply(self.claim())
            return True

        with patch.object(main, "RESIDENT_SETTLING_PICKUP_TIMEOUT", .5), \
                patch.object(bridge, "run_altium_script", side_effect=launch) as one_shot:
            worker = asyncio.create_task(resume_polling())
            try:
                result = await bridge.execute_command("create_pcb_rule", {})
                self.assertTrue(result["success"])
                one_shot.assert_not_called()
            finally:
                worker.cancel()
                await asyncio.gather(worker, return_exceptions=True)

    async def test_resident_switch_waits_for_the_old_group_to_finish_ui_work(self):
        bridge = main.AltiumBridge()
        placement_bundle = self.enable_resident(bridge)
        executable = os.path.normcase(os.path.normpath(bridge.config.altium_exe_path))
        old = ResidentSession.start(self.root, "000000000000", executable)
        old.ready.touch()
        old.settling.touch()
        finished = asyncio.Event()

        async def finish_old():
            while old.lease.exists():
                await asyncio.sleep(.002)
            await asyncio.sleep(.1)
            old.ready.unlink()
            old.settling.unlink()
            finished.set()

        def launch(bundle, entry):
            self.assertTrue(finished.is_set())
            self.assertEqual((bundle, entry), (placement_bundle, "RunResident"))
            current = ResidentSession.load(self.root)
            self.assertNotEqual(old.token, current.token)
            self.reply(self.claim(current.request))
            return True

        with patch.object(main, "RESIDENT_SETTLING_PICKUP_TIMEOUT", .5), \
                patch.object(bridge, "_launch_bridge_file", side_effect=launch) as boot, \
                patch.object(bridge, "run_altium_script") as one_shot:
            worker = asyncio.create_task(finish_old())
            try:
                self.assertTrue((await bridge.execute_command("get_layout", {}))["success"])
                boot.assert_called_once()
                one_shot.assert_not_called()
            finally:
                worker.cancel()
                await asyncio.gather(worker, return_exceptions=True)

    async def test_resident_switch_timeout_leaves_the_next_request_unstarted(self):
        bridge = main.AltiumBridge()
        self.enable_resident(bridge)
        executable = os.path.normcase(os.path.normpath(bridge.config.altium_exe_path))
        retiring = ResidentSession.start(self.root, "000000000000", executable)
        retiring.ready.touch()
        retiring.settling.touch()
        with patch.object(main, "RESIDENT_SETTLING_PICKUP_TIMEOUT", .08), \
                patch.object(main.AltiumBridge, "_resident_may_own_marker", return_value=True), \
                patch.object(bridge, "_launch_bridge_file") as boot, \
                patch.object(bridge, "run_altium_script") as one_shot:
            for _ in range(2):
                result = await bridge.execute_command("get_layout", {})
                self.assertEqual(result["execution_state"], "not_started")
            async with bridge.exclusive_execution() as problem:
                self.assertEqual(problem["execution_state"], "not_started")
        self.assertEqual(bridge.command_status(), {"pending": False})
        self.assertFalse(retiring.lease.exists())
        self.assertTrue(retiring.ready.exists())
        self.assertTrue(retiring.settling.exists())
        boot.assert_not_called()
        one_shot.assert_not_called()

    async def test_reuse_timeout_withdraws_unclaimed_work_without_launching_behind_ui(self):
        bridge = main.AltiumBridge()
        self.enable_resident(bridge)
        executable = os.path.normcase(os.path.normpath(bridge.config.altium_exe_path))
        active = ResidentSession.start(self.root, "123456abcdef", executable)
        active.ready.touch()
        active.settling.touch()
        with patch.object(main, "RESIDENT_SETTLING_PICKUP_TIMEOUT", .08), \
                patch.object(main.AltiumBridge, "_resident_may_own_marker", return_value=True), \
                patch.object(bridge, "_launch_bridge_file") as boot, \
                patch.object(bridge, "run_altium_script") as one_shot:
            result = await bridge.execute_command("create_pcb_rule", {})
        self.assertEqual(result["execution_state"], "not_started")
        self.assertEqual(bridge.command_status(), {"pending": False})
        self.assertFalse(active.request.exists())
        self.assertFalse(active.lease.exists())
        self.assertTrue(active.ready.exists())
        boot.assert_not_called()
        one_shot.assert_not_called()

    async def test_retirement_removes_settling_markers_from_a_dead_process(self):
        stale = ResidentSession.start(self.root, "000000000000", "X2.EXE")
        stale.ready.touch()
        stale.settling.touch()
        with patch.object(main, "RESIDENT_SETTLING_PICKUP_TIMEOUT", .08), \
                patch.object(main.AltiumBridge, "_resident_may_own_marker", return_value=False):
            self.assertTrue(await main.AltiumBridge._retire_resident(stale, defer_if_live=True))
        self.assertFalse(stale.lease.exists())
        self.assertFalse(stale.ready.exists())
        self.assertFalse(stale.settling.exists())

    async def test_sandbox_does_not_start_behind_the_idle_bridge_message_pump(self):
        bridge = main.AltiumBridge()
        idle = ResidentSession.start(self.root, "000000000000", "X2.EXE")
        idle.ready.touch()
        with patch.object(main.AltiumBridge, "_resident_may_own_marker", return_value=True):
            async with bridge.exclusive_execution() as problem:
                self.assertEqual(problem["execution_state"], "not_started")
        self.assertFalse(idle.lease.exists())
        self.assertTrue(idle.ready.exists())

    def test_only_processes_older_than_the_ready_marker_can_own_it(self):
        session = ResidentSession.start(self.root, "000000000000", str(self.root / "X2.EXE"))
        session.ready.touch()
        written = session.ready.stat().st_mtime
        with patch.object(main.win_processes, "pids_by_name", return_value=[123]), \
                patch.object(main.win_processes, "image_path", return_value=session.executable), \
                patch.object(main.win32api, "OpenProcess") as open_process, \
                patch.object(main.win32process, "GetProcessTimes", side_effect=[
                    {"CreationTime": datetime.fromtimestamp(written - 1, timezone.utc)},
                    {"CreationTime": datetime.fromtimestamp(written + 1, timezone.utc)},
                    OSError("unknown"),
                ]):
            self.assertTrue(main.AltiumBridge._resident_may_own_marker(session))
            self.assertFalse(main.AltiumBridge._resident_may_own_marker(session))
            self.assertTrue(main.AltiumBridge._resident_may_own_marker(session))
            self.assertEqual(open_process.return_value.Close.call_count, 3)
        with patch.object(main.win_processes, "pids_by_name", return_value=[123]), \
                patch.object(main.win_processes, "image_path", return_value=str(self.root / "other" / "X2.EXE")):
            self.assertFalse(main.AltiumBridge._resident_may_own_marker(session))

    async def test_late_routing_response_keeps_handoff_protected(self):
        bridge = main.AltiumBridge()
        self.enable_resident(bridge)
        active = None
        request = None

        def launch(bundle, entry):
            nonlocal active, request
            active = ResidentSession.load(self.root)
            active.ready.touch()
            active.settling.touch()
            request = self.claim(active.request)
            return True

        with patch.object(main, "ROUTING_MUTATION_TIMEOUT", .025), \
                patch.object(main, "RESIDENT_SETTLING_PICKUP_TIMEOUT", .08), \
                patch.object(main.AltiumBridge, "_resident_may_own_marker", return_value=True), \
                patch.object(bridge, "_launch_bridge_file", side_effect=launch) as boot, \
                patch.object(bridge, "run_altium_script") as one_shot:
            timed_out = await bridge.execute_command("pcb_routing", {"operation": "batch"}, timeout=.025)
            self.assertEqual(timed_out["execution_state"], "unknown")
            self.assertTrue(bridge.command_status()["pending"])
            self.reply(request)
            next_request = await bridge.execute_command("get_layout", {})
            self.assertEqual(next_request["execution_state"], "not_started")
            self.assertEqual(bridge.command_status(), {"pending": False})
            boot.assert_called_once()
            one_shot.assert_not_called()
        self.assertTrue(active.ready.exists())
        self.assertTrue(active.settling.exists())

    async def test_response_timeout_keeps_exchange_locked_until_stop_settles(self):
        bridge = main.AltiumBridge()
        stop_sent = asyncio.Event()

        async def launch(command):
            self.claim()
            return True

        async def stop():
            stop_sent.set()

        with patch.object(bridge, "run_altium_script", side_effect=launch), \
                patch.object(bridge, "stop_script_debugger", side_effect=stop), \
                patch.object(bridge, "STOP_SETTLE", .08):
            task = asyncio.create_task(bridge.execute_command("edit", {}, timeout=.025))
            try:
                await asyncio.wait_for(stop_sent.wait(), 1)
                self.assertTrue(bridge._command_lock.locked())
                self.assertFalse(task.done())
                self.assertEqual((await task)["execution_state"], "unknown")
            finally:
                await asyncio.gather(task, return_exceptions=True)

    async def test_released_resident_ends_the_settling_wait_without_stealing_request(self):
        session = ResidentSession.start(self.root, "123456abcdef", "X2.EXE")
        session.ready.touch()
        session.settling.touch()
        session.request.touch()

        async def release():
            await asyncio.sleep(.09)
            session.lease.unlink()

        with patch.object(main, "RESIDENT_SETTLING_PICKUP_TIMEOUT", 5):
            worker = asyncio.create_task(release())
            started, _ = await asyncio.gather(
                asyncio.wait_for(main.AltiumBridge._wait_for_start(.04, session.request, resident=session), .6),
                worker,
            )
        self.assertFalse(started)
        self.assertTrue(session.request.exists())

    async def test_resident_claim_at_pickup_deadline_is_not_replayed(self):
        bridge = main.AltiumBridge()
        self.enable_resident(bridge)
        executable = os.path.normcase(os.path.normpath(bridge.config.altium_exe_path))
        session = ResidentSession.start(self.root, "123456abcdef", executable)
        session.ready.touch()

        async def pickup_deadline(timeout, path, *, resident):
            self.assertEqual(path, session.request)
            self.assertEqual(resident, session)
            self.reply(self.claim(path))
            return False

        with patch.object(bridge, "_wait_for_start", side_effect=pickup_deadline), \
                patch.object(bridge, "run_altium_script") as one_shot:
            result = await bridge.execute_command("pcb_routing", {"operation": "batch"})
        self.assertTrue(result["success"])
        one_shot.assert_not_called()

    async def test_clients_share_an_os_writer_lock(self):
        active = 0
        maximum = 0
        jobs = []

        async def launch(command):
            nonlocal active, maximum
            request = self.claim()
            active += 1
            maximum = max(maximum, active)

            async def complete():
                nonlocal active
                await asyncio.sleep(0.02)
                active -= 1
                self.reply(request)

            jobs.append(asyncio.create_task(complete()))
            return True

        first, second = main.AltiumBridge(), main.AltiumBridge()
        with patch.object(main.AltiumBridge, "run_altium_script", side_effect=launch):
            replies = await asyncio.gather(
                first.execute_command("one", {}, timeout=1), second.execute_command("two", {}, timeout=1),
            )
            await asyncio.gather(*jobs)
        self.assertEqual(maximum, 1)
        self.assertEqual([r["result"] for r in replies], ["one", "two"])
        self.assertNotEqual(replies[0]["request_id"], replies[1]["request_id"])

    async def test_legacy_fork_lock_blocks_request_publication(self):
        legacy = main.ExchangeLock(self.root / "command.lock")
        self.assertTrue(await legacy.acquire(1))
        bridge = main.AltiumBridge()

        async def complete(command):
            self.reply(self.claim())
            return True

        with patch.object(bridge, "run_altium_script", side_effect=complete) as launch:
            task = asyncio.create_task(bridge.execute_command("edit", {}, timeout=1))
            try:
                await asyncio.sleep(0.02)
                launch.assert_not_called()
                self.assertFalse(self.request.exists())
            finally:
                legacy.release()
            self.assertTrue((await task)["success"])

    async def test_wrong_response_id_blocks_next_launch(self):
        async def launch(command):
            self.claim()
            atomic_json(self.response, {"success": True, "request_id": "wrong"})
            return True

        bridge = main.AltiumBridge()
        with patch.object(bridge, "run_altium_script", side_effect=launch) as launcher:
            first = await bridge.execute_command("edit", {}, timeout=0.025)
            second = await bridge.execute_command("edit", {}, timeout=0.025)
        self.assertEqual(first["execution_state"], "unknown")
        self.assertFalse(second["success"])
        self.assertEqual(launcher.await_count, 1)
        self.assertFalse(bridge.command_status()["terminal_response_available"])

    async def test_routing_mutation_and_native_drc_can_exceed_standard_timeout(self):
        jobs = []

        async def launch(command):
            request = self.claim()

            async def complete():
                await asyncio.sleep(0.04)
                self.reply(request)

            jobs.append(asyncio.create_task(complete()))
            return True

        bridge = main.AltiumBridge()
        with patch.object(bridge, "run_altium_script", side_effect=launch):
            for operation in ("batch", "native_drc"):
                with self.subTest(operation=operation):
                    result = await bridge.execute_command("pcb_routing", {"operation": operation}, timeout=0.01)
                    self.assertTrue(result["success"])
                    self.assertEqual(len(result["request_id"]), 32)
            await asyncio.gather(*jobs)

    async def test_terminal_response_clears_pending_across_restart(self):
        for legacy in (False, True):
            with self.subTest(legacy=legacy):
                bridge = main.AltiumBridge()

                async def abandon(command):
                    self.claim()
                    return True

                with patch.object(bridge, "run_altium_script", side_effect=abandon):
                    first = await bridge.execute_command("edit", {}, timeout=0.015)
                request_id = first["request_id"]
                target = self.root / f"response-{request_id}.json" if legacy else self.response
                atomic_json(target, dict(success=True, request_id=request_id))

                restarted = main.AltiumBridge()
                self.assertTrue(restarted.command_status()["terminal_response_available"])

                async def complete(command):
                    self.reply(self.claim())
                    return True

                with patch.object(restarted, "run_altium_script", side_effect=complete) as launch:
                    self.assertTrue((await restarted.execute_command("read", {}, timeout=0.1))["success"])
                launch.assert_awaited_once()
                self.assertTrue((self.root / f"completed-{request_id}.json").is_file())
                self.assertTrue((self.root / f"response-{request_id}.json").is_file())
                self.assertFalse(restarted.command_status()["pending"])

    async def test_cancellation_keeps_lock_until_native_completion(self):
        launched, release = asyncio.Event(), asyncio.Event()
        jobs = []

        async def launch(command):
            request = self.claim()

            async def complete():
                if request["command"] == "first":
                    launched.set()
                    await release.wait()
                self.reply(request)

            jobs.append(asyncio.create_task(complete()))
            return True

        bridge = main.AltiumBridge()
        with patch.object(bridge, "run_altium_script", side_effect=launch):
            first = asyncio.create_task(bridge.execute_command("first", {}, timeout=1))
            await launched.wait()
            first.cancel()
            with self.assertRaises(asyncio.CancelledError):
                await first
            second = asyncio.create_task(bridge.execute_command("second", {}, timeout=1))
            try:
                await asyncio.sleep(0.02)
                self.assertEqual(len(jobs), 1)
            finally:
                release.set()
            self.assertTrue((await second)["success"])
            await asyncio.gather(*jobs)

    async def test_sandbox_keeps_shared_lock_after_client_cancellation(self):
        bridge, second = main.AltiumBridge(), main.AltiumBridge()
        started, complete = asyncio.Event(), asyncio.Event()

        @main._serialized_sandbox
        async def sandbox_operation():
            started.set()
            await complete.wait()

        async def launch(command):
            self.reply(self.claim())
            return True

        with patch.object(main, "altium_bridge", bridge), patch.object(second, "run_altium_script", side_effect=launch) as launch:
            task = asyncio.create_task(sandbox_operation())
            await started.wait()
            task.cancel()
            with self.assertRaises(asyncio.CancelledError):
                await task
            following = asyncio.create_task(second.execute_command("read", {}, timeout=1))
            try:
                await asyncio.sleep(0.025)
                launch.assert_not_awaited()
            finally:
                complete.set()
            self.assertTrue((await following)["success"])

    async def test_waits_for_transient_hung_state_before_rejecting_a_command(self):
        bridge = main.AltiumBridge()

        async def launch(command):
            self.reply(self.claim())
            return True

        with (
            patch.object(main.sandbox, "altium_hung", side_effect=[True, False]),
            patch.object(bridge, "run_altium_script", side_effect=launch),
        ):
            self.assertTrue((await bridge.execute_command("read", {}, timeout=1))["success"])

    async def test_drc_refuses_existing_dialog_before_publishing_request(self):
        import drc

        bridge = main.AltiumBridge()
        with (patch.object(main, "altium_bridge", bridge),
              patch.object(drc, "find_dialog", return_value=123),
              patch.object(bridge, "run_altium_script", new=AsyncMock()) as launch):
            reply = json.loads(await main.run_drc(None))
        self.assertFalse(reply["success"])
        self.assertIn("already open", reply["error"])
        launch.assert_not_awaited()
        self.assertFalse(self.request.exists())

    async def test_drc_driver_waits_for_the_queued_command_to_start(self):
        import drc

        first, bridge = main.AltiumBridge(), main.AltiumBridge()
        first_started, first_complete = asyncio.Event(), asyncio.Event()
        drc_request = None
        driver_started = asyncio.Event()

        async def launch_first(command):
            request = self.claim()
            first_started.set()
            await first_complete.wait()
            self.reply(request)
            return True

        async def launch_drc(command):
            nonlocal drc_request
            drc_request = self.claim()
            return True

        async def drive(outcome, *_args, **_kwargs):
            self.assertEqual(drc_request["command"], "run_drc")
            outcome.pressed = True
            driver_started.set()
            atomic_json(self.response, dict(success=True, request_id=drc_request["request_id"], result={}))

        with (patch.object(main, "altium_bridge", bridge),
              patch.object(first, "run_altium_script", side_effect=launch_first),
              patch.object(bridge, "run_altium_script", side_effect=launch_drc),
              patch.object(drc, "find_dialog", return_value=None) as check,
              patch.object(drc, "drive_dialog", side_effect=drive)):
            before = asyncio.create_task(first.execute_command("read", {}, timeout=1))
            await first_started.wait()
            pending = asyncio.create_task(main.run_drc(None))
            try:
                await asyncio.sleep(0.025)
                check.assert_not_called()
                self.assertFalse(driver_started.is_set())
            finally:
                first_complete.set()
            self.assertTrue((await before)["success"])
            self.assertTrue(json.loads(await pending)["ran"])

    async def test_unclaimed_request_can_be_withdrawn(self):
        bridge = main.AltiumBridge()
        with patch.object(bridge, "run_altium_script", return_value=True):
            result = await bridge.execute_command("edit", {}, timeout=0.025)
        self.assertIn("not executed", result["error"])
        self.assertFalse(self.request.exists())
        self.assertFalse(bridge.command_status()["pending"])

    async def test_watcher_can_abort_query_and_allow_selection_restore(self):
        bridge = main.AltiumBridge()
        bridge.STOP_SETTLE = 0
        published = asyncio.Event()

        async def launch(command):
            request = self.claim()
            if request["command"] == "query_restore":
                self.reply(request)
            published.set()
            return True

        async def watch(abort):
            self.assertTrue(published.is_set())
            abort.set()

        with patch.object(bridge, "run_altium_script", side_effect=launch):
            reply = await bridge.execute_command("query_objects", {}, timeout=0.1, watcher=watch)
            self.assertTrue(reply["aborted"])
            self.assertFalse(bridge.command_status()["pending"])
            self.assertTrue((await bridge.execute_command("query_restore", {}, timeout=0.1))["success"])
