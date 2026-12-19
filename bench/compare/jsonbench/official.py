"""JSONBench as published (https://github.com/ClickHouse/ClickBench/tree/main/json), for ClickHouse and DataFusion,
on this machine: the load of the first N files into each system's storage, then the five queries, three runs each.

  python3 official.py <sizes...>        the sizes in files: 1, 10, 100 or 1000; run setup.sh first

As json/lib/benchmark-common.sh, with what this machine allows without root: the first run of each query is cold
(the server restarted, the files of the table evicted from the page cache with posix_fadvise rather than
drop_caches), the next two hot. The scripts and queries are those of json/clickhouse and json/datafusion at ClickBench's
commit fbd2703, which this script fetches; ClickHouse runs as a server of this user, with its data in $JSONBENCH_WORK,
and DataFusion is the program of json/datafusion, built on DataFusion 56 for this processor.
"""
import os
import re
import shutil
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, '../../..'))
DATA_DIR = os.environ.get('SIMDJSON_DATA_DIR', os.path.join(REPO, 'artifacts', 'data'))
DATA = os.path.join(DATA_DIR, 'bluesky')
J = os.environ.get('JSONBENCH_WORK', os.path.join(DATA_DIR, 'jsonbench'))
CLICKBENCH = os.path.join(J, 'clickbench')
CLICKBENCH_COMMIT = 'fbd2703'
QUERIES = os.path.join(CLICKBENCH, 'json')
CH = os.path.join(J, 'bin/clickhouse')
CH_CONFIG = os.path.join(J, 'ch-server/config.xml')
CH_DATA = os.path.join(J, 'ch-server/data')
CH_PID = os.path.join(J, 'ch-server/clickhouse.pid')
DF_PROJECT = os.path.join(CLICKBENCH, 'json/datafusion')
DF = os.path.join(DF_PROJECT, 'target/release/jsonbench-datafusion')
DF_STORE = os.path.join(J, 'df-store')
OUT = os.environ.get('OUT', os.path.join(J, 'results-official'))

CH_SERVER_CONFIG = """<clickhouse>
    <logger>
        <level>warning</level>
        <log>{w}/log/clickhouse-server.log</log>
        <errorlog>{w}/log/clickhouse-server.err.log</errorlog>
        <console>0</console>
    </logger>
    <listen_host>127.0.0.1</listen_host>
    <tcp_port>19000</tcp_port>
    <http_port>18123</http_port>
    <path>{w}/data/</path>
    <tmp_path>{w}/tmp/</tmp_path>
    <user_files_path>{w}/user_files/</user_files_path>
    <format_schema_path>{w}/format_schemas/</format_schema_path>
    <!-- The table of a thousand files outgrows the 50 GB that ClickHouse lets a query drop by default. -->
    <max_table_size_to_drop>0</max_table_size_to_drop>
    <max_partition_size_to_drop>0</max_partition_size_to_drop>
    <!-- The users, profiles and quotas below: users_xml reads them from this very file. -->
    <user_directories>
        <users_xml><path>{w}/config.xml</path></users_xml>
        <local_directory><path>{w}/access/</path></local_directory>
    </user_directories>
    <users>
        <default>
            <password></password>
            <networks><ip>127.0.0.1</ip><ip>::1</ip></networks>
            <profile>default</profile>
            <quota>default</quota>
        </default>
    </users>
    <profiles><default></default></profiles>
    <quotas><default></default></quotas>
    <!-- As JSONBench's install script: tables and primary keys loaded at startup, the startup's optional work skipped. -->
    <async_load_databases>false</async_load_databases>
    <merge_tree>
        <primary_key_lazy_load>0</primary_key_lazy_load>
        <columns_and_secondary_indices_sizes_lazy_calculation>0</columns_and_secondary_indices_sizes_lazy_calculation>
    </merge_tree>
    <quick_startup>true</quick_startup>
</clickhouse>
"""


def prepare():
    """Fetches ClickBench's json directory, builds its DataFusion program on DataFusion 56, writes ClickHouse's config."""
    for tool in ('git', 'cargo'):
        if shutil.which(tool) is None:
            raise SystemExit(f'{tool} is needed')
    if not os.path.isdir(CLICKBENCH):
        subprocess.run(['git', 'clone', '-q', '--filter=blob:none', '--sparse', 'https://github.com/ClickHouse/ClickBench',
                        CLICKBENCH], check=True)
        subprocess.run(['git', '-C', CLICKBENCH, 'sparse-checkout', 'set', 'json'], check=True)
        subprocess.run(['git', '-C', CLICKBENCH, 'checkout', '-q', CLICKBENCH_COMMIT], check=True)
    if not os.path.exists(DF):
        cargo = os.path.join(DF_PROJECT, 'Cargo.toml')
        text = open(cargo).read()
        text = re.sub(r'(?m)^datafusion = "[^"]*"', 'datafusion = "56"', text)
        text = re.sub(r'(?m)^datafusion-functions-json = "[^"]*"', 'datafusion-functions-json = "0.56.0"', text)
        open(cargo, 'w').write(text)
        os.makedirs(os.path.join(DF_PROJECT, '.cargo'), exist_ok=True)
        with open(os.path.join(DF_PROJECT, '.cargo/config.toml'), 'w') as f:
            f.write('[build]\nrustflags = ["-C", "target-cpu=native"]\n')
        subprocess.run(['cargo', 'build', '--release'], cwd=DF_PROJECT, check=True)
    os.makedirs(os.path.dirname(CH_CONFIG), exist_ok=True)
    with open(CH_CONFIG, 'w') as f:
        f.write(CH_SERVER_CONFIG.format(w=os.path.dirname(CH_CONFIG)))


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
        log(f'  (waited {waited:.0f} s for a quiet machine)')


