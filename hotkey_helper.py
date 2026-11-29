"""
PoE Trade Hideout Hopper - global hotkey helper
================================================

Why this exists
---------------
A browser userscript only receives key presses while the browser has focus.
You want F6 to work while Path of Exile is in the foreground, so this tiny
helper registers *system-wide* hotkeys with the Windows API (RegisterHotKey)
and exposes them to the userscript over a local HTTP endpoint.

    [You press F6 in game]
          -> Windows delivers WM_HOTKEY to this process
          -> helper appends an event {"seq": 12, "action": "next"}
          -> userscript (long-polling http://127.0.0.1:47321/poll) receives it
          -> userscript clicks "Travel to Hideout" on the next listing
          -> userscript POSTs the result back to /feedback (optional beep)

Only the Python standard library is used (ctypes + http.server); nothing to
install. Run:   python hotkey_helper.py
Config:         hotkey_config.json next to this file (created on first run).

Security: the server binds to 127.0.0.1 only, so nothing outside this PC can
reach it. It only hands out "a key was pressed" events.
"""

import ctypes
import ctypes.wintypes as wt
import json
import os
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

# --------------------------------------------------------------------------
# Configuration
# --------------------------------------------------------------------------
CONFIG_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "hotkey_config.json")

DEFAULT_CONFIG = {
    "host": "127.0.0.1",
    "port": 47321,
    # action -> key combo. Modifiers: ctrl, alt, shift, win. Keys: F1-F24,
    # A-Z, 0-9, numpad0-numpad9, insert, delete, home, end, pageup, pagedown,
    # pause, scrolllock, etc. Set a value to "" to disable that hotkey.
    "hotkeys": {
        "next": "F6",      # travel to the next listing's hideout
        "reset": "F7",     # forget processed listings, start from the top
        "toggle": "F8",    # pause / resume the userscript
    },
    # Short beeps so you get feedback while in game:
    #   ok = high beep, failed = low beep, empty (no listings left) = two low beeps
    "sounds": True,
}

MOD = {"alt": 0x0001, "ctrl": 0x0002, "control": 0x0002, "shift": 0x0004, "win": 0x0008}
MOD_NOREPEAT = 0x4000  # holding the key down does NOT fire repeatedly

VK = {
    **{f"f{i}": 0x6F + i for i in range(1, 25)},                 # F1=0x70 .. F24=0x87
    **{chr(c).lower(): c for c in range(ord("A"), ord("Z") + 1)},
    **{str(d): 0x30 + d for d in range(10)},
    **{f"numpad{d}": 0x60 + d for d in range(10)},
    "space": 0x20, "pageup": 0x21, "pagedown": 0x22, "end": 0x23, "home": 0x24,
    "left": 0x25, "up": 0x26, "right": 0x27, "down": 0x28,
    "insert": 0x2D, "delete": 0x2E, "pause": 0x13, "scrolllock": 0x91,
    "multiply": 0x6A, "add": 0x6B, "subtract": 0x6D, "decimal": 0x6E, "divide": 0x6F,
    "`": 0xC0, "-": 0xBD, "=": 0xBB, "[": 0xDB, "]": 0xDD, ";": 0xBA, "'": 0xDE,
    ",": 0xBC, ".": 0xBE, "/": 0xBF, "\\": 0xDC,
}


def load_config():
    cfg = json.loads(json.dumps(DEFAULT_CONFIG))  # deep copy
    if os.path.exists(CONFIG_PATH):
        with open(CONFIG_PATH, "r", encoding="utf-8") as f:
            user = json.load(f)
        cfg.update({k: v for k, v in user.items() if k != "hotkeys"})
        cfg["hotkeys"].update(user.get("hotkeys", {}))
    else:
        with open(CONFIG_PATH, "w", encoding="utf-8") as f:
            json.dump(DEFAULT_CONFIG, f, indent=2)
        print(f"Created default config: {CONFIG_PATH}")
    return cfg


def parse_combo(combo):
    """'ctrl+shift+F6' -> (modifiers, vk). Raises ValueError on bad input."""
    parts = [p.strip().lower() for p in combo.split("+") if p.strip()]
    if not parts:
        raise ValueError("empty hotkey")
    mods = MOD_NOREPEAT
    for p in parts[:-1]:
        if p not in MOD:
            raise ValueError(f"unknown modifier '{p}' in '{combo}'")
        mods |= MOD[p]
    key = parts[-1]
    if key not in VK:
        raise ValueError(f"unknown key '{key}' in '{combo}'")
    return mods, VK[key]


