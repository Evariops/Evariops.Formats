#!/usr/bin/env bash
# Prepares the exact JSONBench tasks of run.py:
#   - ClickHouse's official build, checked against its SHA-512;
#   - the Rust program (serde_json and DataFusion), optimized for this processor;
#   - SimdJson's program;
#   - the clean sets of 1, 10, 100 and 1,000 files for the queries: the dataset with its 759 broken documents taken
#     out, since DataFusion's NDJSON reader stops at the first one. A file with broken documents is copied without
#     them (gzip -6); the others are hard links to the dataset's files.
#
# The dataset comes first: tools/download-bluesky.sh 1000. Everything here goes to $JSONBENCH_WORK, by default the
# jsonbench directory next to the dataset (in $SIMDJSON_DATA_DIR, else artifacts/data), which must be on the same file system.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "${here}/../../.." && pwd)"
data="${SIMDJSON_DATA_DIR:-${root}/artifacts/data}"
bluesky="${data}/bluesky"
work="${JSONBENCH_WORK:-${data}/jsonbench}"
version=26.11.20.21

mkdir -p "${work}/bin"
if [ ! -x "${work}/bin/clickhouse" ]; then
    archive="clickhouse-common-static-${version}-amd64.tgz"
    url="https://github.com/ClickHouse/ClickHouse/releases/download/v${version}-stable"
    tmp="$(mktemp -d "${work}/download.XXXXXX")"
    curl -fsSL -o "${tmp}/${archive}" "${url}/${archive}"
    curl -fsSL -o "${tmp}/${archive}.sha512" "${url}/${archive}.sha512"
    (cd "${tmp}" && sha512sum -c "${archive}.sha512")
    tar -xzf "${tmp}/${archive}" -C "${tmp}"
    cp "$(find "${tmp}" -type f -path '*/usr/bin/clickhouse')" "${work}/bin/clickhouse"
    rm -rf "${tmp}"
fi
"${work}/bin/clickhouse" local --version

(cd "${here}/datafusion" && cargo build --release)
dotnet build "${root}/bench/Evariops.Formats.SimdJson.JsonBench" -c Release

# The files with invalid lines: the same lines SimdJson rejects (UTF-8 validated, an object, 1,024 levels at most).
clickhouse_local() {
    local state
    state="$(mktemp -d "${work}/ch-local.XXXXXX")"
    "${work}/bin/clickhouse" local --path "${state}" "$@"
    rm -rf "${state}"
}
if [ ! -f "${work}/invalid-per-file.tsv" ]; then
    clickhouse_local --query "SELECT _file, count() AS lines,
        countIf(NOT (isValidUTF8(line) AND JSONType(line) = 'Object')) AS invalid
        FROM file('${bluesky}/file_{0001..1000}.json.gz', LineAsString)
        GROUP BY _file HAVING invalid > 0 ORDER BY _file FORMAT TSV" > "${work}/invalid-per-file.tsv.part"
    mv "${work}/invalid-per-file.tsv.part" "${work}/invalid-per-file.tsv"
fi

mkdir -p "${work}/clean-files"
clean_copy() {
    local f="$1"
    [ -f "${work}/clean-files/${f}" ] && return 0
    clickhouse_local --max_threads 1 --input_format_parallel_parsing 0 --query \
        "SELECT line FROM file('${bluesky}/${f}', LineAsString)
         WHERE isValidUTF8(line) AND JSONType(line) = 'Object' FORMAT LineAsString" \
        | gzip -6 > "${work}/clean-files/${f}.part"
    mv "${work}/clean-files/${f}.part" "${work}/clean-files/${f}"
}
export -f clean_copy clickhouse_local
export work bluesky
cut -f1 "${work}/invalid-per-file.tsv" | xargs -P "$(nproc)" -I{} bash -c 'clean_copy {}'

for n in 1 10 100 1000; do
    set_dir="${work}/sets/clean-${n}"
    mkdir -p "${set_dir}"
    for i in $(seq 1 "${n}"); do
        f="$(printf 'file_%04d.json.gz' "${i}")"
        if [ -f "${work}/clean-files/${f}" ]; then
            ln -f "${work}/clean-files/${f}" "${set_dir}/${f}"
        else
            ln -f "${bluesky}/${f}" "${set_dir}/${f}"
        fi
    done
done
echo "setup: ClickHouse ${version}, $(wc -l < "${work}/invalid-per-file.tsv") files cleaned, sets in ${work}/sets"
