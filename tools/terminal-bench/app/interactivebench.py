"""Interactive WinUI benchmarks under continuous load, strictly in --background mode.

Modes:
  tabswitch  Switch across N connected flooding Telnet tabs via UIA SelectionItemPattern.
  resize     Step window size via SetWindowPos(SWP_NOACTIVATE) while tabs continuously flood.
  echo       Type into a foreground loopback echo tab while background tabs flood, measuring
             keystroke-to-present latency from RESESH_FRAME_STATS (input-<pid>.csv).
  soak       Sustained flood + tab/resize churn sampling private bytes, working set, GDI/USER
             object counts, and kernel handle count to surface leaks.

Examples:
    python tools/terminal-bench/app/interactivebench.py --mode all --save base
    python tools/terminal-bench/app/interactivebench.py --mode tabswitch,resize --base base
"""

from __future__ import annotations

import argparse
import ctypes as ct
import ctypes.wintypes as wt
import hashlib
import json
import math
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import threading
import time
import uuid

TOOLS_DIR = Path(__file__).resolve().parents[2]
REPO = TOOLS_DIR.parent
BENCH_DIR = REPO / ".artifacts" / "bench"
DEFAULT_EXES = [
    REPO / r"src\App\bin\x64\Release\net10.0-windows10.0.19041.0\Resesh.App.exe",
    REPO / r"src\App\bin\x64\Debug\net10.0-windows10.0.19041.0\Resesh.App.exe",
]

sys.path.insert(0, str(TOOLS_DIR / "terminal-bench"))
import framestats

user32 = ct.WinDLL("user32", use_last_error=True)
kernel32 = ct.WinDLL("kernel32", use_last_error=True)
psapi = ct.WinDLL("psapi", use_last_error=True)
user32.SetProcessDpiAwarenessContext(ct.c_void_p(-4))

EnumWindowsProc = ct.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)

SW_SHOWNOACTIVATE = 4
HWND_BOTTOM = 1
SWP_NOACTIVATE = 0x0010
SWP_SHOWWINDOW = 0x0040
GR_GDIOBJECTS = 0
GR_USEROBJECTS = 1

FLOOD_BLOCK = b"2026-12-21 08:00:00 INFO interface xe-0/0/1 link up 10000 Mbps rx=9182736 tx=8172635\r\n" * 32


class ProcessMemoryCountersEx(ct.Structure):
    _fields_ = [("cb", wt.DWORD), ("faults", wt.DWORD)] + [
        (name, ct.c_size_t)
        for name in (
            "peakWorkingSet",
            "workingSet",
            "peakPagedPool",
            "pagedPool",
            "peakNonpagedPool",
            "nonpagedPool",
            "pagefile",
            "peakPagefile",
            "private",
        )
    ]


def find_exe(explicit: str | None) -> Path:
    if explicit:
        p = Path(explicit).resolve()
        if not p.is_file():
            raise SystemExit(f"executable not found: {p}")
        return p
    for candidate in DEFAULT_EXES:
        if candidate.is_file():
            return candidate
    raise SystemExit("Resesh.App.exe not found; build src/App first or pass --exe")


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def quantile(values: list[float], q: float) -> float:
    if not values:
        return float("nan")
    s = sorted(values)
    idx = (len(s) - 1) * q
    lo = int(idx)
    hi = min(lo + 1, len(s) - 1)
    return s[lo] + (s[hi] - s[lo]) * (idx - lo)


def find_window(pid: int, timeout: float = 40.0) -> int:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        found: list[int] = []

        def cb(hwnd, _):
            owner = wt.DWORD()
            user32.GetWindowThreadProcessId(hwnd, ct.byref(owner))
            if owner.value == pid and user32.IsWindowVisible(hwnd):
                buf = ct.create_unicode_buffer(512)
                user32.GetWindowTextW(hwnd, buf, 512)
                if "resesh" in buf.value.lower():
                    found.append(hwnd)
            return True

        user32.EnumWindows(EnumWindowsProc(cb), 0)
        if found:
            return found[0]
        time.sleep(0.2)
    raise RuntimeError("resesh window did not appear")


