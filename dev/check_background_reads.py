"""Verify background SDK reads through the stdio launcher. Never locks or unlocks Windows.

Run with the server's Python environment, with Altium and its managed bridge running:
    python -B dev/check_background_reads.py background --wait 30
    python -B dev/check_background_reads.py locked --wait 120
"""
import argparse
import asyncio
from contextlib import asynccontextmanager, suppress
import ctypes
from ctypes import wintypes
import json
import os
from pathlib import Path
import re
import sys
from tempfile import mkdtemp
import time
from uuid import uuid4

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client
import win32gui
import win32process
import win32ts

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from server import managed_altium, win_processes
from server.main import EXCHANGE_DIR

user32 = ctypes.WinDLL("user32", use_last_error=True)
wts = ctypes.WinDLL("wtsapi32", use_last_error=True)
wts.WTSQuerySessionInformationW.argtypes = [
    wintypes.HANDLE, wintypes.DWORD, ctypes.c_int, ctypes.POINTER(ctypes.c_void_p), ctypes.POINTER(wintypes.DWORD)]
wts.WTSFreeMemory.argtypes = [ctypes.c_void_p]
wts.WTSFreeMemory.restype = None


class SessionHeader(ctypes.Structure):
    _fields_ = [("session_id", wintypes.DWORD), ("state", ctypes.c_int), ("flags", wintypes.LONG)]


class SessionData(ctypes.Union):
    # The full WTSINFOEX_LEVEL1_W contains LARGE_INTEGER members.
    _fields_ = [("header", SessionHeader), ("alignment", ctypes.c_int64)]


class SessionInfo(ctypes.Structure):
    _fields_ = [("level", wintypes.DWORD), ("data", SessionData)]


def session_locked():
    session = win32ts.ProcessIdToSessionId(os.getpid())
    buf, size = ctypes.c_void_p(), wintypes.DWORD()
    if not wts.WTSQuerySessionInformationW(None, session, 25, ctypes.byref(buf), ctypes.byref(size)):  # WTSSessionInfoEx
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        if not buf or size.value < ctypes.sizeof(SessionInfo):
            raise RuntimeError("Incomplete Windows session information")
        info = ctypes.cast(buf, ctypes.POINTER(SessionInfo)).contents
        header = info.data.header
        if info.level != 1 or header.session_id != session or header.flags not in (0, 1):
            raise RuntimeError("Cannot confirm the session lock state")
        return header.flags == 0
    finally:
        wts.WTSFreeMemory(buf)


def window_pid(hwnd):
    try:
        return win32process.GetWindowThreadProcessId(hwnd)[1] if hwnd else None
    except win32gui.error:
        return None  # A window may close between the event and the callback.


class GuiThreadInfo(ctypes.Structure):
    _fields_ = [("size", wintypes.DWORD), ("flags", wintypes.DWORD),
                ("active", wintypes.HWND), ("focus", wintypes.HWND), ("capture", wintypes.HWND),
                ("menu", wintypes.HWND), ("move", wintypes.HWND), ("caret", wintypes.HWND),
                ("rect", wintypes.RECT)]


def input_state():
    if session_locked():
        return None
    info = GuiThreadInfo()
    info.size = ctypes.sizeof(info)
    if not user32.GetGUIThreadInfo(0, ctypes.byref(info)):
        raise ctypes.WinError(ctypes.get_last_error())
    return info.focus, info.capture, win32gui.GetCursorPos()


@asynccontextmanager
async def observe_foreground(editor):
    callback_type = ctypes.WINFUNCTYPE(None, wintypes.HANDLE, wintypes.DWORD, wintypes.HWND,
                                       wintypes.LONG, wintypes.LONG, wintypes.DWORD, wintypes.DWORD)
    events = []

    @callback_type
    def on_event(hook, event, hwnd, object_id, child, thread_id, timestamp):
        if window_pid(hwnd) == editor:
            events.append(timestamp)

    user32.SetWinEventHook.argtypes = [wintypes.DWORD, wintypes.DWORD, wintypes.HMODULE, callback_type,
                                      wintypes.DWORD, wintypes.DWORD, wintypes.DWORD]
    user32.SetWinEventHook.restype = wintypes.HANDLE
    user32.UnhookWinEvent.argtypes = [wintypes.HANDLE]
    hook = user32.SetWinEventHook(3, 3, None, on_event, 0, 0, 0)  # EVENT_SYSTEM_FOREGROUND, out of context
    if not hook:
        raise ctypes.WinError(ctypes.get_last_error())

    async def pump():
        while True:
            win32gui.PumpWaitingMessages()
            await asyncio.sleep(0.01)

    task = asyncio.create_task(pump())
    try:
        yield events
    finally:
        win32gui.PumpWaitingMessages()
        user32.UnhookWinEvent(hook)
        task.cancel()
        with suppress(asyncio.CancelledError):
            await task


