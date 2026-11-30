"""Verify that managed query_objects and which_rule preserve a native PCB Filter mask.

    python -B dev/check_pcb_query_mask.py BOARD [--component D1] [--pads 1 2]

Run with the SDK adapter active. Choose a saved board with at least two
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
from uuid import uuid4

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
    run = Path(mkdtemp(prefix="pcb-query-mask-", dir=generated))
    print(f"Evidence in {run}", flush=True)
    path = run / f"{run.name}.PcbDoc"
    original_hash = digest(source)
    shutil.copyfile(source, path)
    assert digest(path) == original_hash

    os.environ.update(ALTIUM_MCP_HOME=str(run), ALTIUM_MCP_NATIVE_ADAPTER="auto")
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
        async def call(tool, **params):
            reply = await client.call_tool(tool, params)
            if reply.isError:
                raise RuntimeError(reply.content)
            data = json.loads(reply.content[0].text)
            if data.get("error") or data.get("success") is False:
                raise RuntimeError(data)
            return data

        async def script(body):
            return (await call("run_altium_script", script=body, snapshot=[], timeout_seconds=45))["result"]

        async def idle():
            state = await call("get_altium_command_status")
            if state["pending"]:
                raise RuntimeError(f"Unresolved Altium request {state}. Inspect {path} before cleanup.")

        async def set_mask(apply):
            expression = "IsComponent And (Name = " + quote(args.component) + ")"
            params = {"Apply": "True", "Expr": expression, "Mask": "True", "Select": "False",
                      "Zoom": "False", "ClearExisting": "True"} if apply else {"Clear": "True"}
            setters = "\n".join(f"AddStringParameter({quote(k)}, {quote(v)});" for k, v in params.items())
            actual = await script("var Board: IPCB_Board;\n" + guard +
                                  f"ResetParameters;\n{setters}\nRunProcess('PCB:RunQuery'); ResultText := Board.FileName;")
            assert actual and Path(actual) == path, actual

        async def witness(label, select_component=False):
            # Compare native mask flags independently of the selection. Seeding
            # exactly one component makes the count and selected names a full witness.
            seed = f"if Comp.Name.Text = {quote(args.component)} then Comp.Selected := True;" if select_component else ""
            raw = await script("""
var Board: IPCB_Board; Iter: IPCB_BoardIterator; Comp: IPCB_Component;
""" + guard + ("Board.SelectedObjects_Clear;\n" if select_component else "") + f"""
Iter := Board.BoardIterator_Create;
try
    Iter.AddFilter_ObjectSet(MkSet(eComponentObject));
    Iter.AddFilter_Method(eProcessAll);
    Comp := Iter.FirstPCBObject;
    while Comp <> Nil do
    begin
        {seed}
        List1.Add(Comp.Name.Text + '|' + IntToStr(Ord(Comp.Enabled_Direct)) + '|' +
                  IntToStr(Ord(Comp.Enabled)) + '|' + IntToStr(Ord(Comp.Selected)));
        Comp := Iter.NextPCBObject;
    end;
finally
    Board.BoardIterator_Destroy(Iter);
end;
ResultText := IntToStr(Board.SelectecObjectCount) + #13#10 + List1.Text;
""")
            count, *rows = raw.splitlines()
            parts = [row.rsplit("|", 3) for row in rows]
            flags = {name: [int(direct), int(enabled)] for name, direct, enabled, _ in parts}
            selected = sorted(name for name, _, _, flag in parts if int(flag))
            state = {"mask_flags": flags, "selected_components": selected, "selected_count": int(count)}
            save(label, state)
            assert len(flags) == len(parts), "The board must have unique component designators."
            return state

        async def managed(label, tool, **params):
            # Observe the real journal without replacing the editor, dispatch or archive.
            journal = main.altium_bridge._pending
            with patch.object(journal, "archive", wraps=journal.archive) as archive:
                result = await call(tool, board_path=str(path), **params)
            receipt, = [c.args[0] for c in archive.call_args_list if c.args[0]["command"] == tool]
            rid = receipt["request_id"]
            stored = json.loads((journal.directory / f"completed-{rid}.json").read_text(encoding="utf-8-sig"))
            assert stored == receipt and receipt.get("transport") == "managed", receipt
            request = managed_altium._request("status", uuid4().hex, {"target_request_id": rid}, receipt["instance_id"])
            reply = await asyncio.to_thread(managed_altium._exchange, receipt["pid"], request, 3)
            assert reply and reply[0] == "terminal", reply
            status = reply[1]
            save(label, {"receipt": receipt, "status": status, "public_result": result})
            assert status["success"] and status["native_started"] and status["status"] == "terminal", status
            assert status["pid"] == receipt["pid"] and status["instance_id"] == receipt["instance_id"]
            assert status["result"]["success"] and Path(status["result"]["managed_board_path"]) == path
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
            before = await witness("unmasked", select_component=True)
            flags = before["mask_flags"]
            assert len(flags) >= 2 and all(value == [1, 1] for value in flags.values()), before
            assert before["selected_components"] == [args.component] and before["selected_count"] == 1, before
            pad_a, pad_b = ("IsPad And (Name = " + quote(f"{args.component}-{p}") + ")" for p in args.pads)
            cases = [("query_objects", {"expression": "IsComponent"}),
                     ("which_rule", {"object_a": pad_a, "object_b": pad_b, "rule_kind": "clearance"})]
            controls = {}
            for tool, params in cases:
                controls[tool] = await managed("control-" + tool, tool, **params)
                assert await witness("control-state-" + tool) == before
            assert controls["query_objects"]["matched"] == len(flags) and "distance_mils" in controls["which_rule"]
            try:
                failures = []
                for tool, params in cases:
                    await set_mask(True)
                    masked = await witness("before-masked-" + tool, select_component=True)
                    expected = {name: [1, 1] if name == args.component else [0, 0] for name in flags}
                    assert masked["mask_flags"] == expected, masked
                    assert masked["selected_components"] == [args.component] and masked["selected_count"] == 1, masked
                    result = await managed("masked-" + tool, tool, **params)
                    after = await witness("after-" + tool)
                    if after != masked:
                        failures.append(f"{tool} changed the mask or selection")
                    if result != controls[tool]:
                        failures.append(f"{tool} differed from its unmasked control")
                assert not failures, (failures, run)
            finally:
                await idle()
                await set_mask(False)
                assert (await witness("cleared"))["mask_flags"] == flags
        finally:
            await idle()
            try:
                await script(f"ResultText := SbxCloseDoc({target});")
                if previous:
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
    asyncio.run(check(parser.parse_args()))
