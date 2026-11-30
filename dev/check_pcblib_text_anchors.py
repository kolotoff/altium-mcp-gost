"""Check the public DelphiScript footprint reader on two texts in an open generated PcbLib.

    python -B dev/check_pcblib_text_anchors.py PATH SHOWN LABEL INACTIVE LABEL [--plain SHOWN_LABEL]

Focus the disposable library and display SHOWN before running. Each label must
identify a single text in its footprint. Use justified texts and a library with
a nonzero board origin so the two coordinate systems are distinguishable.
The check leaves the library open and preserves its current footprint.
"""

import argparse
import asyncio
import json
import math
import os
from pathlib import Path
import sys
from tempfile import mkdtemp

from mcp.shared.memory import create_connected_server_and_client_session


ROOT = Path(__file__).resolve().parents[1]
GENERATED = ROOT / "generated"
JUSTIFICATION = ("", "top_left", "center_left", "bottom_left", "top_center", "center",
                 "bottom_center", "top_right", "center_right", "bottom_right")


def literal(value):
    return "'" + str(value).replace("'", "''") + "'"


def native_probe(path, shown, name, label):
    return f"""
var Lib: IPCB_Library; Foot: IPCB_LibComponent; It: IPCB_GroupIterator; Txt: IPCB_Text;
if Client.CurrentView = Nil then Exit;
if UpperCase(SbxNormPath(Client.CurrentView.OwnerDocument.FileName)) <> UpperCase(SbxNormPath({literal(path)})) then Exit;
Lib := PCBServer.GetCurrentPCBLibrary;
if Lib = Nil then Exit;
if UpperCase(SbxNormPath(Lib.Board.FileName)) <> UpperCase(SbxNormPath({literal(path)})) then Exit;
if Lib.CurrentComponent.Name <> {literal(shown)} then Exit;
for I1 := 0 to Lib.ComponentCount - 1 do
begin
    Foot := Lib.GetComponent(I1);
    if Foot.Name = {literal(name)} then
    begin
        It := Foot.GroupIterator_Create;
        try
            It.AddFilter_ObjectSet(MkSet(eTextObject));
            Txt := It.FirstPCBObject;
            while Txt <> Nil do
            begin
                if Txt.Text = {literal(label)} then
                begin
                    I2 := 0; I3 := 0; I4 := 0;
                    if Txt.AdvanceSnapping then
                    begin
                        I2 := Txt.TTFInvertedTextJustify; I3 := Txt.SnapPointX; I4 := Txt.SnapPointY;
                    end;
                    List1.Add(IntToStr(Lib.Board.XOrigin) + ',' +
                        IntToStr(Lib.Board.YOrigin) + ',' + IntToStr(Txt.XLocation) + ',' +
                        IntToStr(Txt.YLocation) + ',' + IntToStr(I2) + ',' + IntToStr(I3) + ',' + IntToStr(I4));
                end;
                Txt := It.NextPCBObject;
            end;
        finally
            Foot.GroupIterator_Destroy(It);
        end;
    end;
end;
ResultText := List1.Text;
"""


async def check(args):
    path = args.path.resolve(strict=True)
    if not path.is_relative_to(GENERATED.resolve()) or path.suffix.lower() != ".pcblib":
        raise ValueError("Choose a disposable .PcbLib inside the repository's generated directory.")
    if args.shown.casefold() == args.inactive.casefold():
        raise ValueError("Choose two distinct footprints.")
    run = Path(mkdtemp(prefix="pcblib-anchor-check-", dir=GENERATED))
    print(f"Evidence in {run}", flush=True)
    os.environ.update(ALTIUM_MCP_HOME=str(run), ALTIUM_MCP_NATIVE_ADAPTER="script")
    sys.path.insert(0, str(ROOT))
    from server import main

    main.SANDBOX_RUNS = run / "sandbox-runs"
    main.SANDBOX_DIALOGS = run / "sandbox-dialogs"
    async with create_connected_server_and_client_session(main.mcp) as client:
        async def call(tool, **params):
            reply = await client.call_tool(tool, params)
            if reply.isError:
                raise RuntimeError(reply.content)
            result = json.loads(reply.content[0].text)
            if result.get("success") is False or result.get("error"):
                raise RuntimeError(result)
            return result

        cases = [(args.shown, args.shown_label, True), (args.inactive, args.inactive_label, True)]
        if args.plain is not None:
            cases.append((args.shown, args.plain, False))
        for i, (name, label, anchored) in enumerate(cases):
            probe = await call("run_altium_script", script=native_probe(path, args.shown, name, label),
                               timeout_seconds=30, snapshot=[])
            lines = probe["result"].splitlines()
            assert len(lines) == 1, f"Check the active library, shown footprint, and unique text {label!r} in {name!r}"
            ox, oy, x, y, justification, ax, ay = map(int, lines[0].split(","))
            assert ox or oy, "Use a library with a nonzero board origin."
            assert justification in (range(1, 10) if anchored else (0,)), (name, label, justification)
            if name != args.shown:
                ox = oy = 0
            dump = await call("get_footprint_primitives", library_path=str(path), footprint_name=name)
            assert Path(dump["library_path"]) == path and dump["footprint_name"] == name
            item, = [p for p in dump["primitives"] if p.get("type") == "text" and p["text"] == label]
            (run / f"case-{i}.json").write_text(json.dumps({"native": lines[0], "text": item}, indent=2))
            units_per_mil = 10_000
            expected = {"x": (x - ox) / units_per_mil, "y": (y - oy) / units_per_mil}
            if anchored:
                assert item["justification"] == JUSTIFICATION[justification], item
                expected.update(anchor_x=(ax - ox) / units_per_mil, anchor_y=(ay - oy) / units_per_mil)
            else:
                assert not {"justification", "anchor_x", "anchor_y"}.intersection(item), item
            for field, value in expected.items():
                # The public dump rounds native coordinates to three decimal places in mils.
                assert math.isclose(item[field], value, abs_tol=0.000501, rel_tol=0), (field, item, value)
        shown_after = await call("run_altium_script", timeout_seconds=30, snapshot=[], script=f"""
var Lib: IPCB_Library;
Lib := PCBServer.GetCurrentPCBLibrary;
if Lib = Nil then Exit;
if UpperCase(SbxNormPath(Lib.Board.FileName)) <> UpperCase(SbxNormPath({literal(path)})) then Exit;
ResultText := Lib.CurrentComponent.Name;
""")
        assert shown_after["result"] == args.shown, shown_after["result"]
        state = await call("get_altium_command_status")
        assert not state["pending"], state


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("path", type=Path)
    for arg in ("shown", "shown_label", "inactive", "inactive_label"):
        parser.add_argument(arg)
    parser.add_argument("--plain", help="Optional plain text label in the shown footprint.")
    asyncio.run(check(parser.parse_args()))
    print("Public DelphiScript footprint text reads passed.")
