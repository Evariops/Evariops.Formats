# Contributing

## Building and testing

You need the .NET 11 SDK (see `global.json`) and the .NET 10 runtime, since the library targets both. Then build and test:

```sh
dotnet build Evariops.Formats.slnx -c Release
dotnet test --project tests/Evariops.Formats.SimdJson.Tests -c Release
dotnet test --project tests/Evariops.Formats.SimdJson.SourceGeneration.Tests -c Release
dotnet test --project samples/Evariops.Formats.SimdJson.Recipes -c Release
dotnet test --project tests/Evariops.Formats.SimdJson.AspNetCore.Tests -c Release
dotnet test --project tests/Evariops.Formats.Parquet.Tests -c Release
```

Each library also has a solution of its own, `Evariops.Formats.SimdJson.slnf` and `Evariops.Formats.Parquet.slnf`: its projects, tests, benchmarks and samples, and no other's. A new project goes into the solution and into its library's.

The tests read public data that is not in the repository: JSONTestSuite and simdjson's reference files, and apache/parquet-testing's. Their build downloads it the first time, each set at a fixed commit, into `artifacts/data`, which git ignores; after that, it only checks the files against their SHA-256. [docs/simdjson/testing.md](docs/simdjson/testing.md#the-data) says more, and what the benchmarks read.

[docs/simdjson/testing.md](docs/simdjson/testing.md) says what the tests check, and [docs/simdjson/performance.md](docs/simdjson/performance.md#running-the-benchmarks) how to measure a change.

## Pull requests

The repository's hooks run with [prek](https://github.com/j178/prek): betterleaks for secrets and zizmor for the workflows. Run `prek install` once to have them run before each commit; CI runs them too.

The public API of each package is listed in its `PublicAPI.Shipped.txt`, for what a release has published, and `PublicAPI.Unshipped.txt`, for what has been added since. The diagnostics of the source generator are listed the same way, in `AnalyzerReleases.Shipped.md` and `AnalyzerReleases.Unshipped.md`. A change to either fails the build until the files say it: a new member goes to `Unshipped`, and a line that leaves `Shipped` is a breaking change, to be told in the release notes.

Give the pull request a [Conventional Commits](https://www.conventionalcommits.org/) title, such as `fix(parser): ...` or `perf(generator): ...`. The title files the change in the release notes and decides the next version: a feature moves the minor version, and so does a breaking change until 1.0; anything else moves the patch. The `skip-changelog` label leaves a pull request out of the notes.

CI runs each library apart, side by side, and only where a change can affect it: a change to SimdJson does not test Parquet, nor the other way round, and a change to the documentation alone runs the hooks and nothing else. What every library is built with, such as `Directory.Packages.props`, affects them all, and so does a file CI does not know. `tools/plan-ci.sh` decides, and says what it would run for a change: `tools/plan-ci.sh change origin/main HEAD`.

For each, CI builds on Linux x64 and Linux ARM64, runs the tests there, and packs the library and checks its packages; for SimdJson it also publishes and runs the Native AOT sample ([what each check catches](docs/simdjson/testing.md#what-runs-on-every-pull-request)). It does not run the benchmarks, whose figures mean nothing on a shared runner.

## Releases

Each library has its own releases, with its own version and tags: `simdjson/v0.1.0` for the first release of Evariops.Formats.SimdJson, for instance. A library's first release is 0.1.0.

A library's packages share its releases: `simdjson/v0.2.0` publishes Evariops.Formats.SimdJson and Evariops.Formats.SimdJson.AspNetCore, both at 0.2.0: the ASP.NET Core package depends on SimdJson at that version.

Before a release, a pull request titled `chore(simdjson): ship the API of <version>` moves the lines of every `Unshipped` file of the library to its `Shipped` file, whatever they list. Without it, a later change to these members would look like a change to something nobody uses yet.

Each merged pull request updates the draft release of every library whose files it changes. Publishing a draft creates its tag and runs every check of that library again on it, and none of another's. Once they all pass, its packages go to nuget.org, through Trusted Publishing: the repository stores no key.

A new library, with releases of its own, gets:

- its name in the list of `tools/plan-ci.sh`, and its solution, `Evariops.Formats.<library>.slnf`;
- its workflow, `.github/workflows/<library>.yml`, and the job that calls it in `.github/workflows/ci.yml`, which the `publish` job needs;
- its drafts: a file in `.github/release-drafter/`, and an entry in the matrix and in the choices of `.github/workflows/release-drafter.yml`.

## Repository layout

| Path | Contents |
|:--|:--|
| `src/Evariops.Formats.SimdJson` | the library, with its README |
| `src/Evariops.Formats.SimdJson.SourceGeneration` | the source generator of typed reads and writes, shipped in the library's package |
| `src/Evariops.Formats.SimdJson.AspNetCore` | ASP.NET Core with SimdJson, a package of its own, with its README |
| `src/Evariops.Formats.Parquet` | the bytes of Parquet, with its README; it depends on no other library of the organization, which its tests check |
| `src/Evariops.Formats.Shared` | not a project: the small kernels the format libraries have in common (varints, ranges of bits, powers of ten), compiled into each as internal types |
| `tests/` | SimdJson's tests (against System.Text.Json, on every kernel), the generator's and ASP.NET Core's; Parquet's, on the reference files of apache/parquet-testing |
| `samples/Evariops.Formats.SimdJson.AotSample` | typed reads and writes under Native AOT |
| `samples/Evariops.Formats.SimdJson.Recipes` | the code of [docs/simdjson/recipes.md](docs/simdjson/recipes.md), with the tests that run it |
| `bench/Evariops.Formats.SimdJson.Benchmarks` | Stopwatch modes and BenchmarkDotNet: parsing, typed reads and writes |
| `bench/Evariops.Formats.SimdJson.JsonBench` | JSONBench's billion documents: validating them all, and its five queries |
| `bench/Evariops.Formats.SimdJson.CompressedNdjson` | D. Lemire's compressed-NDJSON demo, in C# |
| `bench/Evariops.Formats.SimdJson.Kestrel` | request and response bodies behind Kestrel, against System.Text.Json, loaded with wrk |
| `bench/compare` | the other side of each comparison: a harness for simdjson, a DOM build of D. Lemire's demo, ClickHouse and DataFusion on JSONBench's files |
| `docs/simdjson` | how SimdJson works, its performance, its tests |
| `tools/` | the list of the test data and what downloads it, the download of JSONBench's files, the programs that write the tables of numbers and text when the library is built, and what keeps internal members out of the packages' documentation |
