#!/usr/bin/env bash
# Downloads the first N files of the JSONBench Bluesky dataset (one million documents each, about 135 MB of gzip)
# into DIR (default: $SIMDJSON_DATA_DIR/bluesky, else artifacts/data/bluesky at the root of the repository).
#
#   tools/download-bluesky.sh <N> [DIR]
#
# N is the dataset size in millions of documents: 1, 10, 100 or 1000 (1000 files, about 135 GB).
# Complete files are skipped, so this is cheap to repeat; a file is written as .part and renamed when complete.
# The source is the bucket used by JSONBench (https://github.com/ClickHouse/ClickBench/blob/main/json/download-data).
set -euo pipefail

N="${1:?usage: download-bluesky.sh <number of files> [directory]}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DIR="${2:-${SIMDJSON_DATA_DIR:-$root/artifacts/data}/bluesky}"
[[ "${N}" =~ ^[0-9]+$ ]] && [ "${N}" -ge 1 ] && [ "${N}" -le 1000 ] || { echo "N must be 1..1000" >&2; exit 1; }

BASE='https://clickhouse-public-datasets.s3.eu-central-1.amazonaws.com/bluesky'
mkdir -p "${DIR}"

fetch() {
    local f
    f="file_$(printf %04d "$1").json.gz"
    [ -f "${DIR}/${f}" ] && return 0
    curl -sS --fail --retry 10 --retry-all-errors --retry-delay 5 -C - -o "${DIR}/${f}.part" "${BASE}/${f}" \
        && mv "${DIR}/${f}.part" "${DIR}/${f}"
}
export -f fetch
export DIR BASE

start=$(date +%s)
seq 1 "${N}" | xargs -P 16 -I{} bash -c 'fetch {}'
count=$(find "${DIR}" -maxdepth 1 -name 'file_*.json.gz' | wc -l)
echo "download-bluesky: ${count} files in ${DIR}, $(du -sh "${DIR}" | cut -f1), $(( $(date +%s) - start ))s"
[ "${count}" -ge "${N}" ]
