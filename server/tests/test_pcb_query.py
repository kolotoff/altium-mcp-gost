"""Unit tests for pcb_query and the query plumbing in main (no Altium
needed: the bridge and the Windows calls are faked).

Run from server/:  python -m unittest tests.test_pcb_query -v
"""
import asyncio
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))

import pcb_query  # noqa: E402
from pcb_query import (area_text, bare_numbers, check, check_limit, check_rule_kind,  # noqa: E402
                       layer_arguments, rule_note, with_units)


class UnitsTest(unittest.TestCase):
    def test_comparison_field_requires_one_complete_comparison(self):
        for expression, field in [
            (" ((Width >= -2.5e-3)) ", "Width"), ("HoleSize > 0.25mm", "HoleSize"),
            ("((0 < HoleSize))", "HoleSize"), ("'O''Brien' = Name", "Name"),
            ("Name <> 'O''Brien (>0)'", "Name"), ("Name = 1", "Name"),
            ("(HoleSize > 0) Or (Width > 0)", ""), ("Name = 'x' Or All", ""),
            ("(Width > 0", ""), ("Width > OtherWidth", ""), ("IsSelected", ""),
        ]:
            with self.subTest(expression=expression):
                self.assertEqual(pcb_query.comparison_field(with_units(expression)[0]), field)

    def test_values_are_written_in_both_units(self):
        mm, mil, found = with_units("IsVia And (HoleSize > 15mil) And (Size < 0.6mm)")
        self.assertEqual(mm, "IsVia And (HoleSize > 0.381) And (Size < 0.6)")
        self.assertEqual(mil, "IsVia And (HoleSize > 15) And (Size < 23.622047)")
        self.assertEqual(found, ["15mil", "0.6mm"])

    def test_names_and_bare_numbers_are_left_alone(self):
        e = "InNet('5V_MM') And InComponent('U12') And (Width > 6)"
        self.assertEqual(with_units(e)[:2], (e, e))
        self.assertEqual(bare_numbers(e), ["6"])
        self.assertEqual(bare_numbers("IsTrack And (Width > 6mil)"), [])

    def test_only_lengths_are_warned_about(self):
        self.assertEqual(bare_numbers("IsComponent And (Rotation = 90)"), [])
        self.assertEqual(bare_numbers("IsArc And (StartAngle >= 45) And (Radius < 20)"), ["20"])
        self.assertEqual(bare_numbers("IsVia And (X = 100) And (HoleSize <= 0.3)"), ["100", "0.3"])
        self.assertEqual(bare_numbers("IsComponent And (Name = '1')"), [])

    def test_other_units(self):
        self.assertEqual(with_units("(Width > 1in)")[0], "(Width > 25.4)")
        self.assertEqual(with_units("(Width > 100um)")[1], "(Width > 3.937008)")

    def test_quoted_text_is_left_alone(self):
        e = "IsComponent And (Comment = 'CAP 4.7uF 10V 0603 2.2mm') And (Height > 1mm)"
        mm, mil, found = with_units(e)
        self.assertEqual(mm, "IsComponent And (Comment = 'CAP 4.7uF 10V 0603 2.2mm') And (Height > 1)")
        self.assertEqual(mil, "IsComponent And (Comment = 'CAP 4.7uF 10V 0603 2.2mm') And (Height > 39.370079)")
        self.assertEqual(found, ["1mm"])
        # an unclosed quote runs to the end
        self.assertEqual(with_units("(Width > 6mil) Or (Name = '2mm")[1], "(Width > 6) Or (Name = '2mm")
        self.assertEqual(bare_numbers("IsComponent And (Comment = 'Width > 6')"), [])


class CheckTest(unittest.TestCase):
    def test_rejected(self):
        self.assertIn("empty", check("  "))
        self.assertIn("quote", check('InNet("GND")'))
        self.assertIn("dot", check("IsVia And (HoleSize > 0,3)"))
        self.assertEqual(check("IsVia And InNet('GND')"), "")

    def test_commas_in_quoted_names(self):
        self.assertEqual(check("IsPad And InNet('D0,1')"), "")
        self.assertIn("dot", check("InNet('D0,1') And (Width > 0,2)"))

    def test_limit(self):
        for ok in (0, 1, 200, 1_000_000):
            self.assertEqual(check_limit(ok), "")
        for bad in (-1, 1_000_001, 2 ** 31):
            self.assertIn("from 0 to 1,000,000", check_limit(bad))
        for bad in (2.5, "10", True, None):
            self.assertIn("whole number", check_limit(bad))

    def test_position_is_refused(self):
        self.assertIn("area", check("IsVia And (X > 74.9mm)"))
        self.assertIn("area", check("IsVia And (y=800mil)"))
        # names and other properties that end in X or Y are fine
        self.assertEqual(check("InNet('X') And IsPad And (HoleSize > 1mm)"), "")
        self.assertEqual(check("InComponent('Y') And (SizeX > 1mm)"), "")

    def test_function_arguments_may_have_commas(self):
        self.assertEqual(check("IsVia And InRegionAbsolute(100,200,300,400)"), "")
        self.assertEqual(check("IsVia And InRegion(1,2,3,4)"), "")
        self.assertIn("dot", check("IsVia And(HoleSize > 0,3)"))
        self.assertIn("dot", check("Not (Size < 0,4)"))
        self.assertIn("dot", check("IsVia Or (Size < 1,5)"))