def set_background_size(hwnd: int, width: int, height: int, x: int = 20, y: int = 20) -> None:
    user32.ShowWindow(hwnd, SW_SHOWNOACTIVATE)
    user32.SetWindowPos(hwnd, HWND_BOTTOM, x, y, width, height, SWP_NOACTIVATE | SWP_SHOWWINDOW)


def sample_resources(proc: subprocess.Popen) -> dict[str, float]:
    handle = wt.HANDLE(int(proc._handle))
    mem = ProcessMemoryCountersEx()
    mem.cb = ct.sizeof(mem)
    if not psapi.GetProcessMemoryInfo(handle, ct.byref(mem), mem.cb):
        raise ct.WinError()
    handles = wt.DWORD()
    kernel32.GetProcessHandleCount(handle, ct.byref(handles))
    gdi = user32.GetGuiResources(handle, GR_GDIOBJECTS)
    user = user32.GetGuiResources(handle, GR_USEROBJECTS)
    return {
        "private_mib": round(mem.private / 1048576.0, 1),
        "working_set_mib": round(mem.workingSet / 1048576.0, 1),
        "gdi": int(gdi),
        "user": int(user),
        "handles": int(handles.value),
    }


def write_telnet_layout(data_dir: Path, ports: list[int], width: int = 1280, height: int = 800) -> None:
    sessions = [
        {
            "id": str(uuid.uuid5(uuid.NAMESPACE_DNS, f"resesh-ibench-{i}")),
            "name": f"tab-{i:02d}",
            "kind": "telnet",
            "host": "127.0.0.1",
            "port": port,
        }
        for i, port in enumerate(ports)
    ]
    (data_dir / "sessions.json").write_text(json.dumps({"sessions": sessions}), encoding="utf-8")
    settings = {
        "reopenLastLayoutAtStartup": True,
        "windowPlacement": {"x": 20, "y": 20, "width": width, "height": height, "isMaximized": False},
    }
    (data_dir / "settings.json").write_text(json.dumps(settings), encoding="utf-8")
    layout = {
        "workspaces": [],
        "lastLayout": {
            "groups": [{"tabs": [{"sessionId": s["id"]} for s in sessions], "activeTabIndex": 0}],
            "layout": {"groupIndex": 0},
        },
    }
    (data_dir / "workspaces.json").write_text(json.dumps(layout), encoding="utf-8")


class FloodCluster:
    """Loopback Telnet server that accepts N clients and floods them at 20 Hz."""

    def __init__(self, expected: int):
        self.expected = expected
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.sock.bind(("127.0.0.1", 0))
        self.sock.listen(128)
        self.port = self.sock.getsockname()[1]
        self.clients: list[socket.socket] = []
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None

    def accept_all(self, timeout: float = 40.0) -> None:
        deadline = time.monotonic() + timeout
        for _ in range(self.expected):
            rem = deadline - time.monotonic()
            if rem <= 0:
                raise RuntimeError(f"timed out accepting clients ({len(self.clients)}/{self.expected})")
            self.sock.settimeout(max(0.1, rem))
            client, _ = self.sock.accept()
            client.settimeout(2.0)
            client.sendall(b"admin@mx# ")
            self.clients.append(client)

    def start_flood(self) -> None:
        def loop():
            t0 = time.perf_counter()
            tick = 0
            while not self._stop.is_set():
                for c in self.clients:
                    try:
                        c.sendall(FLOOD_BLOCK)
                    except OSError:
                        pass
                tick += 1
                delay = t0 + tick * 0.05 - time.perf_counter()
                if delay > 0:
                    self._stop.wait(delay)

        self._thread = threading.Thread(target=loop, daemon=True)
        self._thread.start()

    def stop_flood(self) -> None:
        self._stop.set()
        if self._thread is not None:
            self._thread.join(timeout=2.0)

    def close(self) -> None:
        self.stop_flood()
        try:
            self.sock.close()
        except OSError:
            pass
        for c in self.clients:
            try:
                c.close()
            except OSError:
                pass


