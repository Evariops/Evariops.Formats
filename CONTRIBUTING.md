# Contributing

## Building and testing

You need the .NET 11 SDK (see `global.json`) and the .NET 10 runtime, since the library targets both. Then build and test:

```sh
dotnet build Evariops.Formats.slnx -c Release
dotnet test --project tests/Evariops.Formats.SimdJson.Tests -c Release
dotnet test --project tests/Evariops.Formats.SimdJson.SourceGeneration.Tests -c Release
dotnet test --project samples/Evariops.Formats.SimdJson.Recipes -c Release
dotnet test --project tests/Evariops.Formats.SimdJson.AspNetCore.Tests -c Release
```

The tests read public data that is not in the repository: JSONTestSuite and simdjson's reference files. Their build downloads it the first time, each set at a fixed commit, into `artifacts/data`, which git ignores; after that, it only checks the files against their SHA-256. [docs/simdjson/testing.md](docs/simdjson/testing.md#the-data) says more, and what the benchmarks read.

[docs/simdjson/testing.md](docs/simdjson/testing.md) says what the tests check, and [docs/simdjson/performance.md](docs/simdjson/performance.md#running-the-benchmarks) how to measure a change.

## Pull requests

The repository's hooks run with [prek](https://github.com/j178/prek): betterleaks for secrets and zizmor for the workflows. Run `prek install` once to have them run before each commit; CI runs them too.

The public API is listed in `src/Evariops.Formats.SimdJson/PublicAPI.Unshipped.txt`, and the diagnostics of the source generator in `AnalyzerReleases.Unshipped.md`: a change to either fails the build until the file says it.

Give the pull request a [Conventional Commits](https://www.conventionalcommits.org/) title, such as `fix(parser): ...` or `perf(generator): ...`. The title files the change in the release notes and decides the next version: a feature moves the minor version, and so does a breaking change until 1.0; anything else moves the patch. The `skip-changelog` label leaves a pull request out of the notes.

CI builds everything on Linux x64 and Linux ARM64, runs the tests there, publishes and runs the Native AOT sample, and packs the library and checks the package ([what each check catches](docs/simdjson/testing.md#what-runs-on-every-pull-request)). It does not run the benchmarks, whose figures mean nothing on a shared runner.

## Releases

Each library has its own releases, with its own version and tags: `simdjson/v0.1.0` for the first release of Evariops.Formats.SimdJson, for instance. A library's first release is 0.1.0.

Evariops.Formats.SimdJson.AspNetCore (tags `simdjson-aspnetcore/v...`) goes out with the latest release of SimdJson, which its package depends on, and its release fails if SimdJson's code has changed since. When both have changes, publish SimdJson's draft first, then the other one: the two go out together.

Each merged pull request updates the draft release of every library whose files it changes. Publishing a draft creates its tag and runs every check again on it. Once they all pass, the package goes to nuget.org, through Trusted Publishing: the repository stores no key. A new library gets its own file in `.github/release-drafter/`, an entry in the matrix of `.github/workflows/release-drafter.yml`, and its tag in the release step of `.github/workflows/ci.yml`.

## Repository layout

| Path | Contents |
|:--|:--|
| `src/Evariops.Formats.SimdJson` | the library, with its README |
| `src/Evariops.Formats.SimdJson.SourceGeneration` | the source generator of typed reads and writes, shipped in the library's package |
| `src/Evariops.Formats.SimdJson.AspNetCore` | ASP.NET Core with SimdJson, a package of its own, with its README |
| `tests/` | the library's tests (against System.Text.Json, on every kernel), the generator's and ASP.NET Core's |
| `samples/Evariops.Formats.SimdJson.AotSample` | typed reads and writes under Native AOT |
| `samples/Evariops.Formats.SimdJson.Recipes` | the code of [docs/simdjson/recipes.md](docs/simdjson/recipes.md), with the tests that run it |
| `bench/Evariops.Formats.SimdJson.Benchmarks` | Stopwatch modes and BenchmarkDotNet: parsing, typed reads and writes |
| `bench/Evariops.Formats.SimdJson.JsonBench` | JSONBench's billion documents: validating them all, and its five queries |
| `bench/Evariops.Formats.SimdJson.CompressedNdjson` | D. Lemire's compressed-NDJSON demo, in C# |
| `bench/Evariops.Formats.SimdJson.Kestrel` | request and response bodies behind Kestrel, against System.Text.Json, loaded with wrk |
| `bench/compare` | the other side of each comparison: a harness for simdjson, a DOM build of D. Lemire's demo, ClickHouse and DataFusion on JSONBench's files |
| `docs/simdjson` | how SimdJson works, its performance, its tests |
| `tools/` | the list of the test data and what downloads it, the download of JSONBench's files, and the generators of the number tables |
