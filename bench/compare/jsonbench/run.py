"""Runs the exact JSONBench tasks on SimdJson, ClickHouse and DataFusion, and checks that their results agree.

  python3 run.py count   <sizes...>   decompress, split and validate every document; count the valid ones
  python3 run.py queries <sizes...>   JSONBench's five queries, from the .json.gz files of the clean sets

The sizes are numbers of files: 1, 10, 100 or 1000. Run setup.sh first.

Every run is a new process, timed from outside: the same wall time for every engine. The engines alternate within
each pass. Below 1,000 files, the files are read once into the page cache before the runs, so that no engine pays
for the disk; 1,000 files (134 GB) do not fit in memory, so every engine reads them from the disk. Before each run,
the script waits for the machine to be quiet, and runs again a run after which it was not.
"""
import os
import re
import statistics
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, '../../..'))
DATA_DIR = os.environ.get('SIMDJSON_DATA_DIR', os.path.join(REPO, 'artifacts', 'data'))
DATA = os.path.join(DATA_DIR, 'bluesky')
J = os.environ.get('JSONBENCH_WORK', os.path.join(DATA_DIR, 'jsonbench'))
SIMDJSON = os.path.join(REPO, 'bench/Evariops.Formats.SimdJson.JsonBench/bin/Release/net11.0/Evariops.Formats.SimdJson.JsonBench')
CLICKHOUSE = os.path.join(J, 'bin/clickhouse')
DATAFUSION = os.path.join(os.environ.get('CARGO_TARGET_DIR', os.path.join(HERE, 'datafusion/target')), 'release/jsonbench-files')
RUNS = int(os.environ.get('RUNS', '3'))
OUT = os.environ.get('OUT', os.path.join(J, 'results'))


def clickhouse(query):
    return [CLICKHOUSE, 'local', '--path', os.path.join(J, 'ch-local'), '--session_timezone', 'UTC', '--query', query]


def files_glob(directory, size):
    return f"{directory}/file_{{0001..{size:04d}}}.json.gz"


def count_commands(size):
    g = files_glob(DATA, size)
    nocache = 'SETTINGS use_cache_for_count_from_files = 0'
    return {
        ('simdjson', 'parse'): [SIMDJSON, str(size), '--dir', DATA],
        ('clickhouse', 'parse'): clickhouse(
            f"SELECT count() AS lines, countIf(isValidUTF8(line) AND JSONType(line) = 'Object') AS valid "
            f"FROM file('{g}', LineAsString) {nocache}"),
        ('serde_json', 'parse'): [DATAFUSION, 'validate', DATA, str(size)],
        ('simdjson', 'decompress'): [SIMDJSON, str(size), '--dir', DATA, '--no-parse'],
        ('clickhouse', 'decompress'): clickhouse(
            f"SELECT count() AS lines, sum(length(line)) AS bytes FROM file('{g}', LineAsString) {nocache}"),
        ('serde_json', 'decompress'): [DATAFUSION, 'validate', DATA, str(size), '--no-parse'],
    }


CH_SCHEMA = ("kind Nullable(String), did Nullable(String), time_us Nullable(Int64), "
             "commit Tuple(operation Nullable(String), collection Nullable(String))")


def query_commands(size, q):
    clean = os.path.join(J, 'sets', f'clean-{size}')
    ch_sql = open(os.path.join(HERE, 'clickhouse.sql')).read().splitlines()[q - 1]
    df_sql = open(os.path.join(HERE, 'datafusion.sql')).read().splitlines()[q - 1]
    view = (f"CREATE OR REPLACE VIEW bluesky AS SELECT * FROM file('{clean}/*.json.gz', JSONEachRow, '{CH_SCHEMA}') "
            f"SETTINGS input_format_skip_unknown_fields = 1, input_format_json_ignore_unknown_keys_in_named_tuple = 1; ")
    return {
        ('simdjson', f'q{q}'): ([SIMDJSON, str(size), '--dir', clean, '--query', str(q)], None),
        ('clickhouse', f'q{q}'): (clickhouse(view + ch_sql), None),
        ('datafusion', f'q{q}'): ([DATAFUSION, 'files-query', clean], df_sql),
    }


def warm(directory, size):
    if size >= 1000:
        return
    for i in range(1, size + 1):
        with open(os.path.join(directory, f'file_{i:04d}.json.gz'), 'rb') as f:
            while f.read(1 << 24):
                pass


def busy(window):
    """The share of the machine's CPU time spent outside idle over the next window seconds."""
    def sample():
        with open('/proc/stat') as f:
            v = [int(x) for x in f.readline().split()[1:]]
        return sum(v), v[3] + v[4]
    t0, i0 = sample()
    time.sleep(window)
    t1, i1 = sample()
    return 1 - (i1 - i0) / max(t1 - t0, 1)


