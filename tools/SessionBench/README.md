# Session and history benchmark

Build the x64 app once to populate .artifacts/ghostty-vt/x64. From the repository root run

```powershell
dotnet run -c Release --project tools/SessionBench
```

The first pass connects 100 real Telnet backends to an ephemeral loopback listener. Each
receives 16,384 identical log lines through its own native 120 × 36 terminal with 10,000
scrollback lines and a confirmed-commit watcher. Throughput covers the send through the
last parsed byte. Private memory includes both ends of the connections. The harness has
no WinUI surfaces, GPU rendering, SSH encryption or idle scrollback compression.

The second pass appends 20,000 individual synthetic commands to a disposable history store.
Each search uses the production 500-result limit. The harness warms the query once and
reports median and nearest-rank p95 for 21 further searches. The host filter scans rows,
as does the two-character term. The four-character term uses the full-text index.

## 2026-12-14 Windows x64 sample

A local .NET 10 Release run measured 119.6 MiB/s for 101.6 MiB of input. Private memory
was 11.6 MiB at baseline, 183.4 MiB connected and 1,093 MiB after filling scrollback.
Writing history took 7.21 seconds and used 17.7 MiB. These are single-machine observations.

| Query | Matches | Median | p95 |
| --- | ---: | ---: | ---: |
| down | 199 | 0.70 ms | 0.87 ms |
| up | 19,801 | 8.47 ms | 11.74 ms |
| host:edge-12 | 200 | 11.63 ms | 18.20 ms |

## Sustained scrollback in WinUI

After building the x64 Debug app, run `python tools/SessionBench/scrollback.py`
from the repository root with Python 3 and Pillow. The script opens a background
window with a temporary profile. It connects 100 tabs to a loopback Telnet listener
and sends each tab 32 log lines every 50 ms for 12 seconds (47.6 MiB in total).
The samples cover the app process alone. The last five seconds show idle recovery.

### Windows x64, 14 December 2026

Medians of three runs per native shim on the same machine. The first comparison
used the original and updated builds. Two further comparisons held the managed
build constant and swapped only the shim. Each tab kept the 10,000-line limit.

| App measurement | Idle-only compression | Sustained compression |
| --- | ---: | ---: |
| Working set at the end of output | 1,009 MiB | 504 MiB |
| Working set growth during output | 571 MiB | 110 MiB |
| Private committed memory at the end of output | 981 MiB | 981 MiB |
| Mean CPU cores during output | 0.50 | 0.78 |
| Working set after five idle seconds | 507 MiB | 480 MiB |

Compression now runs during the stream, spending CPU to keep physical RAM use
down. The library discards the physical pages on Windows while retaining their
commit charge. Absolute working sets vary with window size, rendering and machine
load. Compare growth relative to the first sample as well as the final size.
