# SimdJson: tests

What the tests of [Evariops.Formats.SimdJson](../../src/Evariops.Formats.SimdJson/README.md) check, and the data they
read.

## Test and benchmark data

The data files are not in the repository: the tests and the benchmarks read them from `.data` at its root (git-ignored), a directory or a link to one on a larger disk:

```
.data/
  jsonexamples/     twitter, citm_catalog, canada, gsoc-2018, mesh, ... (simdjson-data repository)
  JSONTestSuite/    test_parsing/ (318 y_/n_/i_ cases, MIT license, Nicolas Seriot)
  bluesky/          file_0001.json.gz ... file_1000.json.gz (JSONBench, 134 GB; tools/download-bluesky.sh)
  lemire/           data.ndjson, .gz, .zst, .lz4 (D. Lemire's compressed-JSON demo: Evariops.Formats.SimdJson.CompressedNdjson make-data)
```

The path comes from the `SimdJsonDataDir` MSBuild property (set in `Directory.Build.props`). Override it with `-p:SimdJsonDataDir=...` at build time or with the `SIMDJSON_DATA_DIR` environment variable at run time.

`tools/fetch-test-data.sh [dir]` fetches the two sets the tests read (JSONTestSuite and the 13 files of `jsonexamples`, from their public repositories, byte for byte as above) into `dir` (`.data` by default), each at a fixed commit. Without the data, the tests that read it are skipped and the others run; with `SIMDJSON_REQUIRE_DATA=1`, as the CI sets it, missing data fails them instead.

The CI (`.github/workflows/ci.yml`) builds and tests on Windows x64, Linux x64 and Linux ARM64 (the AdvSimd kernels), with .NET 10 and 11; on Linux x64 it also publishes and runs the Native AOT sample, and packs and checks the package.

## Running the tests

```
dotnet test --project tests/Evariops.Formats.SimdJson.Tests -c Release -f net10.0
dotnet test --project tests/Evariops.Formats.SimdJson.Tests -c Release -f net11.0
dotnet test --project tests/Evariops.Formats.SimdJson.SourceGeneration.Tests -c Release
```

593 tests per runtime in `Evariops.Formats.SimdJson.Tests`, each run against **every kernel** the machine supports:

- JSONTestSuite: every `y_` case is accepted (and matches System.Text.Json), every `n_` case is rejected.
- Real-world files: the tree matches System.Text.Json (doubles compared bit for bit), and the forward reader returns the same tokens as `Utf8JsonReader`.
- 3,000 random documents (escapes, Unicode, numbers of every shape) and 20,000 mutated documents: same results across kernels and with System.Text.Json.
- Stage 1: structural indices match the scalar kernel, on inputs dense in `\` and `"`, on operator-only inputs (64 structurals per block) and at every block boundary.
- UTF-8: 20,000 sequences compared with `Utf8.IsValid`.
- Numbers: 600,000 random values and edge cases (subnormals, round-half-to-even, 2^53+1, more than 19 digits) compared bit for bit with `double.Parse`.
- Strings of 32 MiB and more (length stored outside the tape word).
- Zero allocation: parsing, a full walk and a forward read of every reference file, and failed parses.
- Typed reads and writes, against System.Text.Json (reflection, the same naming policy): the reference files (twitter, citm_catalog, canada) into typed models on every kernel; 8,000+ numbers into the 11 numeric types (bits for floats, scale for decimals) and corpora of dates, times, `Guid`, Base64, `char`, `Uri` and enum names, where both accept with the same value or both reject; random instances written to the same bytes (relaxed escaping) and read back; 3,000 mutated documents; every model shape and attribute; error codes and paths; cycles; allocation-free struct reads.
- Double formatting: the same bytes as `double.TryFormat` for every power of 2 and 10 and their neighbours, 2 million random bit patterns, and short decimals, integers and subnormals.

`Evariops.Formats.SimdJson.SourceGeneration.Tests` (125 tests) runs the generator through `CSharpGeneratorDriver`: every diagnostic, generated code that compiles without warnings and without unsafe code, caching of the pipeline steps across unrelated edits, and the naming policies against `JsonNamingPolicy`. `samples/Evariops.Formats.SimdJson.AotSample` checks the generated code under Native AOT: its compilation reports no trimming or AOT warning, and the program checks what it reads and writes.
