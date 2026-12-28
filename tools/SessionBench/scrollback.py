"""Measure the WinUI process while 100 loopback sessions continuously scroll."""

import argparse
import ctypes as ct
import ctypes.wintypes as wt
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time
import uuid

TOOLS_DIR = Path(__file__).resolve().parents[1]
REPO = TOOLS_DIR.parent
BENCH_DIR = REPO / '.artifacts' / 'bench'
sys.path.insert(0, str(TOOLS_DIR / 'screenshot-rig'))
sys.path.insert(0, str(TOOLS_DIR / 'terminal-bench'))
import rig
import framestats


# PROCESS_MEMORY_COUNTERS_EX, including PrivateUsage on both 32- and 64-bit Python.
class Memory(ct.Structure):
    _fields_ = [('cb', wt.DWORD), ('faults', wt.DWORD)] + [
        (name, ct.c_size_t) for name in (
            'peakWorkingSet', 'workingSet', 'peakPagedPool', 'pagedPool',
            'peakNonpagedPool', 'nonpagedPool', 'pagefile', 'peakPagefile', 'private')]


def sample(proc):
    memory = Memory()
    memory.cb = ct.sizeof(memory)
    times = [ct.c_uint64() for _ in range(4)]
    handle = wt.HANDLE(int(proc._handle))
    if not ct.windll.psapi.GetProcessMemoryInfo(handle, ct.byref(memory), memory.cb):
        raise ct.WinError()
    if not ct.windll.kernel32.GetProcessTimes(handle, *map(ct.byref, times)):
        raise ct.WinError()
    return (time.perf_counter(), (times[2].value + times[3].value) / 1e7,
            memory.private / 1048576, memory.workingSet / 1048576)