class AreaTest(unittest.TestCase):
    def test_area(self):
        self.assertEqual(area_text(None), ("", ""))
        self.assertEqual(area_text([10, 20, 0, 5]), ("0|50000|100000|200000", ""))
        self.assertEqual(area_text([0, 0, 1, 1], "mm")[0], "0|0|393701|393701")
        self.assertIn("x1", area_text([1, 2, 3])[1])
        self.assertIn("unit", area_text([1, 2, 3, 4], "inch")[1])

    def test_whole_board_box_is_clamped(self):
        # past about 214,748 mil the bridge's StrToInt overflows
        self.assertEqual(area_text([-1e6, -1e6, 1e6, 1e6]),
                         ("-1000000000|-1000000000|1000000000|1000000000", ""))
        self.assertEqual(area_text([-5000, 0, 5000, 1e9], "mm")[0], "-1000000000|0|1000000000|1000000000")
        self.assertIn("no size", area_text([1, 1, 1, 5])[1])
        self.assertIn("[x1, y1, x2, y2]", area_text([1, "a", 2, 3])[1])
        self.assertIn("[x1, y1, x2, y2]", area_text("1,2,3,4")[1])


class LayerArgumentsTest(unittest.TestCase):
    def test_layer_arguments_are_written_in_one_form(self):
        self.assertEqual(layer_arguments("onlayer ( 'Mid Layer 1' ) And ExistsOnLayer('Mechanical 17')"),
                         "onlayer('Mid Layer 1') And ExistsOnLayer('Mechanical 17')")
        self.assertEqual(layer_arguments("IsTrack And (Layer='Top Layer') Or (Layer<>'Bottom Layer')"),
                         "IsTrack And (Layer = 'Top Layer') Or (Layer <> 'Bottom Layer')")

    def test_other_quoted_text_is_left_alone(self):
        e = "InNet('Mid Layer 1') And InComponent('Top Layer') And (Name = 'Bottom Layer')"
        self.assertEqual(layer_arguments(e), e)


class RuleKindTest(unittest.TestCase):
    def test_pairs_and_single_objects(self):
        self.assertEqual(check_rule_kind("clearance", "IsVia"), "")
        self.assertIn("give object_b", check_rule_kind("clearance", " "))
        self.assertEqual(check_rule_kind("width", ""), "")
        self.assertIn("leave object_b empty", check_rule_kind("hole_size", "IsVia"))
        self.assertIn("unknown rule_kind", check_rule_kind("colour", ""))
        for kind in pcb_query.UNARY_RULE_KINDS:
            self.assertIn(kind, pcb_query.RULE_KINDS)

    def test_notes(self):
        self.assertEqual(rule_note("clearance", {"rule": "Clearance", "enabled": True}), "")
        self.assertIn("disabled", rule_note("clearance", {"rule": "Clearance", "enabled": False}))
        same = {"rule": "", "object_a": {"net": "GND"}, "object_b": {"net": "GND"}}
        self.assertIn("Different Nets Only", rule_note("clearance", same))
        other = {"rule": "", "object_a": {"net": "GND"}, "object_b": {"net": "VCC"}}
        self.assertEqual(rule_note("clearance", other), "No clearance rule applies to this pair.")
        self.assertEqual(rule_note("width", {"rule": "", "object_a": {"net": "GND"}}),
                         "No width rule applies to this object.")


class FakeUser32:
    """EnumWindows over a set of windows; records whose text was asked for."""
    def __init__(self, windows):
        self.windows = windows  # hwnd -> (class, process, text)
        self.asked = []

    def EnumWindows(self, cb, _):
        for h in self.windows:
            cb(h, 0)
        return True

    def IsWindowVisible(self, h):
        return True