class EchoServer:
    """Single loopback Telnet echo server that echoes received bytes immediately."""

    def __init__(self):
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.sock.bind(("127.0.0.1", 0))
        self.sock.listen(4)
        self.port = self.sock.getsockname()[1]
        self.client: socket.socket | None = None
        self.echoed_bytes = 0
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None

    def accept_and_echo(self, timeout: float = 30.0) -> None:
        self.sock.settimeout(timeout)
        self.client, _ = self.sock.accept()
        self.client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.client.settimeout(0.2)
        self.client.sendall(b"echo@mx# ")

        def loop():
            assert self.client is not None
            while not self._stop.is_set():
                try:
                    data = self.client.recv(4096)
                except socket.timeout:
                    continue
                except OSError:
                    break
                if not data:
                    break
                try:
                    self.client.sendall(data)
                    self.echoed_bytes += len(data)
                except OSError:
                    break

        self._thread = threading.Thread(target=loop, daemon=True)
        self._thread.start()

    def close(self) -> None:
        self._stop.set()
        if self._thread is not None:
            self._thread.join(timeout=2.0)
        for s in (self.client, self.sock):
            if s is not None:
                try:
                    s.close()
                except OSError:
                    pass


def launch_background(exe: Path, data_dir: Path, frame_dir: Path) -> tuple[subprocess.Popen, int]:
    frame_dir.mkdir(parents=True, exist_ok=True)
    env = os.environ.copy()
    env["RESESH_FRAME_STATS"] = str(frame_dir)
    env.pop("RESESH_LAUNCH_STATS", None)
    env.pop("RESESH_EXIT_AFTER_FIRST_FRAME", None)
    proc = subprocess.Popen(
        [str(exe), "--background", "--data-dir", str(data_dir)],
        env=env,
        creationflags=subprocess.CREATE_NO_WINDOW,
    )
    try:
        hwnd = find_window(proc.pid)
        set_background_size(hwnd, 1280, 800)
        return proc, hwnd
    except BaseException:
        proc.kill()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            pass
        raise


def extract_frame_metrics(frame_dir: Path) -> dict[str, float]:
    fs = framestats.summarize(str(frame_dir), keep_all=False) or framestats.summarize(str(frame_dir), keep_all=True)
    out: dict[str, float] = {}
    if not fs:
        return out
    for k in (
        "fps",
        "cpu p50",
        "cpu p99",
        "gpu p50",
        "ui lag p50",
        "ui lag p99",
        "ui lag max",
        "gaps>50ms",
        "gc ms/s",
    ):
        v = fs.get(k)
        if isinstance(v, (int, float)) and not math.isnan(v):
            out[k] = round(float(v), 2)
    return out


def uia_switch_tabs(hwnd: int, switches: int, pace_ms: int) -> list[float]:
    """Select TabItems via UIA SelectionItemPattern inside a single PowerShell process."""
    script = f"""
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$root = [Windows.Automation.AutomationElement]::FromHandle([IntPtr]{hwnd})
$cond = New-Object Windows.Automation.PropertyCondition(
    [Windows.Automation.AutomationElement]::ControlTypeProperty,
    [Windows.Automation.ControlType]::TabItem)
$tabs = $root.FindAll([Windows.Automation.TreeScope]::Descendants, $cond)
if ($tabs.Count -lt 2) {{ Write-Error "found only $($tabs.Count) TabItems"; exit 2 }}
$stride = [Math]::Max(1, [Math]::Floor($tabs.Count / 5))
if ($stride -gt 1) {{
    $a = $tabs.Count
    $b = $stride
    while ($b -ne 0) {{ $t = $a % $b; $a = $b; $b = $t }}
    while ($a -ne 1 -and $stride -gt 1) {{
        $stride--
        $a = $tabs.Count
        $b = $stride
        while ($b -ne 0) {{ $t = $a % $b; $a = $b; $b = $t }}
    }}
}}
$sw = [Diagnostics.Stopwatch]::new()
$idx = 0
for ($i = 0; $i -lt {switches}; $i++) {{
    $idx = ($idx + $stride) % $tabs.Count
    $item = $tabs[$idx]
    $pat = $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern)
    $sw.Restart()
    $pat.Select()
    $sw.Stop()
    [Console]::WriteLine([string]::Format([Globalization.CultureInfo]::InvariantCulture, "{{0:F3}}", $sw.Elapsed.TotalMilliseconds))
    Start-Sleep -Milliseconds {pace_ms}
}}
"""
    r = subprocess.run(
        ["powershell.exe", "-NoProfile", "-Command", script],
        capture_output=True,
        text=True,
        timeout=max(60, int(switches * pace_ms / 1000) + 45),
    )
    if r.returncode != 0:
        raise RuntimeError(f"UIA tab switch failed: {r.stderr.strip()}")
    return [float(line.strip()) for line in r.stdout.splitlines() if line.strip()]


