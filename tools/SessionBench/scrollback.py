"""Measure the WinUI process while 100 loopback sessions continuously scroll."""

import ctypes as ct
import ctypes.wintypes as wt
import json
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'screenshot-rig'))
import rig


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


def run(directory, server, clients):
    server.bind(('127.0.0.1', 0))
    server.listen(128)
    sessions = [dict(name=f'test{i}', id=str(uuid.uuid4()), kind='telnet',
                     host='127.0.0.1', port=server.getsockname()[1]) for i in range(100)]
    (directory / 'sessions.json').write_text(json.dumps(dict(sessions=sessions)))
    (directory / 'settings.json').write_text('{}')
    rig.layout(str(directory), [[s['name'] for s in sessions]], dict(groupIndex=0))
    proc = subprocess.Popen([rig.EXE, '--background', '--data-dir', str(directory)],
                            creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        deadline = time.monotonic() + 40
        for _ in sessions:
            server.settimeout(max(.1, deadline - time.monotonic()))
            client, _ = server.accept()
            clients.append(client)
            client.settimeout(2)
            client.sendall(b'admin@mx# commit confirmed 5\r\nadmin@mx# ')
        time.sleep(4)
        print('100 connected. Seconds, process CPU cores, private MiB, working set MiB')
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
        for tick in range(240):
            for client in clients:
                client.sendall(block)
            time.sleep(max(0, begin[0] + (tick + 1) * .05 - time.perf_counter()))
            if tick % 20 == 19:
                report()
        print('Mean output CPU cores', round((last[1]-begin[1])/(last[0]-begin[0]), 3))
        for client in clients:
            client.sendall(b'end of sample\r\nadmin@mx# ')
        for _ in range(5):
            time.sleep(1)
            report()
    finally:
        proc.kill()
        proc.wait(timeout=10)


with tempfile.TemporaryDirectory() as scratch, socket.socket() as listener:
    clients = []
    try:
        run(Path(scratch), listener, clients)
    finally:
        for client in clients:
            client.close()
