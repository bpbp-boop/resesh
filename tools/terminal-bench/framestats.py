# Summarizes RESESH_FRAME_STATS output: one row per run folder (frames-<pid>.csv + gpu-<pid>.csv).
#   python framestats.py <run dir> [<run dir> ...] [--all]
# Only frames while output was arriving count (first to last frame that parsed bytes, per
# surface), unless --all. Times are microseconds; "cpu" is the UI thread's time for the whole
# frame (read the grid, prepare, record, EndDraw, copy, Present); "gpu" is timestamp-query time
# from just before Direct2D's work to just after the canvas copy.
import argparse
import csv
import glob
import json
import math
import os
from pathlib import Path
import sys

BENCH_DIR = Path(__file__).resolve().parents[2] / '.artifacts' / 'bench'
DIFF_KEYS = ('fps', 'cpu p50', 'cpu p99', 'gpu p50', 'ui lag p99', 'ui lag max', 'input p50', 'input p95', 'gaps>50ms', 'gc ms/s', 'out MB/s')


def pct(values, p):
    if not values:
        return float('nan')
    values = sorted(values)
    k = (len(values) - 1) * p / 100
    lo = int(k)
    hi = min(lo + 1, len(values) - 1)
    return values[lo] + (values[hi] - values[lo]) * (k - lo)


def load(run, keep_all):
    frames, gpu = [], {}
    for path in glob.glob(os.path.join(run, 'frames-*.csv')):
        with open(path, newline='') as f:
            rows = [r for r in csv.DictReader(f) if r.get('total_us')]
        for r in rows:
            for k, v in r.items():
                r[k] = float(v)
            r['pid'] = path
        by_surface = {}
        for r in rows:
            by_surface.setdefault(r['surface'], []).append(r)
        for surface_rows in by_surface.values():
            active = [i for i, r in enumerate(surface_rows) if r['parsed_bytes'] > 0]
            if keep_all or not active:
                frames += surface_rows if keep_all else []
            else:
                frames += surface_rows[active[0]:active[-1] + 1]
        gpu_path = path.replace('frames-', 'gpu-')
        if os.path.exists(gpu_path):
            with open(gpu_path, newline='') as f:
                for r in csv.DictReader(f):
                    gpu[(path, float(r['surface']), float(r['frame']))] = float(r['gpu_us'])
    for r in frames:
        r['gpu_us'] = gpu.get((r['pid'], r['surface'], r['frame']))
    return frames


def load_ui(run, frames):
    # UI-thread lag samples while the frames above were drawn.
    if not frames:
        return []
    lo, hi = min(r['t_ms'] for r in frames), max(r['t_ms'] for r in frames)
    samples = []
    for path in glob.glob(os.path.join(run, 'ui-*.csv')):
        with open(path, newline='') as f:
            samples += [(float(r['t_ms']), float(r['lag_us'])) for r in csv.DictReader(f) if r.get('lag_us')]
    # Callbacks queued behind one stall all run at the same moment; a stall that began before
    # the window (connecting, start-up) is not part of it, whichever samples it delayed.
    kept, group, group_done = [], [], None
    for t, lag in sorted(samples, key=lambda s: s[0] + s[1] / 1000) + [(float('inf'), 0)]:
        done = t + lag / 1000
        if group and done - group_done > 2:  # a new moment: settle the previous group
            started = min(s[0] for s in group)
            kept += [l for s, l in group if lo <= s <= hi and started >= lo]
            group = []
        group.append((t, lag))
        group_done = done
    return kept


def load_input(run):
    samples = []
    for path in glob.glob(os.path.join(run, 'input-*.csv')):
        with open(path, newline='') as f:
            samples += [float(r['latency_us']) for r in csv.DictReader(f) if r.get('latency_us')]
    return samples