def run_tabswitch(exe: Path, tabs: int, switches: int, pace_ms: int) -> dict[str, float]:
    with tempfile.TemporaryDirectory(prefix="resesh-tabswitch-") as scratch:
        root = Path(scratch)
        data_dir, frame_dir = root / "data", root / "frames"
        data_dir.mkdir()
        cluster = FloodCluster(tabs)
        write_telnet_layout(data_dir, [cluster.port] * tabs)
        proc = None
        try:
            proc, hwnd = launch_background(exe, data_dir, frame_dir)
            cluster.accept_all()
            time.sleep(2.5)
            cluster.start_flood()
            time.sleep(1.0)
            times_ms = uia_switch_tabs(hwnd, switches, pace_ms)
            time.sleep(0.5)
            cluster.stop_flood()
            time.sleep(0.5)
        finally:
            cluster.close()
            if proc is not None:
                proc.kill()
                proc.wait(timeout=10)

        metrics = {
            "tabs": tabs,
            "switches": len(times_ms),
            "switch_p50_ms": round(quantile(times_ms, 0.50), 2),
            "switch_p95_ms": round(quantile(times_ms, 0.95), 2),
            "switch_max_ms": round(max(times_ms), 2),
        }
        metrics.update(extract_frame_metrics(frame_dir))
        return metrics


def run_resize(exe: Path, tabs: int, steps: int, pace_ms: int) -> dict[str, float]:
    sizes = [
        (1024, 700),
        (1440, 900),
        (1920, 1080),
        (1280, 800),
        (1600, 960),
        (1100, 720),
        (1800, 1000),
        (1280, 800),
    ]
    with tempfile.TemporaryDirectory(prefix="resesh-resize-") as scratch:
        root = Path(scratch)
        data_dir, frame_dir = root / "data", root / "frames"
        data_dir.mkdir()
        cluster = FloodCluster(tabs)
        write_telnet_layout(data_dir, [cluster.port] * tabs)
        proc = None
        try:
            proc, hwnd = launch_background(exe, data_dir, frame_dir)
            cluster.accept_all()
            time.sleep(2.0)
            cluster.start_flood()
            time.sleep(1.0)
            call_ms: list[float] = []
            for i in range(steps):
                w, h = sizes[i % len(sizes)]
                t0 = time.perf_counter()
                set_background_size(hwnd, w, h)
                call_ms.append((time.perf_counter() - t0) * 1000.0)
                time.sleep(pace_ms / 1000.0)
            cluster.stop_flood()
            time.sleep(0.5)
        finally:
            cluster.close()
            if proc is not None:
                proc.kill()
                proc.wait(timeout=10)

        metrics = {
            "tabs": tabs,
            "steps": len(call_ms),
            "resize_call_p50_ms": round(quantile(call_ms, 0.50), 2),
            "resize_call_p95_ms": round(quantile(call_ms, 0.95), 2),
            "resize_call_max_ms": round(max(call_ms), 2),
        }
        metrics.update(extract_frame_metrics(frame_dir))
        return metrics