def run(directory, server, clients, exe, tabs, seconds, collect_frame_stats):
    server.bind(('127.0.0.1', 0))
    server.listen(128)
    sessions = [dict(name=f'test{i}', id=str(uuid.uuid4()), kind='telnet',
                     host='127.0.0.1', port=server.getsockname()[1]) for i in range(tabs)]
    (directory / 'sessions.json').write_text(json.dumps(dict(sessions=sessions)))
    (directory / 'settings.json').write_text('{}')
    rig.layout(str(directory), [[s['name'] for s in sessions]], dict(groupIndex=0))

    env = os.environ.copy()
    frame_dir = directory / 'frame-stats'
    if collect_frame_stats:
        frame_dir.mkdir()
        env['RESESH_FRAME_STATS'] = str(frame_dir)
    else:
        env.pop('RESESH_FRAME_STATS', None)

    proc = subprocess.Popen([exe, '--background', '--data-dir', str(directory)],
                            env=env, creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        deadline = time.monotonic() + 40
        for _ in sessions:
            server.settimeout(max(.1, deadline - time.monotonic()))
            client, _ = server.accept()
            clients.append(client)
            client.settimeout(2)
            client.sendall(b'admin@mx# commit confirmed 5\r\nadmin@mx# ')
        time.sleep(4)
        print(f'{tabs} connected. Seconds, process CPU cores, private MiB, working set MiB')
        start = last = sample(proc)

        def report():
            nonlocal last
            now = sample(proc)
            print(f'{now[0]-start[0]:.2f} {(now[1]-last[1])/(now[0]-last[0]):.3f} {now[2]:.1f} {now[3]:.1f}', flush=True)
            last = now

        time.sleep(3)
        report()
        begin = last
        # 32 lines every 50 ms, without a pause long enough for idle-only compression.
        block = b'2026-12-14 08:00:00 INFO interface ethernet1 link up 10000 Mbps\r\n' * 32
        ticks = int(seconds * 20)
        for tick in range(ticks):
            for client in clients:
                client.sendall(block)
            time.sleep(max(0, begin[0] + (tick + 1) * .05 - time.perf_counter()))
            if tick % 20 == 19:
                report()
        end_output = sample(proc)
        elapsed = max(end_output[0] - begin[0], 1e-9)
        mean_cpu = round((end_output[1] - begin[1]) / elapsed, 3)
        print('Mean output CPU cores', mean_cpu)
        for client in clients:
            client.sendall(b'end of sample\r\nadmin@mx# ')
        for _ in range(5):
            time.sleep(1)
            report()
        idle_end = last
    finally:
        proc.kill()
        proc.wait(timeout=10)

    metrics = {
        'tabs': tabs,
        'seconds': seconds,
        'working_set_end_mib': round(end_output[3], 1),
        'working_set_growth_mib': round(end_output[3] - begin[3], 1),
        'private_end_mib': round(end_output[2], 1),
        'mean_cpu_cores': mean_cpu,
        'working_set_idle_mib': round(idle_end[3], 1),
    }
    if collect_frame_stats:
        fs = framestats.summarize(str(frame_dir), keep_all=False) or framestats.summarize(str(frame_dir), keep_all=True)
        if fs:
            for k in ('fps', 'cpu p50', 'cpu p99', 'gpu p50', 'ui lag p50', 'ui lag p99', 'ui lag max', 'gaps>50ms', 'gc ms/s'):
                v = fs.get(k)
                if isinstance(v, (int, float)) and v == v:
                    metrics[k] = round(v, 2)
            print('\nFrame & UI lag summary:')
            for k in ('fps', 'cpu p50', 'cpu p99', 'gpu p50', 'ui lag p50', 'ui lag p99', 'ui lag max', 'gaps>50ms', 'gc ms/s'):
                if k in metrics:
                    print(f'  {k:12s} {metrics[k]}')
    return metrics


def print_diff(base, current):
    print('\n| metric | base | current | delta |')
    print('|---|---:|---:|---:|')
    for k, v in current.items():
        if k in ('tabs', 'seconds') or not isinstance(v, (int, float)):
            continue
        b = base.get(k)
        if isinstance(b, (int, float)) and b != 0:
            delta = f'{(v - b) / b * 100:+.1f}%'
            print(f'| {k} | {b} | {v} | {delta} |')
        else:
            print(f'| {k} | - | {v} | - |')


def main():
    parser = argparse.ArgumentParser(description='Measure WinUI memory, CPU, FPS and UI lag under multi-tab scrollback flood.')
    parser.add_argument('--exe', default=rig.EXE, help='Path to Resesh.App.exe')
    parser.add_argument('--tabs', type=int, default=100, help='Connected loopback Telnet tabs (default: 100)')
    parser.add_argument('--seconds', type=float, default=12.0, help='Flood duration in seconds (default: 12)')
    parser.add_argument('--no-frame-stats', action='store_true', help='Disable RESESH_FRAME_STATS collection')
    parser.add_argument('--json', dest='json_path', help='Write metrics JSON to path')
    parser.add_argument('--save', help='Save baseline under .artifacts/bench/scrollback-<name>.json')
    parser.add_argument('--base', help='Compare against saved baseline name')
    args = parser.parse_args()

    base = None
    if args.base:
        base_path = BENCH_DIR / f'scrollback-{args.base}.json'
        if not base_path.is_file():
            raise SystemExit(f'baseline not found: {base_path}')
        base = json.loads(base_path.read_text(encoding='utf-8'))

    with tempfile.TemporaryDirectory() as scratch, socket.socket() as listener:
        clients = []
        try:
            metrics = run(Path(scratch), listener, clients, args.exe, args.tabs, args.seconds, not args.no_frame_stats)
        finally:
            for client in clients:
                client.close()

    if base:
        print_diff(base, metrics)
    if args.json_path:
        Path(args.json_path).write_text(json.dumps(metrics, indent=2), encoding='utf-8')
    if args.save:
        BENCH_DIR.mkdir(parents=True, exist_ok=True)
        out = BENCH_DIR / f'scrollback-{args.save}.json'
        out.write_text(json.dumps(metrics, indent=2), encoding='utf-8')
        print(f'\nSaved baseline to {out}')


if __name__ == '__main__':
    main()
