#!/usr/bin/env bash
# Fetches the public test data into a directory, by default .data at the root of the repository, in the layout the
# tests expect:
#   <dir>/JSONTestSuite/test_parsing/*.json   from https://github.com/nst/JSONTestSuite (MIT)
#   <dir>/jsonexamples/*.json                 from https://github.com/simdjson/simdjson-data
# Each comes from a fixed commit, so that every run tests the same files. Needs git.
# Usage: tools/fetch-test-data.sh [dir]
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dir="${1:-$root/.data}"
mkdir -p "$dir"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# Checks out one commit of a repository: $1 its URL, $2 the commit, $3 where.
checkout() {
    git init --quiet --initial-branch=data "$3"
    git -C "$3" fetch --quiet --depth 1 "$1" "$2"
    git -C "$3" checkout --quiet FETCH_HEAD
}

checkout https://github.com/nst/JSONTestSuite.git 1ef36fa01286573e846ac449e8683f8833c5b26a "$work/JSONTestSuite"
rm -rf "$dir/JSONTestSuite"
mkdir -p "$dir/JSONTestSuite"
cp -R "$work/JSONTestSuite/test_parsing" "$dir/JSONTestSuite/"
cp "$work/JSONTestSuite/LICENSE" "$dir/JSONTestSuite/"

checkout https://github.com/simdjson/simdjson-data.git 4197c425e857f0ec38e89822fdd0bd9ea21f4daf "$work/simdjson-data"
rm -rf "$dir/jsonexamples"
mkdir -p "$dir/jsonexamples"
# The files the tests and benchmarks read, by name: the same set on every machine.
for file in apache_builds canada citm_catalog github_events gsoc-2018 instruments marine_ik mesh numbers random \
    twitter twitterescaped update-center; do
    cp "$work/simdjson-data/jsonexamples/$file.json" "$dir/jsonexamples/"
done

echo "Test data in $dir: $(ls "$dir/JSONTestSuite/test_parsing" | wc -l) JSONTestSuite files, $(ls "$dir/jsonexamples" | wc -l) examples."