def log(line):
    print(line, flush=True)
    with open(os.path.join(OUT, 'log.txt'), 'a') as f:
        f.write(line + '\n')


def evict(directory):
    """Drops the files under directory from the page cache (all their pages are clean after a sync)."""
    os.sync()
    for root, _, files in os.walk(directory):
        for name in files:
            try:
                fd = os.open(os.path.join(root, name), os.O_RDONLY)
            except OSError:
                continue
            try:
                os.posix_fadvise(fd, 0, 0, os.POSIX_FADV_DONTNEED)
            finally:
                os.close(fd)


def client(query=None, stdin=None, extra=()):
    command = [CH, 'client', '--port', '19000'] + list(extra)
    if query is not None:
        command += ['--query', query]
    # An error can quote the bytes of an invalid document, which need not be UTF-8.
    return subprocess.run(command, input=stdin, capture_output=True, text=True, errors='replace')


def ch_start():
    subprocess.run([CH, 'server', '--config-file', CH_CONFIG, '--pid-file', CH_PID, '--daemon'], check=True,
                   capture_output=True)
    for _ in range(600):
        if client('SELECT 1').returncode == 0:
            return
        time.sleep(0.5)
    raise SystemExit('clickhouse server did not start')


def ch_stop():
    if not os.path.exists(CH_PID):
        return
    pid = int(open(CH_PID).read().strip() or 0)
    if pid:
        try:
            os.kill(pid, 15)
        except ProcessLookupError:
            pass
        for _ in range(600):
            try:
                os.kill(pid, 0)
            except ProcessLookupError:
                break
            time.sleep(0.2)
    if os.path.exists(CH_PID):
        os.remove(CH_PID)


def last_number(text):
    numbers = [l for l in text.replace('\r', '\n').splitlines() if re.fullmatch(r'\d+(\.\d+)?', l.strip())]
    return float(numbers[-1])


def clickhouse(size):
    ch_stop()
    ch_start()
    files = sorted(f for f in os.listdir(DATA) if f.startswith('file_') and f.endswith('.json.gz'))[:size]
    assert client('DROP TABLE IF EXISTS bluesky SYNC').returncode == 0
    p = client(stdin=open(os.path.join(QUERIES, 'clickhouse/create.sql')).read())
    assert p.returncode == 0, p.stderr
    wait_quiet()
    start = time.perf_counter()
    retried = 0
    for f in files:
        insert = (f"INSERT INTO bluesky FROM INFILE '{os.path.join(DATA, f)}' SETTINGS min_insert_block_size_rows = 1000000, "
                  "min_insert_block_size_bytes = 0")
        if client(insert + ' FORMAT JSONAsObject').returncode != 0:
            retried += 1
            p = client(insert + ', input_format_allow_errors_num = 1000000000, input_format_allow_errors_ratio = 1 FORMAT JSONAsObject')
            assert p.returncode == 0, p.stderr
    os.sync()
    load = time.perf_counter() - start
    size_bytes = int(client("SELECT sum(bytes_on_disk) FROM system.parts WHERE table = 'bluesky' AND active").stdout)
    count = int(client('SELECT count() FROM bluesky').stdout)
    log(f'clickhouse\t{size}\tload\t{load:.3f}\tdocuments {count}\tbytes {size_bytes}\tfiles retried {retried}')
    queries = open(os.path.join(QUERIES, 'clickhouse/queries.sql')).read().strip().splitlines()
    for q, sql in enumerate(queries, 1):
        ch_stop()
        evict(CH_DATA)
        ch_start()
        wait_quiet()
        times = []
        for _ in range(3):
            p = client(stdin=sql, extra=['--time', '--format=Null'])
            assert p.returncode == 0, p.stderr
            times.append(last_number(p.stderr))
        log(f'clickhouse\t{size}\tq{q}\t' + '\t'.join(f'{t:.3f}' for t in times))
    ch_stop()


def datafusion(size):
    os.makedirs(DF_STORE, exist_ok=True)
    wait_quiet()
    start = time.perf_counter()
    p = subprocess.run([DF, 'load', DATA, str(size)], cwd=DF_STORE, capture_output=True, text=True)
    assert p.returncode == 0, p.stderr
    os.sync()
    load = time.perf_counter() - start
    table = os.path.join(DF_STORE, 'bluesky')
    size_bytes = sum(os.path.getsize(os.path.join(table, f)) for f in os.listdir(table))
    count = int(subprocess.run([DF, 'count'], cwd=DF_STORE, capture_output=True, text=True).stdout)
    log(f'datafusion\t{size}\tload\t{load:.3f}\tdocuments {count}\tbytes {size_bytes}\t{p.stderr.strip()}')
    queries = open(os.path.join(QUERIES, 'datafusion/queries.sql')).read().strip().splitlines()
    for q, sql in enumerate(queries, 1):
        evict(table)
        wait_quiet()
        times = []
        for _ in range(3):
            p = subprocess.run([DF, 'query'], cwd=DF_STORE, input=sql, capture_output=True, text=True)
            assert p.returncode == 0, p.stderr
            times.append(last_number(p.stderr))
        log(f'datafusion\t{size}\tq{q}\t' + '\t'.join(f'{t:.3f}' for t in times))


def main():
    os.makedirs(OUT, exist_ok=True)
    prepare()
    for size in [int(s) for s in sys.argv[1:]]:
        clickhouse(size)
        datafusion(size)


if __name__ == '__main__':
    main()
