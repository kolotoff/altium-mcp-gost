"""Offline tests for script_bundle (no Altium needed).

Run: python -m unittest discover -s server/tests -p "test_script_bundle.py"
"""

import os
import re
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))

import script_bundle as sb  # noqa: E402


def defined_before_use(text):
    """Routines used before their definition in a bundle (should be none)."""
    clean = sb._NOISE.sub(lambda m: " " * len(m.group(0)), text)
    defs = {}
    for m in re.finditer(r"^(?:function|procedure)\s+(\w+)", text, re.M | re.I):
        defs.setdefault(m.group(1).lower(), m.start())
    return [n for n, pos in defs.items() if re.search(r"\b" + n + r"\b", clean[:pos], re.I)]


class BundleTests(unittest.TestCase):
    def write(self, folder, name, text):
        p = Path(folder) / name
        p.write_text(text.replace("\n", "\r\n"), encoding="latin-1")
        return p

    def test_callees_come_first_and_globals_lead(self):
        with tempfile.TemporaryDirectory() as d:
            a = self.write(d, "a.pas", "var\n    Counter: Integer;\n\n"
                                       "// Entry point\nprocedure Run;\nbegin\n    Helper('x');\nend;\n")
            b = self.write(d, "b.pas", "function Helper(S: String): String;\nbegin\n"
                                       "    Result := S; // Run is not called here\nend;\n")
            text = sb.bundle_text([a, b])
            self.assertLess(text.index("Counter: Integer"), text.index("function Helper"))
            self.assertLess(text.index("function Helper"), text.index("procedure Run"))
            self.assertIn("// Entry point", text)
            self.assertEqual(defined_before_use(text), [])

    def test_cycle_is_reported(self):
        with tempfile.TemporaryDirectory() as d:
            a = self.write(d, "a.pas", "procedure A;\nbegin\n    B;\nend;\n\nprocedure B;\nbegin\n    A;\nend;\n")
            with self.assertRaises(ValueError):
                sb.bundle_text([a])

    def test_real_project_bundles_in_order(self):
        units = sb.project_units(HERE.parent / "AltiumScript" / "Altium_API.PrjScr")
        self.assertGreater(len(units), 5)
        text = sb.bundle_text(units)
        self.assertEqual(defined_before_use(text), [])
        count = sum(len(re.findall(r"^(?:function|procedure)\s", p.read_text(encoding="latin-1"), re.M | re.I))
                    for p in units)
        self.assertEqual(len(re.findall(r"^(?:function|procedure)\s", text, re.M | re.I)), count)

    def test_rebuilds_when_a_unit_changes(self):
        with tempfile.TemporaryDirectory() as d:
            unit = self.write(d, "u.pas", "procedure Run;\nbegin\nend;\n")
            prj = self.write(d, "p.PrjScr", "[Document1]\nDocumentPath=u.pas\n")
            out = Path(d) / "bridge"
            first = sb.ensure_bundle(prj, out)
            self.assertEqual(sb.ensure_bundle(prj, out), first)
            self.write(d, "u.pas", "procedure Run;\nbegin\n    ShowMessage('new');\nend;\n")
            later = first.stat().st_mtime + 5
            os.utime(unit, (later, later))
            second = sb.ensure_bundle(prj, out)
            # New content, new name: Altium never runs an editor copy of the old one
            self.assertNotEqual(second, first)
            self.assertIn("ShowMessage('new')", second.read_text(encoding="latin-1"))

    def test_real_routing_bundles_guard_the_request_and_include_selected_dispatch(self):
        project = HERE.parent / "AltiumScript" / "Altium_API.PrjScr"
        units = sb.project_units(project)
        selected = {
            "create_pcb_rule": "ExecuteCreatePCBRule",
            "get_unrouted_connections": "ExecuteGetUnroutedConnections",
            "list_open_documents": "ListOpenDocuments",
            "pcb_routing": "ExecutePCBRouting",
        }
        full = sb.bundle_text(units)
        for command, entry in selected.items():
            with self.subTest(command=command):
                specialized = sb.bundle_text(units, command)
                guard = f"if (RequestText(RequestData, 'command', '') <> '{command}') then Exit;"
                self.assertLess(specialized.index(guard), specialized.index("DeleteFile(REQUEST_FILE)"))
                self.assertRegex(specialized, rf"(?i)\b{entry}\s*\(")
                self.assertNotIn("ExecuteCreateSymbolsBatch", specialized)
                self.assertLess(len(specialized), len(full) // 4)
                self.assertEqual(defined_before_use(specialized), [])
        with tempfile.TemporaryDirectory() as directory:
            narrow = sb.ensure_bundle(project, directory, command="pcb_routing")
            legacy = sb.ensure_bundle(project, directory)
            self.assertNotEqual(narrow, legacy)
            self.assertTrue(narrow.exists())
            self.assertEqual(narrow, sb.ensure_bundle(project, directory, command="pcb_routing"))

    def test_resident_bundle_keeps_only_routing_commands_and_binds_its_ticket(self):
        project = HERE.parent / "AltiumScript" / "Altium_API.PrjScr"
        with tempfile.TemporaryDirectory() as directory:
            resident = sb.ensure_bundle(project, directory, resident=True)
            text = resident.read_text(encoding="latin-1")
            self.assertIn("procedure RunResident;", text)
            self.assertNotIn("ExecuteCreateSymbolsBatch", text)
            self.assertEqual(defined_before_use(text), [])
            self.assertNotIn(sb.RESIDENT_KEY_PLACEHOLDER, text)
            key = resident.stem.rsplit("_", 1)[1]
            self.assertIn(f"BridgeResidentKey = '{key}'", text)
            for command in sb.ROUTING_COMMANDS:
                self.assertIn(f"RequestText(RequestData, 'command', '') <> '{command}'", text)
            self.assertEqual(resident, sb.ensure_bundle(project, directory, resident=True))

    def test_one_shot_bundles_support_the_default_dispatcher_beyond_routing(self):
        project = HERE.parent / "AltiumScript" / "Altium_API.PrjScr"
        commands = {
            "get_board_summary": "GetBoardSummary",
            "get_schematic_pins": "GetSchematicPins",
            "get_pcblib_footprints": "GetPCBLibraryFootprints",
            "inspect_library_components": "ExecuteInspectLibraryComponents",
            "save_current_document": "SaveCurrentDocument",
        }
        with tempfile.TemporaryDirectory() as directory:
            for command, handler in commands.items():
                with self.subTest(command=command):
                    bundle = sb.ensure_bundle(project, directory, command=command)
                    text = bundle.read_text(encoding="latin-1")
                    guard = f"if (RequestText(RequestData, 'command', '') <> '{command}') then Exit;"
                    self.assertLess(text.index(guard), text.index("DeleteFile(REQUEST_FILE)"))
                    self.assertIn(f"'{command}':", text)
                    self.assertIn(handler + "(", text)
                    self.assertNotIn("'create_symbols_batch':", text)
                    self.assertEqual(defined_before_use(text), [])
            save = sb.ensure_bundle(project, directory, command="save_current_document")
            self.assertIn("if (CommandType <> 'save_current_document') then\n"
                          "                    EnsureDesignProjectFocused();",
                          save.read_text(encoding="latin-1"))
            for command in ("missing_branch", "../get_board_summary"):
                with self.subTest(command=command), self.assertRaises(ValueError):
                    sb.ensure_bundle(project, directory, command=command)

    def test_footprint_text_bundles_include_shared_justification_names(self):
        project = HERE.parent / "AltiumScript" / "Altium_API.PrjScr"
        units = sb.project_units(project)
        for command, required in [
            ("create_footprints_batch", "JustificationValue"),
            ("get_footprint_primitives", "JustificationName"),
        ]:
            with self.subTest(command=command):
                source = sb.bundle_text(units, command)
                self.assertIn(f"function {required}(", source)
                self.assertEqual(defined_before_use(source), [])

    def test_footprint_batch_stops_after_partial_anchor_failure(self):
        # A second pass would treat the already shifted origins as new anchors.
        path = HERE.parent / "AltiumScript" / "pcb_utils.pas"
        batch = path.read_text(encoding="latin-1").split("function CreateFootprintsBatch(", 1)[1].split("\nend;", 1)[0]
        self.assertEqual(batch.count("AnchorJustifiedTexts("), 1)
        self.assertRegex(batch, r"NeedSnap := False;\s*AnchorError := '';\s*try\s*if not AnchorJustifiedTexts\(")
        self.assertRegex(batch, r"Aborted := True;\s*end;\s*if Aborted then Break;")
        self.assertIn("if Processing then PCBServer.PostProcess;", batch)
        self.assertIn("AddJSONBoolean(ResultProps, 'success', False);", batch)
        self.assertNotIn("Text.AdvanceSnapping", batch)

    def test_resident_groups_claim_only_their_own_requests(self):
        project = HERE.parent / "AltiumScript" / "Altium_API.PrjScr"
        with tempfile.TemporaryDirectory() as directory:
            keys = set()
            for group, commands in sb.RESIDENT_COMMAND_GROUPS.items():
                with self.subTest(group=group):
                    bundle = sb.ensure_bundle(project, directory, resident=True, resident_group=group)
                    source = bundle.read_text(encoding="latin-1")
                    guards = re.findall(r"RequestText\(RequestData, 'command', ''\) <> '([a-z_]+)'", source)
                    self.assertEqual(set(guards), commands)
                    self.assertLess(source.index(guards[-1] + "') then Exit;"),
                                    source.index("DeleteFile(REQUEST_FILE)"))
                    self.assertIn("procedure RunResident;", source)
                    keys.add(bundle.stem)
            self.assertEqual(len(keys), len(sb.RESIDENT_COMMAND_GROUPS))
            with self.assertRaisesRegex(ValueError, "Unknown resident command group"):
                sb.ensure_bundle(project, directory, resident=True, resident_group="../custom")

    def test_pcb_workflow_keeps_route_and_fanout_phases_in_one_bundle(self):
        route = sb.RESIDENT_WORKFLOW_BY_TOOL["route_connections"]
        self.assertEqual(sb.RESIDENT_WORKFLOW_BY_TOOL["fanout_pads"], route)
        phases = ("get_unrouted_connections", "net_rules", "get_layout", "place_copper",
                  "get_unrouted_connections")
        self.assertEqual({sb.resident_group_for(phase, route) for phase in phases}, {route})
        self.assertEqual(sb.resident_group_for("pcb_routing", route), "routing")
        self.assertEqual(sb.resident_group_for("get_layout"), "placement")
        self.assertEqual(sb.resident_group_for("get_board_summary"), "placement")
        for phase in ("net_rules", "place_copper", "geometry", "save_current_document"):
            with self.subTest(phase=phase):
                self.assertIsNone(sb.resident_group_for(phase))

    def test_silkscreen_workflow_and_routing_have_separate_bundles(self):
        route = sb.RESIDENT_WORKFLOW_BY_TOOL["route_connections"]
        labels = sb.RESIDENT_WORKFLOW_BY_TOOL["place_label_block"]
        self.assertNotEqual(route, labels)
        commands = ("export_silkscreen_data", "place_designators", "edit_silk_graphics",
                    "check_silkscreen")
        for command in commands:
            with self.subTest(command=command):
                self.assertEqual(sb.resident_group_for(command, labels), labels)
                self.assertIsNone(sb.resident_group_for(command, route))
        self.assertEqual(sb.resident_group_for("get_layout", labels), "placement")

    def test_keeps_the_newest_bundles(self):
        with tempfile.TemporaryDirectory() as d:
            unit = self.write(d, "u.pas", "procedure Run;\nbegin\nend;\n")
            prj = self.write(d, "p.PrjScr", "[Document1]\nDocumentPath=u.pas\n")
            out = Path(d) / "bridge"
            for n in range(5):
                self.write(d, "u.pas", f"procedure Run;\nbegin\n    I := {n};\nend;\n")
                t = 1_000_000 + n * 10
                os.utime(unit, (t, t))
                built = sb.ensure_bundle(prj, out, keep=3)
                os.utime(built, (t, t))
            self.assertEqual(len(list(out.glob("p_*.pas"))), 3)


if __name__ == "__main__":
    unittest.main()