# --------------------------------------------------------------------------
# Event queue shared between the hotkey loop and the HTTP server
# --------------------------------------------------------------------------
class EventQueue:
    """Monotonic sequence of hotkey events. Clients long-poll with ?after=<seq>
    and receive every event with a higher seq, so each key press is delivered
    exactly once per client and never replayed."""

    def __init__(self, keep=50):
        self.cond = threading.Condition()
        self.events = []
        self.seq = 0
        self.keep = keep
        self.last_poll = 0.0

    def push(self, action):
        with self.cond:
            self.seq += 1
            self.events.append({"seq": self.seq, "action": action, "t": time.time()})
            self.events = self.events[-self.keep:]
            self.cond.notify_all()
            return self.seq

    def wait_after(self, after, timeout):
        with self.cond:
            self.last_poll = time.time()
            if after < 0:  # first connection: just learn the current seq
                return self.seq, []
            end = time.time() + timeout
            while self.seq <= after:
                remaining = end - time.time()
                if remaining <= 0:
                    break
                self.cond.wait(remaining)
            # Only deliver events younger than 5s: a stale press made while the
            # browser was disconnected should not fire minutes later.
            now = time.time()
            evs = [e for e in self.events if e["seq"] > after and now - e["t"] < 5]
            return self.seq, evs


QUEUE = EventQueue()
CONFIG = {}


def beep(kind):
    if not CONFIG.get("sounds"):
        return
    import winsound
    patterns = {
        "ok": [(1200, 70)],
        "failed": [(300, 220)],
        "empty": [(400, 90), (300, 140)],
        "busy": [(700, 40)],
    }
    for freq, dur in patterns.get(kind, []):
        winsound.Beep(freq, dur)


# --------------------------------------------------------------------------
# HTTP server (127.0.0.1 only)
# --------------------------------------------------------------------------
class Handler(BaseHTTPRequestHandler):
    def _send(self, code, obj):
        body = json.dumps(obj).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        url = urlparse(self.path)
        if url.path == "/poll":
            q = parse_qs(url.query)
            after = int(q.get("after", ["-1"])[0])
            seq, evs = QUEUE.wait_after(after, timeout=20)
            self._send(200, {"seq": seq, "events": evs, "hotkeys": CONFIG["hotkeys"]})
        elif url.path == "/status":
            self._send(200, {"ok": True, "seq": QUEUE.seq, "hotkeys": CONFIG["hotkeys"]})
        else:
            self._send(404, {"error": "not found"})

    def do_POST(self):
        url = urlparse(self.path)
        if url.path == "/feedback":
            length = int(self.headers.get("Content-Length", 0) or 0)
            try:
                data = json.loads(self.rfile.read(length) or b"{}")
            except ValueError:
                data = {}
            result = str(data.get("result", ""))
            msg = str(data.get("message", ""))[:200]
            print(f"  -> {result}: {msg}")
            threading.Thread(target=beep, args=(result,), daemon=True).start()
            self._send(200, {"ok": True})
        else:
            self._send(404, {"error": "not found"})

    def log_message(self, *args):  # keep the console quiet
        pass


# --------------------------------------------------------------------------
# Global hotkeys (Win32 RegisterHotKey + message loop)
# --------------------------------------------------------------------------
user32 = ctypes.WinDLL("user32", use_last_error=True)
WM_HOTKEY = 0x0312
PM_REMOVE = 0x0001


def register_hotkeys(hotkeys):
    """Registers each hotkey; returns {hotkey_id: action}."""
    id_to_action = {}
    for i, (action, combo) in enumerate(hotkeys.items(), start=1):
        if not combo:
            continue
        try:
            mods, vk = parse_combo(combo)
        except ValueError as e:
            print(f"[!] {action}: {e}")
            continue
        if user32.RegisterHotKey(None, i, mods, vk):
            id_to_action[i] = action
            print(f"    {combo:>12}  ->  {action}")
        else:
            err = ctypes.get_last_error()
            print(f"[!] Could not register {combo} for '{action}' (error {err}). "
                  "Another program probably owns it - pick a different key in the config.")
    return id_to_action


def main():
    global CONFIG
    CONFIG = load_config()

    server = ThreadingHTTPServer((CONFIG["host"], CONFIG["port"]), Handler)
    server.daemon_threads = True
    threading.Thread(target=server.serve_forever, daemon=True).start()

    print("PoE Hideout Hopper helper")
    print(f"Listening on http://{CONFIG['host']}:{CONFIG['port']}  (Ctrl+C to quit)")
    print("Global hotkeys:")
    id_to_action = register_hotkeys(CONFIG["hotkeys"])
    if not id_to_action:
        print("No hotkeys registered - exiting.")
        return 1

    msg = wt.MSG()
    last_fire = {}
    try:
        # PeekMessage + short sleep (instead of blocking GetMessage) so Ctrl+C works.
        while True:
            while user32.PeekMessageW(ctypes.byref(msg), None, 0, 0, PM_REMOVE):
                if msg.message == WM_HOTKEY:
                    action = id_to_action.get(msg.wParam)
                    now = time.time()
                    # Debounce: ignore a second press of the same key within 250 ms.
                    if action and now - last_fire.get(action, 0) > 0.25:
                        last_fire[action] = now
                        seq = QUEUE.push(action)
                        connected = now - QUEUE.last_poll < 30
                        print(f"[{time.strftime('%H:%M:%S')}] #{seq} {action}"
                              + ("" if connected else "   (no browser connected!)"))
            time.sleep(0.01)
    except KeyboardInterrupt:
        pass
    finally:
        for i in id_to_action:
            user32.UnregisterHotKey(None, i)
        server.shutdown()
    return 0


if __name__ == "__main__":
    sys.exit(main())