class MessageBoxTest(unittest.TestCase):
    def test_text_is_read_from_altium_windows_only(self):
        user32 = FakeUser32({1: ("TMessageForm", "other.exe", "Error"), 2: ("TMessageForm", "X2.EXE", "Error"),
                             3: ("TMessageForm", "X2.EXE", "Information")})

        def text(h):
            user32.asked.append(h)
            return user32.windows[h][2]
        with mock.patch.object(pcb_query.ctypes, "windll", mock.Mock(user32=user32)), \
                mock.patch.object(pcb_query, "_cls", lambda h: user32.windows[h][0]), \
                mock.patch.object(pcb_query, "_process_name", lambda h: user32.windows[h][1]), \
                mock.patch.object(pcb_query, "_text", text):
            self.assertEqual(pcb_query._message_boxes("Error"), [2])
        self.assertEqual(user32.asked, [2, 3])


class FakeLock:
    def __init__(self):
        self.held = False

    async def acquire(self, timeout):
        self.held = True
        return True

    def release(self):
        self.held = False


class WatchedCommandTest(unittest.TestCase):
    """A command its watcher gives up on is stopped while the locks are held."""

    def run_watched(self, script, watcher):
        import main
        bridge = main.AltiumBridge()
        bridge._exchange_lock = FakeLock()
        bridge._pending = mock.Mock()
        bridge._pending.load.return_value = None
        stops = []

        async def ensure_paths(need_script=True):
            return None

        async def stop():
            stops.append(bridge._exchange_lock.held)

        bridge.ensure_paths = ensure_paths
        bridge._execute_command_locked = lambda command, params, timeout, picked_up=None: script(picked_up)
        bridge.stop_script_debugger = stop
        bridge.STOP_SETTLE = 0
        with mock.patch.object(main.sandbox, "altium_hung", return_value=False):
            response = asyncio.run(bridge.execute_command("query_objects", {}, watcher=watcher))
        return response, stops, bridge

    def test_abort_stops_the_script_with_the_lock_held(self):
        async def never(started):
            started.set()
            await asyncio.sleep(60)

        async def watcher(abort):
            await asyncio.sleep(0.01)
            abort.set()
            await asyncio.sleep(60)

        response, stops, bridge = self.run_watched(never, watcher)
        self.assertTrue(response["aborted"])
        self.assertFalse(response["success"])
        self.assertEqual(stops, [True])
        self.assertFalse(bridge._exchange_lock.held)

    def test_answer_wins_and_nothing_is_stopped(self):
        async def answer(started):
            started.set()
            return {"success": True, "result": {"matched": 0}}

        async def watcher(abort):
            await asyncio.sleep(60)

        response, stops, _ = self.run_watched(answer, watcher)
        self.assertEqual(response, {"success": True, "result": {"matched": 0}})
        self.assertEqual(stops, [])

    def test_watcher_waits_until_the_request_is_picked_up(self):
        # An Error box before the bridge picks the request up (a refused
        # launch, say) is not the command's: the watcher is not running yet
        watched = []

        async def not_started(started):
            await asyncio.sleep(0.05)
            return {"success": False, "error": "Altium did not start the command (not executed)."}

        async def watcher(abort):
            watched.append(True)
            abort.set()

        response, stops, _ = self.run_watched(not_started, watcher)
        self.assertEqual(watched, [])
        self.assertNotIn("aborted", response)
        self.assertEqual(stops, [])


