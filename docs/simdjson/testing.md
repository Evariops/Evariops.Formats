# How SimdJson is tested

SimdJson makes a few promises, and each needs checking:

- it accepts exactly the valid JSON and refuses everything else;
- it reads the same values as System.Text.Json, every `double` to the last bit;
- its four kernels, AVX-512, AVX2, 128-bit and scalar, agree on every input;
- typed reads and writes follow System.Text.Json's rules, value by value;
- parsing and reading allocate nothing.

The tests compare SimdJson with references that are not in doubt: System.Text.Json, `double.Parse`, `Utf8.IsValid` and the scalar kernel. Every test that parses runs once per kernel the machine supports.

## Valid and invalid JSON

[JSONTestSuite](https://github.com/nst/JSONTestSuite) holds 318 small files that probe the corners of the specification. SimdJson accepts every file the suite marks as valid (`y_`), with the same values as System.Text.Json, and refuses every file it marks as invalid (`n_`).

Beyond those, 3,000 random documents cover escapes, Unicode and numbers of every shape, and 20,000 documents mutated byte by byte cover the inputs nobody would write by hand. On each, every kernel must reach the same verdict and the same values as System.Text.Json. UTF-8 validation is checked on 20,000 sequences against `Utf8.IsValid`.

## The same values as System.Text.Json

On simdjson's reference files, the tree SimdJson builds matches `JsonDocument`'s, doubles compared bit for bit, and `SimdJsonReader` returns the same tokens as `Utf8JsonReader`.

Numbers get their own tests: 600,000 random values and the hard cases (subnormals, ties rounded to even, 2⁵³ + 1, more than 19 digits), each compared bit for bit with `double.Parse`. That is the reference rather than System.Text.Json, which rounds a few ties the wrong way ([the differences](../../src/Evariops.Formats.SimdJson/README.md#where-it-differs-from-systemtextjson)). Writing a `double` is checked the other way round: the same bytes as `double.TryFormat` for every power of 2 and of 10 and their neighbours, 2 million random bit patterns, 1 to 17 digits at every scale, values halfway between two decimals, short decimals, integers and subnormals, and 300,000 numbers of up to ten decimals with their neighbours. A `float` goes through the same cases, and 2.3 million values spread over every exponent; all 2.1 billion positive floats were compared once, when the code was written. Every number of these tests is also written among eight, and all the floats and a billion doubles were compared once with the numbers written alone.

## The kernels agree

Stage 1, which finds the structure of a document, is written four times, once per kernel. Its structural indices must match the scalar kernel's on inputs dense in `\` and `"`, on inputs made only of operators (64 structurals in a block), and at every block boundary. The end of a text, which has a way of its own, must give the same indices as with spaces after it, for every length up to 200. Stage 2 has three copies of its tape builder, specialized by type arguments, and a test compares them word for word.

## Typed reads and writes

The generated code is tested against System.Text.Json with reflection and the same naming policy:

- the reference files (twitter, citm_catalog, canada) read into typed models, on every kernel;
- more than 8,000 numbers read into the 11 numeric types, compared by bits for floating-point types and by scale for `decimal`, and corpora of dates, times, `Guid`, Base64, `char`, `Uri` and enum names: both libraries accept with the same value, or both refuse;
- 18,000 mutated documents and streams, and arrays of numbers of every type around the sizes of the batches, with one element of 88 forms, valid or not, read with and without the tape: the same values, or the same error, message and path;
- the text of values, taken at random places of 3,000 random documents and of the reference files, with and without the tape, alone and in a stream: the bytes that `JsonElement.GetRawText` gives;
- the strings of members marked `[SimdJsonRepeated]`, from a small alphabet so that they come again and take each other's places, against the strings that System.Text.Json reads, and from eight threads at once;
- lines read on several cores, with blocks of 1 byte to 1 MiB and 1 to 8 tasks, against each line read alone: the same values, and the same first line at fault, on 300 mutated inputs and the cases a cut could get wrong;
- random instances written to the same bytes (System.Text.Json with relaxed escaping), then read back;
- types of 13 to 70 members, which are read and written by several methods: classes, structs, records, required members, members written or not, from documents with their members in order, shuffled, missing, unknown, twice or of another type;
- the strings, decimals, dates and GUIDs that have a path of their own, against the reference that .NET gives: strings of 0 to 140 characters with each kind of special character in every place, 200,000 decimals and 1,000 of each length and scale up to 10 digits, 120,000 dates, every day from year 1 to 9999, every offset by the minute, every character in every place of a `Guid`, of a date and of a time, Base64 of every length up to 300 bytes, on outputs with room to spare and on outputs that give exactly what they are asked;
- members that the type does not have, which are skipped: every sequence of up to five tokens, and of up to four in every place of a block of 32, every number of up to five characters, numbers of up to 45 digits, literals and a document with every byte changed, escapes in every order and every depth, against the verdict of the parser: 360,000 invalid documents refused with the same error, and the valid ones read without a tape;
- arrays of numbers and arrays of pairs, which are written several at a time: 0 to 150 numbers of each kind, `long` of every number of digits, pairs among arrays of other lengths and nulls, a number that is not finite in every place, on outputs with room to spare and on outputs that give exactly what they are asked;
- documents written back: 1,500 random ones and each of their values, strings of 0 to 140 characters with each kind of special character in every place, numbers and pairs with something else in every place among them, against the simplest walk of their elements, on the same two kinds of outputs, in the order of the document and in another one;
- text of every script, read and written as .NET transcodes it: 60,000 strings that mix characters of one to four bytes, those at the limits of each length among them, with lone surrogates and escapes when written, from UTF-16 and from UTF-8, with `EscapeHtml` and without; every pair of these characters at every place of a vector; and strings of up to 10,000 characters;
- 3,000 mutated documents, every model shape and attribute, error codes and paths, cycles, and struct reads that allocate nothing.

The generator promises System.Text.Json's behavior or a build error, never a silent difference. One test holds it to that for every attribute of `System.Text.Json.Serialization`: it lists them by reflection, puts each one, with each of its arguments, wherever C# allows it, compiles the result, and requires the same JSON and the same objects as System.Text.Json, or an error. An attribute that a later .NET adds is tested the day the tests run on it. The members that share a name with one of a base type go through the same comparison, and so do enums of 2 to 70 members, with holes, repeated values, long names and names that look alike.

The source generator has other tests of its own, which run it through Roslyn's `CSharpGeneratorDriver`: every diagnostic it reports, generated code that compiles without a warning and without unsafe code, pipeline steps that stay cached across unrelated edits, and naming policies that match `JsonNamingPolicy`.

## Behind ASP.NET Core

The tests of the ASP.NET Core package talk to a real Kestrel, over HTTP, in minimal APIs and in MVC. Three of its promises get more attention, because nothing shows when they break:

- **What a handler reads does not depend on the network.** Bodies of newline-delimited JSON, valid and not, are cut in two at every byte, then in pieces of several sizes: the values read, the line at fault and the status must be the same each time. The same tests run on the recipe that the package's code comes from, so that neither gets a fix without the other.
- **A response is whole or visibly broken.** Values fail to write after a few bytes, a few kilobytes and a few megabytes: the client gets the error page alone, or a connection that breaks, never the start of the JSON followed by the error.
- **A model has one JSON.** In MVC, the same type is read and written alone, in arrays, lists and other sequences, with property names that only SimdJson's code gives it.

## Nothing allocated

`GC.GetAllocatedBytesForCurrentThread` must not move while SimdJson parses, walks or reads every reference file, nor when a parse fails. Strings of 32 MiB and more are tested too: past a certain length, their length no longer fits in the tape word and is stored beside the string.

## What runs on every pull request

| Check | What it catches |
|:--|:--|
| The tests on Linux x64 and Linux ARM64, with .NET 10 and .NET 11 | a difference on one architecture or one runtime; on ARM64, a bug in the NEON paths |
| The tests with every kernel the runner supports; the summary of the run lists them, with a warning when AVX-512 is not among them | a kernel that disagrees with the others |
| The library's tests again on x64, without AVX-512, then without AVX2, then without any SIMD | a bug in the paths that strings and numbers take on lesser processors: they follow the processor, whatever kernel a test asks for |
| A Native AOT sample, published and run on Linux x64 and Linux ARM64 | a trimming or AOT warning in the generated code (warnings are errors), or a value it reads or writes wrong |
| The package, packed and opened | a package without one of its two targets, their XML documentation, the source generator, the README, the license or the symbol package, or with the documentation of internal members |
| The repository's hooks: betterleaks and zizmor | a secret in a commit, an unsafe workflow |

They run for a change that can affect SimdJson, and for its releases; the hooks run for every change ([how CI decides](../../CONTRIBUTING.md#pull-requests)).

The build of the tests fetches their data first, and missing data fails a test rather than skipping it, on CI as anywhere else. The benchmarks are built, so that they keep compiling, but never run: their figures mean something on a quiet machine only.

## The data

The data files are not in the repository: the programs that read them download or write them into `artifacts/data`, which git ignores. Nothing has to be fetched by hand.

```
artifacts/data/
  JSONTestSuite/   test_parsing/: the 318 y_, n_ and i_ files of JSONTestSuite
  jsonexamples/    twitter, citm_catalog, canada, gsoc-2018, mesh...: simdjson's reference files
  bluesky/         file_0001.json.gz to file_1000.json.gz: JSONBench, 134 GB in all (benchmarks only)
  lemire/          data.ndjson, .gz, .zst, .lz4: D. Lemire's compressed-JSON demo (benchmarks only)
```

The tests and the micro-benchmarks read the first two, from [JSONTestSuite](https://github.com/nst/JSONTestSuite) and [simdjson-data](https://github.com/simdjson/simdjson-data), each at a fixed commit, so that every run tests the same files. `tools/SimdJsonData.sha256` lists them with their SHA-256, and the build of these projects checks them every time (`tools/SimdJsonData.proj`): it downloads a file that is missing or differs, and fails if the download still differs. Once the files are there, no build needs the network.

The other two are for the dataset benchmarks, and come when they are first needed. `bench/Evariops.Formats.SimdJson.JsonBench` downloads the files of JSONBench it is asked to read and does not find, about 135 MB each; `tools/download-bluesky.sh N` downloads the first N ahead, for the comparisons of `bench/compare`. `bench/Evariops.Formats.SimdJson.CompressedNdjson` writes D. Lemire's records when its input does not exist, as its `make-data` command does.

`-p:SimdJsonDataDir=<dir>` at build time puts the data elsewhere, such as on a larger disk for JSONBench's 134 GB; the scripts of `bench/compare` read `SIMDJSON_DATA_DIR`.

## Running the tests

```sh
dotnet test --project tests/Evariops.Formats.SimdJson.Tests -c Release
dotnet test --project tests/Evariops.Formats.SimdJson.SourceGeneration.Tests -c Release
dotnet test --project tests/Evariops.Formats.SimdJson.AspNetCore.Tests -c Release
dotnet test --project samples/Evariops.Formats.SimdJson.Recipes -c Release
```

Each project runs on .NET 10 and on .NET 11. The first build of the first one downloads the data, in a few seconds.

To test as on a lesser processor, turn instruction sets off: `DOTNET_EnableAVX512=0` falls back to AVX2, `DOTNET_EnableAVX2=0` to the 128-bit kernel, `DOTNET_EnableHWIntrinsic=0` to the scalar one. `SIMDJSON_EXPECTED_KERNEL=Avx2`, for instance, makes the run fail if its best kernel is another, as CI does.