def wait_quiet(threshold=0.04, window=3.0):
    """Waits until the machine is quiet: under threshold of CPU use over window seconds, twice in a row."""
    waited = 0.0
    while True:
        if busy(window) < threshold and busy(window) < threshold:
            if waited > 0:
                print(f'  (waited {waited:.0f} s for a quiet machine)', flush=True)
            return
        waited += 2 * window


def run(name, command, stdin=None):
    while True:
        wait_quiet()
        seconds, out = run_once(name, command, stdin)
        if busy(1.0) < 0.06:
            return seconds, out
        print(f'  {name}: the machine was busy after the run, again', flush=True)


def run_once(name, command, stdin=None):
    os.makedirs(OUT, exist_ok=True)
    path = os.path.join(OUT, name + '.txt')
    start = time.perf_counter()
    p = subprocess.run(command, input=stdin, capture_output=True, text=True)
    seconds = time.perf_counter() - start
    with open(path, 'w') as f:
        f.write(p.stdout)
        f.write('\n--- stderr\n')
        f.write(p.stderr)
    if p.returncode != 0:
        raise SystemExit(f'{name}: exit code {p.returncode}\n{p.stderr[-2000:]}')
    with open(os.path.join(OUT, 'times.tsv'), 'a') as f:
        f.write(f'{name}\t{seconds:.3f}\n')
    return seconds, p.stdout


def count_result(engine, out):
    if engine == 'simdjson':
        lines = int(re.search(r'^lines\s+([\d,]+)', out, re.M).group(1).replace(',', ''))
        valid = re.search(r'^valid documents\s+([\d,]+)', out, re.M)
        return lines, int(valid.group(1).replace(',', '')) if valid and 'no-parse' not in out else None
    if engine == 'clickhouse':
        a, b = out.split()[:2]
        return int(a), int(b)
    lines = int(re.search(r'^lines (\d+)', out, re.M).group(1))
    return lines, int(re.search(r'^valid (\d+)', out, re.M).group(1))


def rows(engine, out):
    if engine == 'simdjson':
        body = out[out.index('\nresult\n') + 8:].strip('\n').splitlines()
        cells = [r.split('\t') for r in body]
    elif engine == 'clickhouse':
        cells = [r.split('\t') for r in out.strip('\n').splitlines()]
    else:
        cells = [[c.strip() for c in r.strip().strip('|').split('|')]
                 for r in out.splitlines() if r.startswith('|')][1:]
    norm = []
    for r in cells:
        norm.append(tuple('NULL' if c in ('', '\\N', 'NULL') else c.replace('T', ' ') if re.match(r'\d{4}-\d\d-\d\dT', c) else c
                          for c in r))
    return norm


def main():
    task, sizes = sys.argv[1], [int(s) for s in sys.argv[2:]]
    summary = []
    for size in sizes:
        if task == 'count':
            warm(DATA, size)
            commands = count_commands(size)
            times, results = {}, {}
            for r in range(1, RUNS + 1):
                for (engine, variant), command in commands.items():
                    s, out = run(f'count-{size}-{engine}-{variant}-{r}', command)
                    times.setdefault((engine, variant), []).append(s)
                    if variant == 'parse':
                        results.setdefault(engine, set()).add(count_result(engine, out))
            print(f'size {size}: results {results}', flush=True)
            for key, ts in times.items():
                summary.append(f'count\t{size}\t{key[0]}\t{key[1]}\t{statistics.median(ts):.3f}\t' + ' '.join(f'{t:.3f}' for t in ts))
                print(summary[-1], flush=True)
        else:
            warm(os.path.join(J, 'sets', f'clean-{size}'), size)
            for q in range(1, 6):
                commands = query_commands(size, q)
                times, results = {}, {}
                for r in range(1, RUNS + 1):
                    for (engine, variant), (command, stdin) in commands.items():
                        s, out = run(f'queries-{size}-{engine}-{variant}-{r}', command, stdin)
                        times.setdefault(engine, []).append(s)
                        results.setdefault(engine, []).append(rows(engine, out))
                reference = results['simdjson'][0]
                agree = all(sorted(x) == sorted(reference) for v in results.values() for x in v)
                print(f'size {size} q{q}: results agree: {agree}', flush=True)
                if not agree:
                    for engine, v in results.items():
                        print(f'  {engine}: {v[0][:6]}', flush=True)
                for engine, ts in times.items():
                    summary.append(f'queries\t{size}\tq{q}\t{engine}\t{statistics.median(ts):.3f}\t' + ' '.join(f'{t:.3f}' for t in ts)
                                   + ('' if agree else '\tDISAGREE'))
                    print(summary[-1], flush=True)
    with open(os.path.join(OUT, 'summary.tsv'), 'a') as f:
        f.write('\n'.join(summary) + '\n')


if __name__ == '__main__':
    main()
