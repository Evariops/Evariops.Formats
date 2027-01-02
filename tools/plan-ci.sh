#!/usr/bin/env bash
# What a run of CI is for: prints <library>=true or <library>=false for each library, one a line, and the version of a release.
#
#   tools/plan-ci.sh change <base> <head>   the libraries that the files changed between two commits can affect
#   tools/plan-ci.sh release <tag>          the library that <library>/v<version> names, alone, and version=<version>
#   tools/plan-ci.sh all                    every library
#
# A library is what is released together, under one version: SimdJson's three packages and generators are one, Parquet is
# another. Its files have its name: src/Evariops.Formats.<library>*, tests, benchmarks and samples the same, tools/<library>*,
# Evariops.Formats.<library>.slnf and .github/workflows/<library>.yml. To add one, add it here, with these files, its job in
# .github/workflows/ci.yml and its releases (CONTRIBUTING.md).
#
# A file that no build and no test reads affects none. Any other that is not one library's affects them all, and so does one
# that this script does not know: a change it misjudges runs too much, never too little.
set -euo pipefail

libraries=(SimdJson Parquet)

usage() {
  sed -n '4,6p' "$0" >&2
  exit 2
}

# unread <status> <path>: whether no build and no test reads the file. A page deleted is not one of them, nor one renamed:
# packing needs each package's README.
unread() {
  case "$2" in
    # Markdown, but read by the build: the diagnostics of the source generator.
    */AnalyzerReleases.*.md) return 1 ;;
    *.md) [[ "$1" == [AM] ]] ;;
    docs/* | reports/* | renovate.json | .gitignore | .pre-commit-config.yaml) ;;
    .github/CODEOWNERS | .github/release-drafter/* | .github/workflows/release-drafter.yml) ;;
    # Run by hand, for the benchmarks.
    bench/compare/* | tools/download-bluesky.sh) ;;
    *) return 1 ;;
  esac
}

# compiles_shared <library> <commit>: whether a project of the library compiles the sources the libraries share.
compiles_shared() {
  git grep -qF 'Evariops.Formats.Shared' "$2" -- "src/Evariops.Formats.$1*.csproj"
}

# affects <library> <path> <commit>: whether the file, which something reads, can change what the library is or how it is tested.
affects() {
  local library=$1 path=$2 commit=$3 other
  case "$path" in
    src/Evariops.Formats.Shared/*)
      compiles_shared "$library" "$commit"
      return
      ;;
    # The programs that write SimdJson's tables as it is built (tools/SimdJsonTables.proj).
    tools/Generate*.cs)
      [[ "$library" == SimdJson ]]
      return
      ;;
  esac
  for other in "${libraries[@]}"; do
    case "$path" in
      */Evariops.Formats."$other"/* | */Evariops.Formats."$other".*/* | tools/"$other"* | Evariops.Formats."$other".slnf | .github/workflows/"${other,,}".yml)
        [[ "$library" == "$other" ]]
        return
        ;;
    esac
  done
}

case "${1:-}" in
  change)
    [[ $# -eq 3 ]] || usage
    declare -A affected
    # Through a file, so that a comparison that fails ends the script. Names as they are, ended by a zero byte: no name can
    # pass for another.
    changes=$(mktemp)
    trap 'rm -f "$changes"' EXIT
    git diff --no-renames --name-status -z "$2" "$3" -- > "$changes"
    # Two commits without a difference: nothing says what the run is for.
    if [[ ! -s "$changes" ]]; then
      exec "$0" all
    fi
    while IFS= read -r -d '' status && IFS= read -r -d '' path; do
      if unread "$status" "$path"; then
        continue
      fi
      for library in "${libraries[@]}"; do
        if affects "$library" "$path" "$3"; then
          affected[$library]=true
        fi
      done
    done < "$changes"
    for library in "${libraries[@]}"; do
      echo "${library,,}=${affected[$library]:-false}"
    done
    ;;
  release)
    [[ $# -eq 2 ]] || usage
    tag=$2
    named=
    for library in "${libraries[@]}"; do
      if [[ "$tag" == "${library,,}/v"* ]]; then
        named=$library
      fi
    done
    version=${tag#*/v}
    if [[ -z "$named" || ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]]; then
      echo "::error::$tag names no release: a tag is <library>/v followed by a SemVer version, the library one of ${libraries[*],,}" >&2
      exit 1
    fi
    for library in "${libraries[@]}"; do
      echo "${library,,}=$([[ "$library" == "$named" ]] && echo true || echo false)"
    done
    echo "version=$version"
    ;;
  all)
    [[ $# -eq 1 ]] || usage
    for library in "${libraries[@]}"; do
      echo "${library,,}=true"
    done
    ;;
  *)
    usage
    ;;
esac
