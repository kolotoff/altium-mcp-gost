"""Verify that query_objects and which_rule preserve a native PCB Filter mask.

    python -B dev/check_pcb_query_mask.py BOARD --backend script
    python -B dev/check_pcb_query_mask.py BOARD --backend older-sdk --implementation-build MVID

For older-sdk, activate a build compiled without the optional PCB data model
and supply that implementation DLL's ModuleVersionId. Choose a board with at least two
components and two distinct pads on the named component for a clearance check.
The check opens a fresh copy under generated/, records evidence, and discards it.
"""

import argparse
import asyncio
from hashlib import sha256
import json
import os
from pathlib import Path
import shutil
import sys
from tempfile import mkdtemp
from unittest.mock import patch
from uuid import UUID, uuid4

from mcp.shared.memory import create_connected_server_and_client_session


ROOT = Path(__file__).resolve().parents[1]


def quote(value):
    return "'" + str(value).replace("'", "''") + "'"


def digest(path):
    return sha256(path.read_bytes()).hexdigest()


async def check(args):
    source = args.board.resolve(strict=True)
    if source.suffix.lower() != ".pcbdoc" or args.pads[0] == args.pads[1]:
        raise ValueError("Choose a PcbDoc and two distinct pads.")
    if any(not value or any(c in value for c in "|\r\n") for value in (args.component, *args.pads)):
        raise ValueError("Component and pad names must fit one PCB process parameter.")
    generated = ROOT / "generated"
    generated.mkdir(exist_ok=True)
    run = Path(mkdtemp(prefix=f"pcb-query-mask-{args.backend}-", dir=generated))
    print(f"Evidence in {run}", flush=True)
    path = run / f"{run.name}.PcbDoc"
    original_hash = digest(source)
    shutil.copyfile(source, path)
    assert digest(path) == original_hash

    mode = "script" if args.backend == "script" else "auto"
    os.environ.update(ALTIUM_MCP_HOME=str(run), ALTIUM_MCP_NATIVE_ADAPTER=mode)
    sys.path.insert(0, str(ROOT))
    from server import main, managed_altium

    main.SANDBOX_RUNS = run / "sandbox-runs"
    main.SANDBOX_DIALOGS = run / "sandbox-dialogs"
    target = quote(path)
    guard = f"""
if Client.CurrentView = Nil then Exit;
if UpperCase(SbxNormPath(Client.CurrentView.OwnerDocument.FileName)) <> UpperCase(SbxNormPath({target})) then Exit;
Board := PCBServer.GetCurrentPCBBoard;
if Board = Nil then Exit;
if UpperCase(SbxNormPath(Board.FileName)) <> UpperCase(SbxNormPath({target})) then Exit;
"""

    def save(label, value):
        (run / (label + ".json")).write_text(json.dumps(value, indent=2, ensure_ascii=False), encoding="utf-8")

    async with create_connected_server_and_client_session(main.mcp) as client:
        async def call(tool, *, expect_error=False, **params):
            reply = await client.call_tool(tool, params)
            if reply.isError:
                raise RuntimeError(reply.content)
            data = json.loads(reply.content[0].text)
            if expect_error:
                assert data.get("success") is False and data.get("error"), data
            elif isinstance(data, dict) and (data.get("error") or data.get("success") is False):
                raise RuntimeError(data)
            return data

        async def script(body):
            return (await call("run_altium_script", script=body, snapshot=[], timeout_seconds=45))["result"]

        async def idle():
            state = await call("get_altium_command_status")
            if state["pending"]:
                raise RuntimeError(f"Unresolved Altium request {state}. Inspect {path} before cleanup.")

        async def set_mask(apply, expression=None):
            expression = expression or "IsComponent And (Name = " + quote(args.component) + ")"
            params = {"Apply": "True", "Expr": expression, "Mask": "True", "Select": "False",
                      "Zoom": "False", "ClearExisting": "True"} if apply else {"Clear": "True"}
            setters = "\n".join(f"AddStringParameter({quote(k)}, {quote(v)});" for k, v in params.items())
            actual = await script("var Board: IPCB_Board;\n" + guard +
                                  f"ResetParameters;\n{setters}\nRunProcess('PCB:RunQuery'); ResultText := Board.FileName;")
            assert actual and Path(actual) == path, actual

        async def witness(label, select_components=()):
            # Record each pad and routing primitive by native address so a
            # component-only mask restore cannot pass. The selection count also
            # catches selected objects outside these kinds.
            names = " or ".join(f"(Comp.Name.Text = {quote(name)})" for name in select_components)
            seed = f"if {names} then Board.SelectedObjects_Add(Comp);" if names else ""
            raw = await script("""
var Board: IPCB_Board; Iter: IPCB_BoardIterator; Prim: IPCB_Primitive; Comp: IPCB_Component;
""" + guard + ("Board.SelectedObjects_Clear;\n" if names else "") + f"""
Iter := Board.BoardIterator_Create;
try
    Iter.AddFilter_ObjectSet(MkSet(eComponentObject, ePadObject, eTrackObject, eViaObject));
    Iter.AddFilter_Method(eProcessAll);
    Prim := Iter.FirstPCBObject;
    while Prim <> Nil do
    begin
        if Prim.ObjectId = eComponentObject then
        begin
            Comp := Prim;
            {seed}
            List1.Add('C|' + Comp.Name.Text + '|' + IntToStr(Ord(Comp.Enabled_Direct)) + '|' +
                      IntToStr(Ord(Comp.Enabled)) + '|' + IntToStr(Ord(Comp.Selected)) + '|' +
                      IntToStr(Comp.X) + '|' + IntToStr(Comp.Y));
        end
        else List1.Add('P|' + IntToStr(Prim.I_ObjectAddress) + '|' + IntToStr(Ord(Prim.Enabled_Direct)) +
                       '|' + IntToStr(Ord(Prim.Enabled)) + '|' + IntToStr(Ord(Prim.Selected)));
        Prim := Iter.NextPCBObject;
    end;
finally
    Board.BoardIterator_Destroy(Iter);
end;
ResultText := IntToStr(Board.Highlight_GetMode) + #13#10 +
              IntToStr(Board.SelectecObjectCount) + #13#10 +
              IntToStr(Board.XOrigin) + '|' + IntToStr(Board.YOrigin) + #13#10 + List1.Text;
""")
            mode, count, origin, *rows = raw.splitlines()
            parts = [row[2:].rsplit("|", 5) for row in rows if row.startswith("C|")]
            copper = dict(row[2:].split("|", 1) for row in rows if row.startswith("P|"))
            flags = {name: [int(direct), int(enabled)] for name, direct, enabled, _, _, _ in parts}
            selected = sorted(name for name, _, _, flag, _, _ in parts if int(flag))
            positions = {name: [int(x), int(y)] for name, _, _, _, x, y in parts}
            state = {"highlight_mode": int(mode), "mask_flags": flags, "pad_track_via_flags": copper,
                     "board_origin": [int(value) for value in origin.split("|")], "component_positions": positions,
                     "selected_components": selected, "selected_count": int(count)}
            save(label, state)
            assert len(flags) == len(parts), "The board must have unique component designators."
            assert copper and len(copper) + len(parts) == len(rows)
            return state

        async def query(label, tool, params, *, expect_error=False):
            if args.backend != "script":
                # A sandbox readback can return before its X2 launcher exits.
                # Wait for unambiguous SDK discovery before testing this backend.
                bridge = main.altium_bridge
                for _ in range(40):
                    endpoint = await bridge._managed.endpoint(bridge.config.altium_exe_path)
                    if endpoint and tool in endpoint.commands:
                        break
                    await asyncio.sleep(0.25)
                else:
                    raise RuntimeError(f"The managed endpoint for {tool} is unavailable")
            # The script response file is shared. Capture it at archive time,
            # before query recovery or another request replaces it.
            journal = main.altium_bridge._pending
            archive = journal.archive
            records = []

            def record(receipt, response=None):
                archive(receipt, response)
                if receipt["command"] == tool:
                    records.append((receipt, journal.response(receipt["request_id"], legacy=True)))

            with patch.object(journal, "archive", side_effect=record):
                result = await call(tool, board_path=str(path), expect_error=expect_error, **params)
            (receipt, native), = records
            rid = receipt["request_id"]
            stored = json.loads((journal.directory / f"completed-{rid}.json").read_text(encoding="utf-8-sig"))
            assert stored == receipt and native and native["request_id"] == rid, (receipt, native)
            evidence = {"backend": args.backend, "receipt": receipt, "response": native, "public_result": result}
            save(label, evidence)
            if not expect_error:
                assert native["success"] and Path(result["board"]) == path, result
            if args.backend == "script":
                assert receipt.get("transport", "script") == "script", receipt
                return result
            assert receipt.get("transport") == "managed", receipt
            request = managed_altium._request("status", uuid4().hex, {"target_request_id": rid}, receipt["instance_id"])
            reply = await asyncio.to_thread(managed_altium._exchange, receipt["pid"], request, 3)
            assert reply and reply[0] == "terminal", reply
            status = reply[1]
            save(label, {**evidence, "status": status})
            assert status["success"] and status["native_started"] and status["status"] == "terminal", status
            assert status["pid"] == receipt["pid"] and status["instance_id"] == receipt["instance_id"]
            assert status["result"]["success"] == native["success"]
            assert Path(status["result"]["managed_board_path"]) == path
            if args.implementation_build:
                assert status["implementation_build"] == args.implementation_build.hex, status
            return result

        await idle()
        original_docs = (await call("list_open_documents"))["documents"]
        previous = next((d["path"] for d in original_docs if d["active"]), None)
        pointer = main.EXCHANGE_DIR / "last_board.txt"
        previous_pointer = pointer.read_bytes() if pointer.exists() else None
        try:
            actual = await script(f"""
var Doc: IServerDocument;
Doc := Client.OpenDocument('PCB', {target});
if Doc = Nil then Exit;
if UpperCase(SbxNormPath(Doc.FileName)) <> UpperCase(SbxNormPath({target})) then Exit;
Client.ShowDocument(Doc);
ResultText := Doc.FileName;
""")
            assert actual and Path(actual) == path, actual
            before = await witness("unmasked", [args.component])
            flags = before["mask_flags"]
            assert len(flags) >= 2 and all(value == [1, 1] for value in flags.values()), before
            assert before["selected_components"] == [args.component] and before["selected_count"] == 1, before
            pad_a, pad_b = ("IsPad And (Name = " + quote(f"{args.component}-{p}") + ")" for p in args.pads)
            cases = {"query_objects": {"expression": "IsComponent", "limit": len(flags)},
                     "which_rule": {"object_a": pad_a, "object_b": pad_b, "rule_kind": "clearance"}}
            original_rules = await call("get_pcb_rules")
            opened_docs = (await call("list_open_documents"))["documents"]
            domain = {}
            for expression in ("IsRule", "All"):
                params = {"expression": expression, "limit": 0}
                result = await query("unmasked-" + expression, "query_objects", params)
                domain[expression] = result
                assert await witness("after-unmasked-" + expression) == before
            assert before["highlight_mode"] == 0
            assert domain["IsRule"]["matched"] == len(original_rules)
            assert domain["All"]["by_kind"].get("rule", 0) == len(original_rules)
            controls = {}
            for tool, params in cases.items():
                controls[tool] = await query("control-" + tool, tool, params)
                assert await witness("control-state-" + tool) == before
            objects = controls["query_objects"]
            assert objects["matched"] == len(flags) and {o["name"] for o in objects["objects"]} == set(flags)
            assert "distance_mils" in controls["which_rule"]
            try:
                await set_mask(True)
                masked = await witness("before-masked", [args.component])
                assert masked["highlight_mode"] == 2
                expected = {name: [1, 1] if name == args.component else [0, 0] for name in flags}
                assert masked["mask_flags"] == expected, masked
                assert masked["pad_track_via_flags"] != before["pad_track_via_flags"]
                assert masked["selected_components"] == [args.component] and masked["selected_count"] == 1, masked
                for expression, control in domain.items():
                    params = {"expression": expression, "limit": 0}
                    result = await query("masked-" + expression, "query_objects", params)
                    assert (result["matched"], result["by_kind"]) == (control["matched"], control["by_kind"])
                    assert await witness("after-masked-" + expression) == masked
                for label, tool in (("masked-query", "query_objects"), ("sequential-rule", "which_rule"),
                                    ("standalone-rule", "which_rule")):
                    if label == "standalone-rule":
                        await set_mask(True)
                        assert await witness("reapplied-mask", [args.component]) == masked
                    result = await query(label, tool, cases[tool])
                    assert await witness("after-" + label) == masked
                    if tool == "query_objects":
                        # Altium's selection enumeration order may change between calls.
                        for data in (result, controls[tool]):
                            data["objects"].sort(key=lambda component: component["name"])
                    assert result == controls[tool], label
                for tool, params, diagnostic in (
                    ("query_objects", {"expression": "IsPad And (Name = 'x'"}, "expression"),
                    ("which_rule", {**cases["which_rule"], "object_b": "IsComponent"}, "exactly one object"),
                ):
                    error = await query("invalid-" + tool, tool, params, expect_error=True)
                    assert diagnostic in error["error"].lower(), error
                    assert await witness("after-invalid-" + tool) == masked
                other = "D2" if "D2" in flags and args.component != "D2" else next(n for n in flags if n != args.component)
                pair = sorted([args.component, other])
                mixed = await witness("mixed-selection", pair)
                assert mixed["selected_components"] == pair and mixed["selected_count"] == 2
                assert mixed["mask_flags"] == expected and mixed["pad_track_via_flags"] == masked["pad_track_via_flags"]
                # The RHS constructs the pipe independently. Dropping or changing
                # the literal separator on the LHS would give zero matches.
                expr = ("IsComponent And ('Bob''s|part' = ('Bob''s' + Chr(124) + 'part')) And "
                        f"((Name = {quote(args.component)}) | (Name = {quote(other)}) || (Name = {quote(other)}))")
                matches = await query("quoted-pipe-or", "query_objects", {"expression": expr})
                assert matches["matched"] == 2 and sorted(o["name"] for o in matches["objects"]) == pair
                assert await witness("after-quoted-pipe-or") == mixed
                assert await query("mixed-rule", "which_rule", cases["which_rule"]) == controls["which_rule"]
                assert await witness("after-mixed-rule") == mixed
                assert await call("get_pcb_rules") == original_rules
                for label, expression in (("empty", "IsComponent And Not IsComponent"), ("all", "All")):
                    await set_mask(True, expression)
                    edge = await witness(label + "-mask", pair)
                    assert edge["highlight_mode"] == 2 and edge["selected_components"] == pair and edge["selected_count"] == 2
                    expected_flags = [0, 0] if label == "empty" else [1, 1]
                    assert all(flags == expected_flags for flags in edge["mask_flags"].values())
                    result = await query(label + "-mask-query", "query_objects", {"expression": "All", "limit": 0})
                    assert result == domain["All"] and await witness("after-" + label + "-mask") == edge
                assert (await call("list_open_documents"))["documents"] == opened_docs
            finally:
                await idle()
                await set_mask(False)
                cleared = await witness("cleared")
                assert cleared["highlight_mode"] == 0 and cleared["mask_flags"] == flags
        finally:
            await idle()
            try:
                await script(f"ResultText := SbxCloseDoc({target});")
                final_docs = (await call("list_open_documents"))["documents"]
                if previous and not any(d["active"] and d["path"] == previous for d in final_docs):
                    await script(f"""
var Doc: IServerDocument;
Doc := SbxFindDoc({quote(previous)});
if Doc <> Nil then Client.ShowDocument(Doc);
ResultText := 'done';
""")
                    final_docs = (await call("list_open_documents"))["documents"]
            finally:
                await idle()
                async with main.altium_bridge.exclusive_execution() as problem:
                    if problem:
                        raise RuntimeError(problem)
                    if pointer.exists() and Path(main.read_altium_text(pointer).strip()) == path:
                        if previous_pointer is None:
                            pointer.unlink()
                        else:
                            pointer.write_bytes(previous_pointer)
            source_hash, copy_hash = digest(source), digest(path)
            save("cleanup", {"input_sha256": original_hash, "source_sha256": source_hash, "copy_sha256": copy_hash,
                             "documents_restored": final_docs == original_docs, "channel_idle": True})
            assert final_docs == original_docs
            assert source_hash == copy_hash == original_hash
    print("Both public queries preserved the PCB Filter mask and native selection.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("board", type=Path)
    parser.add_argument("--component", default="D1")
    parser.add_argument("--pads", nargs=2, default=("1", "2"))
    parser.add_argument("--backend", choices=("managed", "older-sdk", "script"), default="managed")
    parser.add_argument("--implementation-build", type=UUID, help="Expected managed implementation ModuleVersionId")
    args = parser.parse_args()
    if args.backend == "older-sdk" and not args.implementation_build:
        parser.error("--backend older-sdk requires --implementation-build")
    if args.backend == "script" and args.implementation_build:
        parser.error("--implementation-build applies only to managed SDK runs")
    asyncio.run(check(args))
