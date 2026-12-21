"""Measure resesh startup latency (exec -> main -> stores -> window -> layout -> first_frame -> interactive).

Launches the app N times in --background mode with an isolated --data-dir,
RESESH_LAUNCH_STATS=<file>, and RESESH_EXIT_AFTER_FIRST_FRAME=1, so the user's
window focus and real profile are never touched.

Examples:
    python tools/terminal-bench/app/launchbench.py
    python tools/terminal-bench/app/launchbench.py --mode empty,tree,reopen --runs 10 --save base
    python tools/terminal-bench/app/launchbench.py --base base --target-ms 1500
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import threading
import time
import uuid

REPO = Path(__file__).resolve().parents[3]
BENCH_DIR = REPO / ".artifacts" / "bench"
DEFAULT_EXES = [
    REPO / r"src\App\bin\x64\Release\net10.0-windows10.0.19041.0\Resesh.App.exe",
    REPO / r"src\App\bin\x64\Debug\net10.0-windows10.0.19041.0\Resesh.App.exe",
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
    s = sorted(values)
    idx = (len(s) - 1) * q
    lo = int(idx)
    hi = min(lo + 1, len(s) - 1)
    return s[lo] + (s[hi] - s[lo]) * (idx - lo)


def write_tree_profile(data_dir: Path, count: int = 80) -> list[dict]:
    folders = ["Sydney DC/Core", "Sydney DC/Edge", "Melbourne DC/Core", "Melbourne DC/Fabric", "Lab/Validation"]
    sessions = []
    for i in range(count):
        sessions.append({
            "id": str(uuid.uuid5(uuid.NAMESPACE_DNS, f"resesh-launch-tree-{i}")),
            "name": f"node-{i:03d}",
            "folderPath": folders[i % len(folders)],
            "kind": "ssh",
            "host": f"node-{i:03d}.mgmt.example",
            "port": 22,
        })
    (data_dir / "sessions.json").write_text(json.dumps({"sessions": sessions}), encoding="utf-8")
    (data_dir / "settings.json").write_text("{}", encoding="utf-8")
    return sessions


class LoopbackTelnetServer:
    def __init__(self):
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.sock.bind(("127.0.0.1", 0))
        self.sock.listen(128)
        self.sock.settimeout(0.2)
        self.port = self.sock.getsockname()[1]
        self._stop = threading.Event()
        self._clients: list[socket.socket] = []
        self._thread = threading.Thread(target=self._serve, daemon=True)
        self._thread.start()

    def _serve(self):
        while not self._stop.is_set():
            try:
                client, _ = self.sock.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            self._clients.append(client)
            try:
                client.sendall(b"admin@mx# ")
            except OSError:
                pass

    def close(self):
        self._stop.set()
        try:
            self.sock.close()
        except OSError:
            pass
        for c in self._clients:
            try:
                c.close()
            except OSError:
                pass


def write_reopen_profile(data_dir: Path, port: int, tabs: int) -> None:
    sessions = [
        {
            "id": str(uuid.uuid5(uuid.NAMESPACE_DNS, f"resesh-launch-reopen-{i}")),
            "name": f"tab-{i:02d}",
            "kind": "telnet",
            "host": "127.0.0.1",
            "port": port,
        }
        for i in range(tabs)
    ]
    (data_dir / "sessions.json").write_text(json.dumps({"sessions": sessions}), encoding="utf-8")
    (data_dir / "settings.json").write_text(json.dumps({"reopenLastLayoutAtStartup": True}), encoding="utf-8")
    layout = {
        "workspaces": [],
        "lastLayout": {
            "groups": [{"tabs": [{"sessionId": s["id"]} for s in sessions], "activeTabIndex": 0}],
            "layout": {"groupIndex": 0},
        },
    }
    (data_dir / "workspaces.json").write_text(json.dumps(layout), encoding="utf-8")


def run_once(exe: Path, data_dir: Path, stats_file: Path, timeout: float) -> dict[str, float]:
    if stats_file.exists():
        stats_file.unlink()
    env = os.environ.copy()
    env["RESESH_LAUNCH_STATS"] = str(stats_file)
    env["RESESH_EXIT_AFTER_FIRST_FRAME"] = "1"
    env.pop("RESESH_FRAME_STATS", None)

    start_epoch_ms = time.time() * 1000.0
    t0 = time.perf_counter()
    proc = subprocess.Popen(
        [str(exe), "--background", "--data-dir", str(data_dir)],
        env=env,
        creationflags=subprocess.CREATE_NO_WINDOW,
    )
    try:
        rc = proc.wait(timeout=timeout)
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.wait(timeout=5)
        raise RuntimeError(f"launch timed out after {timeout:.0f}s")
    process_ms = (time.perf_counter() - t0) * 1000.0
    if rc != 0:
        raise RuntimeError(f"launch exited with code {rc}")
    if not stats_file.is_file():
        raise RuntimeError(f"launch stats file not written: {stats_file}")

    raw = json.loads(stats_file.read_text(encoding="utf-8"))
    main_epoch_ms = float(raw.pop("main_epoch_ms"))
    exec_to_main = max(0.0, main_epoch_ms - start_epoch_ms)
    out = {"exec->main": round(exec_to_main, 2)}
    for k, v in raw.items():
        out[k] = float(v)
    if "interactive" in out:
        out["exec->interactive"] = round(exec_to_main + out["interactive"], 2)
    out["process"] = round(process_ms, 2)
    return out


def summarize_mode(samples: list[dict[str, float]]) -> dict[str, dict[str, float]]:
    keys = list(samples[0].keys())
    summary = {}
    for k in keys:
        vals = [s[k] for s in samples if k in s]
        summary[k] = {
            "p50": round(quantile(vals, 0.50), 1),
            "p95": round(quantile(vals, 0.95), 1),
            "max": round(max(vals), 1),
        }
    return summary


def print_summary(mode: str, runs: int, summary: dict[str, dict[str, float]], base: dict | None) -> None:
    print(f"\n### {mode} ({runs} runs, ms)")
    if base:
        print("| mark | base p50 | p50 | delta | base p95 | p95 | max |")
        print("|---|---:|---:|---:|---:|---:|---:|")
        for k, v in summary.items():
            b = base.get(k)
            if b and b["p50"] > 0:
                delta = f"{(v['p50'] - b['p50']) / b['p50'] * 100:+.1f}%"
                print(f"| {k} | {b['p50']:.1f} | {v['p50']:.1f} | {delta} | {b['p95']:.1f} | {v['p95']:.1f} | {v['max']:.1f} |")
            else:
                print(f"| {k} | - | {v['p50']:.1f} | - | - | {v['p95']:.1f} | {v['max']:.1f} |")
    else:
        print("| mark | p50 | p95 | max |")
        print("|---|---:|---:|---:|")
        for k, v in summary.items():
            print(f"| {k} | {v['p50']:.1f} | {v['p95']:.1f} | {v['max']:.1f} |")


def main() -> int:
    parser = argparse.ArgumentParser(description="Benchmark resesh launch-to-interactive latency.")
    parser.add_argument("--exe", help="Path to Resesh.App.exe")
    parser.add_argument("--mode", default="all", help="Comma-separated: empty,tree,reopen or all (default: all)")
    parser.add_argument("--runs", type=int, default=10, help="Measured runs per mode (default: 10)")
    parser.add_argument("--warmup", type=int, default=1, help="Discarded warm-up runs per mode (default: 1)")
    parser.add_argument("--tabs", type=int, default=20, help="Tab count for reopen mode (default: 20)")
    parser.add_argument("--timeout", type=float, default=30.0, help="Per-launch timeout in seconds")
    parser.add_argument("--save", help="Save JSON baseline under .artifacts/bench/launch-<name>.json")
    parser.add_argument("--base", help="Compare against saved baseline name")
    parser.add_argument("--target-ms", type=float, help="Fail (exit 1) if p95 interactive exceeds this ms")
    args = parser.parse_args()

    exe = find_exe(args.exe)
    modes = ["empty", "tree", "reopen"] if args.mode == "all" else [m.strip() for m in args.mode.split(",") if m.strip()]
    for m in modes:
        if m not in ("empty", "tree", "reopen"):
            raise SystemExit(f"unknown mode: {m}")

    base_data = None
    if args.base:
        base_path = BENCH_DIR / f"launch-{args.base}.json"
        if not base_path.is_file():
            raise SystemExit(f"baseline not found: {base_path}")
        base_data = json.loads(base_path.read_text(encoding="utf-8"))

    results = {
        "exe": str(exe),
        "exe_sha256": sha256_file(exe),
        "runs": args.runs,
        "tabs": args.tabs,
        "modes": {},
    }
    missed_target = False

    for mode in modes:
        with tempfile.TemporaryDirectory(prefix=f"resesh-launch-{mode}-") as scratch:
            root = Path(scratch)
            data_dir = root / "data"
            data_dir.mkdir()
            stats_file = root / "launch.json"
            server = None
            try:
                if mode == "empty":
                    (data_dir / "settings.json").write_text("{}", encoding="utf-8")
                elif mode == "tree":
                    write_tree_profile(data_dir)
                elif mode == "reopen":
                    server = LoopbackTelnetServer()
                    write_reopen_profile(data_dir, server.port, args.tabs)

                samples = []
                for i in range(args.warmup + args.runs):
                    sample = run_once(exe, data_dir, stats_file, args.timeout)
                    if i >= args.warmup:
                        samples.append(sample)
                summary = summarize_mode(samples)
                results["modes"][mode] = summary
                base_mode = base_data["modes"].get(mode) if base_data else None
                print_summary(mode, args.runs, summary, base_mode)
                if args.target_ms is not None and summary["interactive"]["p95"] > args.target_ms:
                    missed_target = True
                    print(f"TARGET MISSED ({mode}): p95 interactive {summary['interactive']['p95']:.1f} ms > {args.target_ms:.1f} ms")
            finally:
                if server is not None:
                    server.close()

    if args.save:
        BENCH_DIR.mkdir(parents=True, exist_ok=True)
        out_path = BENCH_DIR / f"launch-{args.save}.json"
        out_path.write_text(json.dumps(results, indent=2), encoding="utf-8")
        print(f"\nSaved baseline to {out_path}")

    return 1 if missed_target else 0


if __name__ == "__main__":
    sys.exit(main())
