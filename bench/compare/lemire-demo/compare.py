"""D. Lemire's compressed NDJSON demo against SimdJson, on the demo's own files (make_data, 5,000,000 records).

  python3 compare.py [configuration...]

LEMIRE_DEMO is the demo's checkout, built with its DOM target (make-dom.py); the data is in $SIMDJSON_DATA_DIR/lemire-demo
(default artifacts/data), written there by the demo's make_data (data.ndjson.gz, .zst, .lz4, and data.ndjson unpacked from the
.gz). SimdJson runs from its Release build, and with Native AOT from SIMDJSON_AOT (dotnet publish, see performance.md).

The demo runs 5 times per configuration, each a new process (median, as its bench.sh). Its DOM build parses every
document whole, as SimdJson does; its On-Demand build (the original) reads the three fields of the query and skips the
rest. SimdJson runs in 3 processes of 6 runs each, with the JIT and with Native AOT: the first run of a process
includes the JIT's work; warm is, per process, the best of the 5 runs after the first; both are medians over the 3.
"""
import glob
import os
import re
import statistics
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, '../../..'))
DATA_DIR = os.environ.get('SIMDJSON_DATA_DIR', os.path.join(REPO, 'artifacts', 'data'))
DATA = os.path.join(DATA_DIR, 'lemire-demo')
DEMO = os.path.join(os.environ['LEMIRE_DEMO'], 'build/gz_stream_demo')
DEMO_DOM = DEMO + '_dom'
JIT = ['dotnet', os.path.join(REPO, 'bench/Evariops.Formats.SimdJson.CompressedNdjson/bin/Release/net11.0/Evariops.Formats.SimdJson.CompressedNdjson.dll'), 'run']
AOT = [os.environ['SIMDJSON_AOT'], 'run']
OUT = os.environ.get('OUT', os.path.join(DATA, 'results'))
EXPECTED = 'count=5000000 active=3332024 admin_score_sum=-2273353'

CONFIGS = [
    ('gzip-1', ['data.ndjson.gz']),
    ('gzip-1+4', ['--threads', '4', 'data.ndjson.gz']),
    ('zstd-1', ['--threads', '1', 'data.ndjson.zst']),
    ('zstd-16', ['--threads', '16', 'data.ndjson.zst']),
    ('zstd-32', ['--threads', '32', 'data.ndjson.zst']),
    ('lz4-1', ['--threads', '1', 'data.ndjson.lz4']),
    ('lz4-16', ['--threads', '16', 'data.ndjson.lz4']),
    ('lz4-32', ['--threads', '32', 'data.ndjson.lz4']),
    ('raw-1', ['--raw', '--threads', '1', 'data.ndjson']),
    ('raw-16', ['--raw', '--threads', '16', 'data.ndjson']),
    ('raw-32', ['--raw', '--threads', '32', 'data.ndjson']),
    ('deco-gzip-1', ['--decompress-only', 'data.ndjson.gz']),
    ('deco-zstd-1', ['--decompress-only', '--threads', '1', 'data.ndjson.zst']),
    ('deco-lz4-1', ['--decompress-only', '--threads', '1', 'data.ndjson.lz4']),
]


def busy(window):
    def sample():
        with open('/proc/stat') as f:
            v = [int(x) for x in f.readline().split()[1:]]
        return sum(v), v[3] + v[4]
    t0, i0 = sample()
    time.sleep(window)
    t1, i1 = sample()
    return 1 - (i1 - i0) / max(t1 - t0, 1)


def wait_quiet(threshold=0.04, window=3.0):
    waited = 0.0
    while not (busy(window) < threshold and busy(window) < threshold):
        waited += 2 * window
    if waited:
        print(f'  (waited {waited:.0f} s for a quiet machine)', flush=True)


def run(name, command):
    os.makedirs(OUT, exist_ok=True)
    while True:
        wait_quiet()
        p = subprocess.run(command, cwd=DATA, capture_output=True, text=True)
        if p.returncode != 0:
            raise SystemExit(f'{name}: exit code {p.returncode}\n{p.stderr[-2000:]}')
        if busy(1.0) < 0.06:
            break
        print(f'  {name}: the machine was busy after the run, again', flush=True)
    with open(os.path.join(OUT, name + '.txt'), 'w') as f:
        f.write(p.stdout + p.stderr)
    if '--decompress-only' not in command and EXPECTED not in p.stdout:
        raise SystemExit(f'{name}: wrong result\n{p.stdout[-500:]}')
    return [float(m) for m in re.findall(r'\((\d+) MB/s\)', p.stdout)]


def main():
    only = set(sys.argv[1:])
    lines = []
    for name, args in CONFIGS:
        if only and name not in only:
            continue
        deco = '--decompress-only' in args
        row = {}
        row['demo'] = statistics.median(run(f'{name}.demo.{i}', [DEMO] + args)[0] for i in range(5))
        if not deco:
            row['demo-dom'] = statistics.median(run(f'{name}.demo-dom.{i}', [DEMO_DOM] + args)[0] for i in range(5))
        for label, exe in (('jit', JIT), ('aot', AOT)):
            runs = [run(f'{name}.{label}.{i}', exe + ['--repeat', '6'] + args) for i in range(3)]
            row[f'{label}-first'] = statistics.median(r[0] for r in runs)
            row[f'{label}-warm'] = statistics.median(max(r[1:]) for r in runs)
        if name in ('gzip-1', 'deco-gzip-1'):
            runs = [run(f'{name}.jit-zlibng.{i}', JIT + ['--repeat', '6', '--zlib-ng'] + args) for i in range(3)]
            row['jit-zlibng-first'] = statistics.median(r[0] for r in runs)
            row['jit-zlibng-warm'] = statistics.median(max(r[1:]) for r in runs)
        line = f'{name}\t' + '\t'.join(f'{k}={v:.0f}' for k, v in row.items())
        print(line, flush=True)
        lines.append(line)
    with open(os.path.join(OUT, 'summary.tsv'), 'a') as f:
        f.write('\n'.join(lines) + '\n')


if __name__ == '__main__':
    main()
