# Contributing

## Building and testing

You need the .NET 11 SDK (see `global.json`) and the .NET 10 runtime, since the library targets both.

The tests read public data that is not in the repository: JSONTestSuite and simdjson's reference files. Fetch it once; the script takes each set at a fixed commit:

```sh
tools/fetch-test-data.sh            # into .data at the root of the clone, which git ignores
```

`.data` can also be a link to a directory on a larger disk, since the benchmarks read much larger inputs from the same place. [docs/simdjson/testing.md](docs/simdjson/testing.md#the-data) lists them all, and how to point elsewhere.

Then build and test:

```sh
dotnet build Evariops.Formats.slnx -c Release
dotnet test --project tests/Evariops.Formats.SimdJson.Tests -c Release
dotnet test --project tests/Evariops.Formats.SimdJson.SourceGeneration.Tests -c Release
```

Without the data, the tests that read it are skipped; with `SIMDJSON_REQUIRE_DATA=1`, as CI sets it, they fail instead. [docs/simdjson/testing.md](docs/simdjson/testing.md) says what the tests check, and [docs/simdjson/performance.md](docs/simdjson/performance.md#running-the-benchmarks) how to measure a change.

## Pull requests

The repository's hooks run with [prek](https://github.com/j178/prek): betterleaks for secrets and zizmor for the workflows. Run `prek install` once to have them run before each commit; CI runs them too.

The public API is listed in `src/Evariops.Formats.SimdJson/PublicAPI.Unshipped.txt`, and the diagnostics of the source generator in `AnalyzerReleases.Unshipped.md`: a change to either fails the build until the file says it.

Give the pull request a [Conventional Commits](https://www.conventionalcommits.org/) title, such as `fix(parser): ...` or `perf(generator): ...`. The title files the change in the release notes and decides the next version: a feature moves the minor version, and so does a breaking change until 1.0; anything else moves the patch. The `skip-changelog` label leaves a pull request out of the notes.

CI builds everything on Windows x64, Linux x64 and Linux ARM64, runs the tests there, publishes and runs the Native AOT sample, and packs the library and checks the package ([what each check catches](docs/simdjson/testing.md#what-runs-on-every-pull-request)). It does not run the benchmarks, whose figures mean nothing on a shared runner.

## Releases

Each merged pull request updates a draft GitHub release. Publishing that draft creates the tag and runs every check again on it; the package of the release is kept as an artifact of that run, and nothing is pushed to nuget.org yet.

## Repository layout

| Path | Contents |
|:--|:--|
| `src/Evariops.Formats.SimdJson` | the library, with its README |
| `src/Evariops.Formats.SimdJson.SourceGeneration` | the source generator of typed reads and writes, shipped in the library's package |
| `tests/` | the library's tests (against System.Text.Json, on every kernel) and the generator's |
| `samples/Evariops.Formats.SimdJson.AotSample` | typed reads and writes under Native AOT |
| `bench/Evariops.Formats.SimdJson.Benchmarks` | Stopwatch modes and BenchmarkDotNet: parsing, typed reads and writes |
| `bench/Evariops.Formats.SimdJson.JsonBench` | JSONBench's billion documents: validating them all, and its five queries |
| `bench/Evariops.Formats.SimdJson.CompressedNdjson` | D. Lemire's compressed-NDJSON demo, in C# |
| `bench/compare` | the other side of each comparison: a harness for simdjson, a DOM build of D. Lemire's demo, ClickHouse and DataFusion on JSONBench's files |
| `docs/simdjson` | how SimdJson works, its performance, its tests |
| `tools/` | the test data scripts, and the generators of the number tables |
