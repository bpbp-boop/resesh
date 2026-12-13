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