class QueryJournalTest(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        import main
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        exchange = mock.patch.object(main, "EXCHANGE_DIR", self.root)
        exchange.start()
        self.addCleanup(exchange.stop)
        self.directory = self.root / "query_selections"
        self.directory.mkdir()
        self.board = self.root / "Board.PcbDoc"
        self.bridge = main.AltiumBridge()
        self.bridge.config.script_path = str(main.DEFAULT_SCRIPT_PATH)
        self.bridge._try_managed_locked = mock.AsyncMock(return_value=None)
        self.bridge._single_query_editor = mock.Mock(return_value=1234)

    def journal(self, name, board, addresses="MODE 2\n123\nH 456\n"):
        import main
        path = self.directory / name
        main.write_altium_text(path, f"{board}\n{addresses}")
        return path

    async def query(self, *, explicit=True, success=True, open_boards=None, reported_board=None):
        context = {"board": str(reported_board or self.board), "current": "56.78.txt"}
        if open_boards is not None:
            context["inventory"] = {"success": True, "documents": [{"path": str(p)} for p in open_boards]}
        response = {"success": success, "result": {
            "success": success, "board": str(self.board), "query_journal_context": context}}
        self.bridge._execute_command_locked = mock.AsyncMock(return_value=response)
        params = {"board_path": str(self.board)} if explicit else {}
        result = await self.bridge._execute_under_owner("query_objects", params)
        self.assertNotIn("query_journal_context", result["result"])
        sent = self.bridge._execute_command_locked.await_args.args[1]
        self.assertEqual(sent["query_journal_context"], "current" if explicit else "open")

    async def test_reopened_board_retires_only_superseded_journal(self):
        import main
        stale = self.journal("12.34.txt", self.board)
        live = self.journal("23.45.txt", self.root / "Other.PcbDoc")
        self.assertTrue(main._script_query_recovery_pending({"board_path": str(self.board)}))
        await self.query()
        self.assertFalse(stale.exists())
        self.assertTrue(live.exists())
        self.assertFalse(main._script_query_recovery_pending({"board_path": str(self.board)}))

    async def test_implicit_query_retires_closed_boards_and_keeps_unrelated_or_malformed_records(self):
        opened = self.root / "Other.PcbDoc"
        closed = self.journal("10.1.txt", self.root / "Closed.PcbDoc")
        kept = [self.journal("20.1.txt", opened), self.journal("56.78.txt", self.board),
                self.journal("30.1.txt", self.board, "partial address"), self.journal("foreign.txt", self.board)]
        await self.query(explicit=False, open_boards=[self.board, opened])
        self.assertFalse(closed.exists())
        self.assertTrue(all(p.exists() for p in kept))

    async def test_failed_query_or_uncertain_owner_retains_recovery_journal(self):
        stale = self.journal("12.34.txt", self.board)
        await self.query(success=False)
        self.assertTrue(stale.exists())
        await self.query(reported_board=self.root / "Different.PcbDoc")
        self.assertTrue(stale.exists())
        self.bridge._single_query_editor.side_effect = [1234, None]
        await self.query()
        self.assertTrue(stale.exists())

    async def test_only_recognized_highlight_modes_and_legacy_selections_are_retired(self):
        valid = ("", "-1\n2", "MODE 0", "MODE 1\n-1", "MODE 2", "MODE 2\n123\nH -456")
        invalid = ("MODE 3", "MODE 0\nH 1", "MODE 1\nH 1", "H 2", "M 2", "MODE 2\nH ",
                   "MODE 2\nM 1", "123\nMODE 2", "MODE 2\nMODE 2", "MODE 2\nH 1x")
        stale = [self.journal(f"1.{i}.txt", self.board, body) for i, body in enumerate(valid)]
        kept = [self.journal(f"2.{i}.txt", self.board, body) for i, body in enumerate(invalid)]
        await self.query()
        self.assertFalse(any(p.exists() for p in stale))
        self.assertTrue(all(p.exists() for p in kept))


class RunQueryTest(unittest.TestCase):
    def test_script_recovery_is_routed_to_the_board_owning_the_journal(self):
        import main
        with tempfile.TemporaryDirectory() as tmp, mock.patch.object(main, "EXCHANGE_DIR", Path(tmp)):
            board = Path(tmp) / "First.PcbDoc"
            other = Path(tmp) / "Second.PcbDoc"
            directory = Path(tmp) / "query_selections"
            directory.mkdir()
            main.write_altium_text(directory / "12.34.txt", f"{board}\n234\n")
            self.assertTrue(main._script_query_recovery_pending({"board_path": str(board)}))
            self.assertTrue(main._script_query_recovery_pending({}))
            self.assertFalse(main._script_query_recovery_pending({"board_path": str(other)}))
            main.write_altium_text(Path(tmp) / "query_selection.txt", f"{other}\n567\n")
            self.assertTrue(main._script_query_recovery_pending({"board_path": str(other)}))

    def run_query(self, replies, dialog=None, managed_pid=None):
        import main
        calls = []

        async def fake(command, params, timeout=None, watcher=None):
            calls.append(command)
            if watcher is not None:
                token = main._managed_watch_pid.set(managed_pid)
                try:
                    await watcher(asyncio.Event())
                finally:
                    main._managed_watch_pid.reset(token)
            return replies[command]

        async def watch_errors(errors, abort, pid=None):
            # the dialogs Altium raised while the command ran
            self.assertEqual(pid, managed_pid)
            errors.extend(dialog or [])

        with mock.patch.object(main.altium_bridge, "execute_command", fake), \
                mock.patch.object(pcb_query, "watch_errors", watch_errors):
            result = asyncio.run(main._run_query("query_objects", {"board_path": "b.PcbDoc"}))
        return result, calls

    def test_stopped_query_restores_the_selection(self):
        replies = {"query_objects": {"success": False, "aborted": True, "error": "stopped"},
                   "query_restore": {"success": True, "result": {"success": True, "restored": True}}}
        (result, error), calls = self.run_query(replies, dialog=["Undeclared identifier: InPad"])
        self.assertIsNone(result)
        self.assertIn("Undeclared identifier: InPad", error)
        self.assertEqual(calls, ["query_objects", "query_restore"])

    def test_plain_answer(self):
        replies = {"query_objects": {"success": True, "result": {"matched": 3}}}
        (result, error), calls = self.run_query(replies, managed_pid=12345)
        self.assertEqual((result, error), ({"matched": 3}, ""))
        self.assertEqual(calls, ["query_objects"])


if __name__ == "__main__":
    unittest.main()