def summarize(run, keep_all):
    frames = load(run, keep_all)
    if not frames:
        return None
    ui = load_ui(run, frames)
    inp = load_input(run)
    col = lambda k: [r[k] for r in frames]
    gpu = [r['gpu_us'] for r in frames if r['gpu_us'] is not None]
    span_ms = (max(col('t_ms')) - min(col('t_ms'))) or 1
    intervals = [r['interval_ms'] for r in frames if r['interval_ms'] > 0]
    parse_us = sum(col('parse_us'))
    first = frames[0]
    return {
        'run': os.path.basename(os.path.normpath(run)),
        'grid': f"{int(first['cols'])}x{int(first['rows'])}",
        'buffer': f"{int(first['buf_w'])}x{int(first['buf_h'])}",
        'frames': len(frames),
        'fps': len(frames) / span_ms * 1000,
        'rows/frame': sum(col('rows_drawn')) / len(frames),
        'cpu p50': pct(col('total_us'), 50),
        'cpu p95': pct(col('total_us'), 95),
        'cpu p99': pct(col('total_us'), 99),
        'cpu max': max(col('total_us')),
        'read p50': pct(col('read_us'), 50),
        'prep p50': pct(col('prep_us'), 50),
        'record p50': pct(col('record_us'), 50),
        'record p95': pct(col('record_us'), 95),
        'enddraw p50': pct(col('enddraw_us'), 50),
        'copy p50': pct(col('copy_us'), 50),
        'present p50': pct(col('present_us'), 50),
        'present p95': pct(col('present_us'), 95),
        'gpu p50': pct(gpu, 50),
        'gpu p95': pct(gpu, 95),
        'gaps>2x': sum(1 for i in intervals if i > 2 * pct(intervals, 50)),
        'ui lag p50': pct(ui, 50),
        'ui lag p99': pct(ui, 99),
        'ui lag max': max(ui) if ui else float('nan'),
        'input p50': pct(inp, 50),
        'input p95': pct(inp, 95),
        'input max': max(inp) if inp else float('nan'),
        'gaps>50ms': sum(1 for i in intervals if i > 50),
        'annot max': max(col('annotations_us')) if 'annotations_us' in first else float('nan'),
        'annot ms/s': sum(col('annotations_us')) / span_ms if 'annotations_us' in first else float('nan'),
        'keyframe max': max(col('keyframe_us')) if 'keyframe_us' in first else float('nan'),
        'read max': max(col('read_us')),
        'gc ms/s': sum(col('gc_pause_us')) / span_ms if 'gc_pause_us' in first else float('nan'),
        'gc2': sum(col('gc2')) if 'gc2' in first else float('nan'),
        'alloc KB/frame': sum(col('alloc_kb')) / len(frames) if 'alloc_kb' in first else float('nan'),
        'parse MB/s': sum(col('parsed_bytes')) / parse_us if parse_us else float('nan'),
        'out MB/s': sum(col('parsed_bytes')) / span_ms / 1000,
    }


def sanitize(row):
    return {k: (None if isinstance(v, float) and math.isnan(v) else round(v, 3) if isinstance(v, float) else v)
            for k, v in row.items()}


def print_diff(base_rows, current_rows):
    by_run = {r['run']: r for r in base_rows}
    print('\n### Delta vs baseline')
    print('| run | metric | base | current | delta |')
    print('|---|---|---:|---:|---:|')
    for cur in current_rows:
        b = by_run.get(cur['run'])
        if not b:
            continue
        for k in DIFF_KEYS:
            bv, cv = b.get(k), cur.get(k)
            if isinstance(bv, (int, float)) and isinstance(cv, (int, float)) and not math.isnan(cv):
                delta = f'{(cv - bv) / bv * 100:+.1f}%' if bv != 0 else '-'
                fmt = lambda x: f'{x:.0f}' if abs(x) >= 100 else f'{x:.1f}'
                print(f"| {cur['run']} | {k} | {fmt(bv)} | {fmt(cv)} | {delta} |")


def main():
    parser = argparse.ArgumentParser(description='Summarize RESESH_FRAME_STATS output.')
    parser.add_argument('runs', nargs='+', help='Run directories containing frames-*.csv')
    parser.add_argument('--all', dest='keep_all', action='store_true', help='Include idle frames outside output window')
    parser.add_argument('--json', dest='json_path', help='Write summary JSON to path')
    parser.add_argument('--save', help='Save baseline under .artifacts/bench/framestats-<name>.json')
    parser.add_argument('--base', help='Compare against saved baseline name')
    args = parser.parse_args()

    results = [s for s in (summarize(r, args.keep_all) for r in args.runs) if s]
    if not results:
        print('no frames found')
        return
    keys = list(results[0])
    print('| ' + ' | '.join(keys) + ' |')
    print('|' + '|'.join('---' if k in ('run', 'grid', 'buffer') else '---:' for k in keys) + '|')
    for s in results:
        cells = []
        for k in keys:
            v = s[k]
            cells.append(v if isinstance(v, str) else f'{v:.0f}' if abs(v) >= 100 or isinstance(v, int) else f'{v:.1f}')
        print('| ' + ' | '.join(cells) + ' |')

    clean = [sanitize(r) for r in results]
    if args.base:
        base_path = BENCH_DIR / f'framestats-{args.base}.json'
        if not base_path.is_file():
            raise SystemExit(f'baseline not found: {base_path}')
        print_diff(json.loads(base_path.read_text(encoding='utf-8')), clean)
    if args.json_path:
        Path(args.json_path).write_text(json.dumps(clean, indent=2), encoding='utf-8')
    if args.save:
        BENCH_DIR.mkdir(parents=True, exist_ok=True)
        out = BENCH_DIR / f'framestats-{args.save}.json'
        out.write_text(json.dumps(clean, indent=2), encoding='utf-8')
        print(f'\nSaved baseline to {out}')


if __name__ == '__main__':
    main()
