import json
from pathlib import Path
import unittest
from unittest.mock import AsyncMock, patch

from server import main


class FootprintBatchTests(unittest.IsolatedAsyncioTestCase):
    async def test_public_tool_retains_partial_counts_after_an_anchor_failure(self):
        partial = {"success": False, "aborted": True, "error": "Could not anchor F1", "created": 1,
                   "primitive_errors": 1, "failed": [], "problems": ["Could not anchor F1"]}
        response = main._lift_failed_result({"success": True, "result": partial})
        with patch.object(main.altium_bridge, "execute_command", AsyncMock(return_value=response)):
            actual = await main.create_footprints_batch(None, "batch.spec")
        self.assertEqual(json.loads(actual), partial)


class LibraryInspectionTests(unittest.IsolatedAsyncioTestCase):
    path = str(Path(__file__).absolute().with_suffix(".PcbLib"))

    async def test_public_tool_sends_native_request_and_returns_either_bridge_encoding(self):
        tool = next(entry for entry in await main.mcp.list_tools() if entry.name == "inspect_library_components")
        self.assertTrue(tool.annotations.readOnlyHint)
        names = ["test", "missing", "Test"]
        result = {"library_path": self.path, "kind": "PCBLIB", "total": 1, "matches": [
            {"query": "test", "exists": True, "name": "Test"},
            {"query": "missing", "exists": False, "name": None},
            {"query": "Test", "exists": True, "name": "Test"},
        ]}
        for payload in (result, json.dumps(result)):
            with self.subTest(payload=payload):
                execute = AsyncMock(return_value={"success": True, "result": payload})
                with patch.object(main.altium_bridge, "execute_command", execute):
                    answer = await main.inspect_library_components(None, self.path, names)
                self.assertEqual(json.loads(answer), result)
                execute.assert_awaited_once_with("inspect_library_components", {
                    "library_path": self.path, "names": names, "offset": 0, "limit": 100,
                })

    async def test_paged_listing_forwards_the_offset_and_preserves_target_errors(self):
        execute = AsyncMock(return_value={"success": False, "error": "The requested library must be the active document."})
        with patch.object(main.altium_bridge, "execute_command", execute):
            answer = json.loads(await main.inspect_library_components(None, self.path, offset=7, limit=1))
        execute.assert_awaited_once_with("inspect_library_components", {
            "library_path": self.path, "names": [], "offset": 7, "limit": 1,
        })
        self.assertEqual(answer, execute.return_value)

    async def test_invalid_paging_names_and_targets_are_refused_before_dispatch(self):
        with patch.object(main.altium_bridge, "execute_command", AsyncMock()) as execute:
            for args in ((self.path, None, -1), (self.path, None, 2**31), (self.path, None, 0, 201),
                         (self.path, ["ok"], 1), (self.path, [""]), (self.path, ["ok"] * 201),
                         ("relative.PcbLib",), (str(Path(self.path).with_suffix(".PcbDoc")),)):
                with self.subTest(args=args):
                    answer = await main.inspect_library_components(None, *args)
                    self.assertFalse(json.loads(answer)["success"])
        execute.assert_not_awaited()