def run_echo(exe: Path, bg_tabs: int, keys: int) -> dict[str, float]:
    with tempfile.TemporaryDirectory(prefix="resesh-echo-") as scratch:
        root = Path(scratch)
        data_dir, frame_dir = root / "data", root / "frames"
        data_dir.mkdir()
        echo = EchoServer()
        cluster = FloodCluster(bg_tabs) if bg_tabs > 0 else None
        ports = [echo.port] + ([cluster.port] * bg_tabs if cluster else [])
        write_telnet_layout(data_dir, ports)
        proc = None
        try:
            proc, hwnd = launch_background(exe, data_dir, frame_dir)
            echo.accept_and_echo()
            if cluster:
                cluster.accept_all()
            time.sleep(2.0)
            if cluster:
                cluster.start_flood()
                time.sleep(1.0)

            for i in range(keys):
                ch = chr(ord("a") + (i % 26))
                r = subprocess.run(
                    ["winapp", "ui", "send-keys", ch, "--verbatim", "-w", str(hwnd)],
                    capture_output=True,
                    text=True,
                    timeout=15,
                )
                if r.returncode != 0:
                    raise RuntimeError(f"winapp ui send-keys failed: {(r.stdout + r.stderr).strip()}")
                time.sleep(0.08)

            time.sleep(0.6)
            if cluster:
                cluster.stop_flood()
            time.sleep(0.5)
        finally:
            echoed = echo.echoed_bytes
            echo.close()
            if cluster:
                cluster.close()
            if proc is not None:
                proc.kill()
                proc.wait(timeout=10)

        inp_us = framestats.load_input(str(frame_dir))
        metrics: dict[str, float] = {
            "bg_tabs": bg_tabs,
            "keys_sent": keys,
            "bytes_echoed": echoed,
            "input_samples": len(inp_us),
        }
        if inp_us:
            metrics["input_p50_ms"] = round(quantile(inp_us, 0.50) / 1000.0, 2)
            metrics["input_p95_ms"] = round(quantile(inp_us, 0.95) / 1000.0, 2)
            metrics["input_max_ms"] = round(max(inp_us) / 1000.0, 2)
        metrics.update(extract_frame_metrics(frame_dir))
        return metrics