def terminal_receipt(tool, log, editor):
    matches = re.findall(r"Managed Altium SDK command " + tool + r" \(request_id=([a-f0-9]{32}),", log)
    assert len(matches) == 1, (tool, matches)
    rid = matches[0]
    receipt = json.loads((EXCHANGE_DIR / f"completed-{rid}.json").read_text(encoding="utf-8-sig"))
    assert (receipt["transport"], receipt["command"], receipt["pid"]) == ("managed", tool, editor)
    request = managed_altium._request("status", uuid4().hex, {"target_request_id": rid}, receipt["instance_id"])
    kind, status = managed_altium._exchange(editor, request, 3)
    assert kind == "terminal" and status["status"] == "terminal" and status["result"]["success"], status
    return {"tool": tool, "request_id": rid, "implementation_build": status["implementation_build"],
            "timings_ms": status["timings_ms"]}


async def check(state, wait):
    editors = win_processes.pids_by_name("X2.EXE")
    if len(editors) != 1:
        raise RuntimeError("Start one Altium instance and its managed bridge before running this check")
    editor = editors[0]
    locked = state == "locked"

    def admitted():
        if locked:
            return session_locked()
        return not session_locked() and window_pid(win32gui.GetForegroundWindow()) not in (None, editor)

    deadline = time.monotonic() + wait
    while not admitted():
        if time.monotonic() >= deadline:
            raise RuntimeError("Requested desktop state was not observed. No editor request was sent.")
        await asyncio.sleep(0.25)

    generated = ROOT / "generated"
    generated.mkdir(exist_ok=True)
    out = Path(mkdtemp(prefix=f"background-reads-{state}-", dir=generated))
    print(f"Evidence in {out}", flush=True)
    log_path = out / "stdio.log"
    process = StdioServerParameters(command=sys.executable, args=["-B", str(ROOT / "start_server.py"), "--background"],
                                    env={**os.environ, "ALTIUM_MCP_LOG_LEVEL": "INFO"})
    counts = {}
    async with observe_foreground(editor) as events:
        assert admitted()
        before = input_state()
        foreground = win32gui.GetForegroundWindow()
        with log_path.open("w", encoding="utf-8") as log:
            async with stdio_client(process, errlog=log) as (rx, tx), ClientSession(rx, tx) as client:
                await client.initialize()

                async def call(tool, params=None):
                    assert admitted(), "Desktop state changed before the editor request"
                    reply = await client.call_tool(tool, params or {})
                    assert not reply.isError, reply.content
                    assert admitted(), "Desktop state changed during the editor request"
                    return json.loads(reply.content[0].text)

                assert (await call("get_altium_command_status"))["pending"] is False
                docs = await call("list_open_documents")
                counts["list_open_documents"] = len(docs["documents"])
                active = next((doc for doc in docs["documents"] if doc["active"]), {})
                if active.get("kind", "").upper() in ("PCBLIB", "SCHLIB"):
                    result = await call("inspect_library_components", {"library_path": active["path"], "limit": 1})
                    counts["inspect_library_components"] = result["total"]
                    assert (await call("get_board_summary")).get("error")
                elif active.get("kind", "").upper() == "PCB":
                    result = await call("get_pcb_layer_stackup")
                    counts["get_pcb_layer_stackup"] = len(result["layers"])

                assert (await client.call_tool("get_screenshot", {})).isError
                assert (await call("get_altium_command_status"))["pending"] is False
                await asyncio.sleep(0.15)
        after = input_state()
        same_foreground = foreground == win32gui.GetForegroundWindow()
        assert admitted(), "Desktop state changed before verification completed"

    log = log_path.read_text(encoding="utf-8")
    assert "Launched Altium with script" not in log
    if "inspect_library_components" in counts:
        assert "Managed adapter declined get_board_summary before execution" in log
    proof = {"locked_before_and_after_requests": locked, "altium_foreground_events": len(events),
             "same_foreground_window": same_foreground, "command_channel_idle": True,
             "receipts": [dict(terminal_receipt(tool, log, editor), count=count) for tool, count in counts.items()]}
    if not locked:
        proof.update(same_keyboard_focus=before[0] == after[0], same_mouse_capture=before[1] == after[1],
                     same_cursor_position=before[2] == after[2])
    (out / "proof.json").write_text(json.dumps(proof, indent=2), encoding="utf-8")
    assert not events, "Altium came to the foreground during verification"


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("state", choices=("background", "locked"))
    parser.add_argument("--wait", type=float, default=0, help="Seconds to wait for the requested desktop state")
    args = parser.parse_args()
    asyncio.run(check(args.state, args.wait))