def run_soak(exe: Path, tabs: int, duration_s: float) -> dict[str, float]:
    with tempfile.TemporaryDirectory(prefix="resesh-soak-") as scratch:
        root = Path(scratch)
        data_dir, frame_dir = root / "data", root / "frames"
        data_dir.mkdir()
        cluster = FloodCluster(tabs)
        write_telnet_layout(data_dir, [cluster.port] * tabs)
        proc = None
        samples: list[dict[str, float]] = []
        stop_churn = threading.Event()
        try:
            proc, hwnd = launch_background(exe, data_dir, frame_dir)
            cluster.accept_all()
            time.sleep(2.5)
            cluster.start_flood()

            def churn():
                sizes = [(1280, 800), (1440, 900), (1120, 740)]
                step = 0
                while not stop_churn.is_set():
                    try:
                        uia_switch_tabs(hwnd, 4, 120)
                    except RuntimeError:
                        pass
                    w, h = sizes[step % len(sizes)]
                    set_background_size(hwnd, w, h)
                    step += 1
                    stop_churn.wait(0.4)

            churn_thread = threading.Thread(target=churn, daemon=True)
            churn_thread.start()

            deadline = time.monotonic() + duration_s
            while time.monotonic() < deadline:
                samples.append(sample_resources(proc))
                time.sleep(2.0)

            stop_churn.set()
            churn_thread.join(timeout=5.0)
            cluster.stop_flood()
            time.sleep(0.5)
            samples.append(sample_resources(proc))
        finally:
            stop_churn.set()
            cluster.close()
            if proc is not None:
                proc.kill()
                proc.wait(timeout=10)

        warm = samples[len(samples) // 4]
        end = samples[-1]
        metrics: dict[str, float] = {
            "tabs": tabs,
            "duration_s": duration_s,
            "samples": len(samples),
            "private_warm_mib": warm["private_mib"],
            "private_end_mib": end["private_mib"],
            "private_delta_mib": round(end["private_mib"] - warm["private_mib"], 1),
            "working_set_end_mib": end["working_set_mib"],
            "gdi_warm": warm["gdi"],
            "gdi_end": end["gdi"],
            "gdi_delta": end["gdi"] - warm["gdi"],
            "user_warm": warm["user"],
            "user_end": end["user"],
            "user_delta": end["user"] - warm["user"],
            "handles_warm": warm["handles"],
            "handles_end": end["handles"],
            "handles_delta": end["handles"] - warm["handles"],
        }
        metrics.update(extract_frame_metrics(frame_dir))
        return metrics


def print_mode(mode: str, metrics: dict[str, float], base: dict[str, float] | None) -> None:
    print(f"\n### {mode}")
    if base:
        print("| metric | base | current | delta |")
        print("|---|---:|---:|---:|")
        for k, v in metrics.items():
            b = base.get(k)
            if isinstance(b, (int, float)) and isinstance(v, (int, float)) and b != 0:
                delta = f"{(v - b) / b * 100:+.1f}%"
                print(f"| {k} | {b} | {v} | {delta} |")
            else:
                print(f"| {k} | {b if b is not None else '-'} | {v} | - |")
    else:
        print("| metric | value |")
        print("|---|---:|")
        for k, v in metrics.items():
            print(f"| {k} | {v} |")


def main() -> int:
    parser = argparse.ArgumentParser(description="Interactive background benchmarks for resesh.")
    parser.add_argument("--exe", help="Path to Resesh.App.exe")
    parser.add_argument("--mode", default="all", help="Comma-separated: tabswitch,resize,echo,soak or all")
    parser.add_argument("--tabs", type=int, default=50, help="Tabs for tabswitch mode (default: 50)")
    parser.add_argument("--switches", type=int, default=30, help="Tab switches for tabswitch mode (default: 30)")
    parser.add_argument("--switch-pace-ms", type=int, default=100, help="Pause between tab switches in ms")
    parser.add_argument("--resize-tabs", type=int, default=4, help="Flooding tabs for resize mode (default: 4)")
    parser.add_argument("--resize-steps", type=int, default=24, help="Resize steps (default: 24)")
    parser.add_argument("--resize-pace-ms", type=int, default=150, help="Pause between resizes in ms")
    parser.add_argument("--bg-tabs", type=int, default=20, help="Background flooding tabs for echo mode (default: 20)")
    parser.add_argument("--keys", type=int, default=30, help="Keys sent in echo mode (default: 30)")
    parser.add_argument("--soak-tabs", type=int, default=20, help="Tabs for soak mode (default: 20)")
    parser.add_argument("--soak-seconds", type=float, default=30.0, help="Duration for soak mode in seconds (default: 30)")
    parser.add_argument("--save", help="Save baseline under .artifacts/bench/interactive-<name>.json")
    parser.add_argument("--base", help="Compare against saved baseline name")
    args = parser.parse_args()

    exe = find_exe(args.exe)
    modes = (
        ["tabswitch", "resize", "echo", "soak"]
        if args.mode == "all"
        else [m.strip() for m in args.mode.split(",") if m.strip()]
    )
    for m in modes:
        if m not in ("tabswitch", "resize", "echo", "soak"):
            raise SystemExit(f"unknown mode: {m}")

    base_data = None
    if args.base:
        base_path = BENCH_DIR / f"interactive-{args.base}.json"
        if not base_path.is_file():
            raise SystemExit(f"baseline not found: {base_path}")
        base_data = json.loads(base_path.read_text(encoding="utf-8"))

    results = {"exe": str(exe), "exe_sha256": sha256_file(exe), "modes": {}}
    for mode in modes:
        if mode == "tabswitch":
            m = run_tabswitch(exe, args.tabs, args.switches, args.switch_pace_ms)
        elif mode == "resize":
            m = run_resize(exe, args.resize_tabs, args.resize_steps, args.resize_pace_ms)
        elif mode == "echo":
            m = run_echo(exe, args.bg_tabs, args.keys)
        elif mode == "soak":
            m = run_soak(exe, args.soak_tabs, args.soak_seconds)
        else:
            continue
        results["modes"][mode] = m
        base_mode = base_data["modes"].get(mode) if base_data else None
        print_mode(mode, m, base_mode)

    if args.save:
        BENCH_DIR.mkdir(parents=True, exist_ok=True)
        out = BENCH_DIR / f"interactive-{args.save}.json"
        out.write_text(json.dumps(results, indent=2), encoding="utf-8")
        print(f"\nSaved baseline to {out}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
