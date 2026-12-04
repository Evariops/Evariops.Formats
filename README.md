# SimdJson for .NET 10 and 11

A SIMD JSON parser for .NET 10 and .NET 11 that implements the algorithms of [simdjson](https://github.com/simdjson/simdjson) (Langdale & Lemire). The API is built entirely on `Span<T>`, parsing allocates nothing once the buffers are sized, and the library is **100% verifiable code**: no `unsafe`, no pointers, no `Unsafe` or `MemoryMarshal`.

This is an independent C# implementation of the published algorithms. It is not affiliated with or endorsed by the simdjson project.

- **SIMD stage 1**: indexes structural characters and validates UTF-8 in a single pass, with four kernels: AVX-512, AVX2, 128-bit (NEON on ARM64, SSSE3 on x64) and scalar. The kernel is chosen at startup from the CPU's capabilities; the runtime switches turn kernels off (`DOTNET_EnableAVX512=0` falls back to AVX2, `DOTNET_EnableAVX2=0` to 128-bit, `DOTNET_EnableHWIntrinsic=0` to scalar). With AVX-512 VBMI2, the structural indices are extracted with `vpcompressb`.
- **Stage 2**: builds a *tape* of 64-bit words (simdjson's DOM) with an iterative state machine, without recursion.
- **Numbers**: Clinger's fast path, then Eisel-Lemire with an exactly generated 128-bit table. Digits are converted with branch-free SIMD, with an exact fallback for more than 19 significant digits.
- **Zero allocation**: the parser owns its buffers and reuses them. Tests check that parsing, a full walk and a forward read of the reference files allocate nothing (`GC.GetAllocatedBytesForCurrentThread`).
- **Memory safety**: every buffer access is bounds-checked. A bug or a misuse (such as reading a document while another thread parses with the same parser) can throw or return wrong data, but never touches memory outside the parser's buffers. See [Safety](#safety).

## Usage

```csharp
using SimdJson;

var parser = new SimdJsonParser();          // reusable, one per thread
parser.EnsureCapacity(1 << 20);             // optional: pre-size for 1 MB inputs

SimdJsonElement root = parser.Parse(utf8Bytes);   // ReadOnlySpan<byte> in, root value out

long id = root["user"u8]["id"u8].GetInt64();       // UTF-8 keys (u8): no conversion
string name = root["user"]["name"].GetString();    // UTF-16 keys: compared without allocating
ReadOnlySpan<byte> text = root["text"u8].GetUtf8String(); // unescaped string, no copy

foreach (SimdJsonElement item in root["items"u8].EnumerateArray())   // struct, no allocation
{
    double price = item["price"u8].GetDouble();
}

foreach (SimdJsonProperty p in root.EnumerateObject())
{
    ReadOnlySpan<byte> key = p.Utf8Name;
    SimdJsonElement value = p.Value;
}

SimdJsonElement first = root.AtPointer("/statuses/0/id"u8);   // JSON Pointer (RFC 6901)

// Forward-only reader: the fastest way to visit every value (no recursion, no allocation).
SimdJsonReader reader = root.CreateReader();       // any element can read its own value this way
while (reader.Read())
{
    switch (reader.TokenType)
    {
        case SimdJsonTokenType.PropertyName when reader.ValueEquals("skipme"u8):
            reader.Skip();                         // skips the property value
            break;
        case SimdJsonTokenType.Number:
            double n = reader.GetDouble();
            break;
    }
}

// Many documents in one input (NDJSON, JSON Lines, concatenated JSON): stage 1 runs once over all of them.
foreach (SimdJsonElement document in parser.ParseMany(utf8Lines))
{
    long score = document["score"u8].GetInt64();   // valid until the next document
}

// Without exceptions:
SimdJsonError error = parser.TryParse(utf8Bytes, out SimdJsonElement parsed);
if (error != SimdJsonError.None)
{
    Console.WriteLine(error);   // e.g. SimdJsonError.InvalidUtf8; parsed is default (ValueKind Undefined)
}
```

### Lifetime rules

- The root element returned by `Parse` reads the parser's buffers, which **the next parse overwrites**, successful or not (with `ParseMany`, the next document). A `SimdJsonElement` (16 bytes: buffers, index, generation), an enumerator or a `SimdJsonReader` from an earlier parse throws `InvalidOperationException`.
- Returned `ReadOnlySpan<byte>` values (strings, property names) point into the parser's buffers: copy them if you need them after the next parse.
- A parser is not thread-safe: use one parser per thread.

### API surface

| Type | Role |
|---|---|
| `SimdJsonParser` | `Parse` / `TryParse(ReadOnlySpan<byte>)`, which return the root `SimdJsonElement`, `ParseMany(ReadOnlySpan<byte>)`, `EnsureCapacity`, `MaxDepth` (1024 by default). |
| `SimdJsonDocumentStream` | The documents of `ParseMany`, a `ref struct` enumerated with `foreach`: `MoveNext` (throws `SimdJsonException` at the first invalid document), `TryMoveNext(out SimdJsonError)`, `Current`, `CurrentOffset` (where the current, or invalid, document starts). |
| `SimdJsonElement` | `ValueKind`, `NumberType`, `Get/TryGet{Boolean, Int32, Int64, UInt64, Double}`, `GetUtf8String`, `TryCopyString(Span<char>)`, `ValueEquals(ReadOnlySpan<byte>/<char>)`, `[int]`, `[ReadOnlySpan<byte>]` and `[ReadOnlySpan<char>]` indexers, `TryGetProperty`, `EnumerateArray`, `EnumerateObject`, `AtPointer`, `CreateReader`, `WriteTo(IBufferWriter<byte>)`, `ToJsonString`. |
| `SimdJsonProperty` | `Utf8Name`, `Name`, `Value`, `NameEquals`. |
| `SimdJsonArrayEnumerator` / `SimdJsonObjectEnumerator` | Struct enumerators (`foreach` without allocation), LINQ-compatible through `IEnumerable<T>`. |
| `SimdJsonReader` | Forward-only `ref struct` reader: `Read`, `TokenType` (`SimdJsonTokenType`), `Skip`, `GetUtf8String`, `ValueEquals`, `GetDouble`, `Get/TryGet{Int64, UInt64}`, `GetBoolean`, `NumberType`, `GetElement`. |
| `SimdJsonError` / `SimdJsonException` | Error code returned by `TryParse` and `TryMoveNext`; exception thrown by `Parse` and `MoveNext`, which carries the code in `Error`. |

Everything else is internal. The public API is listed in `src/SimdJson/PublicAPI.*.txt`, and the build fails when it changes without them.

Only the methods that return a `string` allocate (`GetString`, `Name`, `ToJsonString`, `ToString`).

### Semantics

- Strict JSON (RFC 8259). UTF-8 is fully validated. A leading UTF-8 BOM is skipped.
- Integers up to `long.MaxValue` are stored as `Int64`, larger ones up to `ulong.MaxValue` as `UInt64`, and anything beyond as `Double`. `-0` is the integer 0. Out-of-range floats (`1e400`) are rejected (`InvalidNumber`), as in simdjson.
- Lone surrogates such as `\uD800` are rejected (`InvalidEscape`).
- `ParseMany` reads documents separated by whitespace or by nothing (`{"a":1}{"b":2}`, `1 2`); a document may span lines. Each document is validated as by `Parse`, but stage 1 checks the whole input first: invalid UTF-8, a control character in a string or an unclosed string anywhere fails the stream before its first document. The stream ends at the first invalid document, and `CurrentOffset` tells where that document starts, so that a caller can skip its line and parse the rest.

## Architecture

```
src/SimdJson/
  SimdJsonParser.cs          entry point, buffers, kernel selection
  SimdJsonDocument.cs        tape + string buffer, generation (internal: Parse returns the root element)
  SimdJsonElement.cs         random-access reads of the tape (16 bytes, no allocation)
  SimdJsonEnumerators.cs     struct enumerators, SimdJsonProperty
  SimdJsonReader.cs          forward-only reader over the tape
  BannedSymbols.txt          APIs the library must not use (checked at build time)
  PublicAPI.*.txt            the public API (PublicApiAnalyzers: any change fails the build until listed)
  Internal/
    Stage1.cs                generic 64-byte block loop + bit scanner (escapes, prefix XOR via
                             PCLMULQDQ / PMULL, scalar starts) + index flattening (vpcompressb)
    Avx512Classifier.cs      AVX-512 kernel (k-masks, 512-bit vpshufb, Keiser-Lemire UTF-8)
    Avx2Classifier.cs        AVX2 kernel
    Vector128Classifier.cs   128-bit kernel (NEON / SSSE3), nibble-based classification
    ScalarClassifier.cs      scalar kernel (reference for the tests)
    TapeBuilder.cs           stage 2: goto state machine, container frames stored in the tape;
                             a variant that leaves numbers to NumberBatch
    StringParser.cs          unescaping in 32-byte blocks (512-bit past the first block with AVX-512),
                             short escapes of a 64-byte block at once (vpermi2b + vpcompressb),
                             runs of \uXXXX four at a time (SSSE3), surrogate pairs
    NumberParser.cs          integers, Clinger, Eisel-Lemire, SIMD digit parsing
    NumberBatch.cs           numbers eight at a time after stage 2 (AVX-512 VBMI), for number-dense documents
    NumberBatchAvx2.cs       the same with AVX2 and FMA (CPUs without AVX-512 VBMI)
    CharTables.cs            tape layout, constant character tables
    PowersOfFive.g.cs        128-bit 5^q table (generated by tools/GeneratePowersOfFive.cs)
```

Stage 1 is generic over `IBlockClassifier<T>` (a struct), so the JIT specializes the loop for each kernel and inlines everything. The input is never copied: only the last partial block is copied to the stack and padded with spaces.

Stage 2 first checks that the document ends with the expected closing bracket, which guarantees that every value is followed by another structural. While a container is open, its opening tape word holds the frame of the enclosing container, so no separate stack is needed. Property names have their own tape type (`k`), which makes every tape word self-describing: the forward reader needs no stack either. String lengths are stored in the tape words.

Numbers: after stage 1, three samples of 32 structurals tell whether at least one structural in six is a number. If so (with AVX-512 VBMI, or AVX2 and FMA), stage 2 records each number's tape position and input offset in the index buffer instead of parsing it, and `NumberBatch` converts them eight at a time afterwards: structure read from per-byte class masks, digits aligned with one byte permutation and summed with `pmaddubsw` / `pmaddwd`, then a correctly rounded division by a power of ten (Clinger below 2^53; above, a split mantissa, an FMA remainder and a Fast2Sum check of the rounding). `NumberBatchAvx2` does the same in 256-bit registers: two 16-byte windows per register, `vpshufb` on both halves of a 32-byte window and a blend, trailing zero counts through a float conversion, and the two-part magic-number conversion from 64-bit integers to doubles. Lanes they do not handle (exponents, more than 18 digits, values next to a rounding boundary, invalid numbers) go through the scalar parser. Documents with scattered numbers keep parsing them in place, while their bytes are in the L1 cache. So do documents with fewer than 64 structurals, without sampling: they hold at most 31 numbers, which gain 0% to 7% from a batch, while the sampling costs about 18% of a 480-byte document.

Buffer sizes (see `SimdJsonParser.Grow`): structural indices, one `uint` per input byte; tape, `min(len + 3, 2n + 2)` words where `n` is the number of structurals, sized after stage 1; strings, one byte per input byte.

## Safety

The library compiles without `AllowUnsafeBlocks` and uses only verifiable constructs: spans, array indexers, `Vector*.Create(span)`, `CopyTo(span)`, `BinaryPrimitives` and constant `ReadOnlySpan<byte>` tables. `Microsoft.CodeAnalysis.BannedApiAnalyzers` rejects `Unsafe`, `MemoryMarshal`, `CollectionsMarshal`, `NativeMemory`, `Marshal` and the unchecked `Vector*.LoadUnsafe` / `StoreUnsafe` at build time (`src/SimdJson/BannedSymbols.txt`).

Bounds checks never fail in valid use: the buffer bounds are proven in comments, and the tests run 20,000 mutated documents through every kernel. If an invariant were ever wrong, the result would be an exception, not a memory corruption.

## Test and benchmark data

The data files are not in the repository: the tests and the benchmarks read them from `.data` at its root (git-ignored), a directory or a link to one on a larger disk:

```
.data/
  jsonexamples/     twitter, citm_catalog, canada, gsoc-2018, mesh, ... (simdjson-data repository)
  JSONTestSuite/    test_parsing/ (318 y_/n_/i_ cases, MIT license, Nicolas Seriot)
  bluesky/          file_0001.json.gz ... file_1000.json.gz (JSONBench, 134 GB; tools/download-bluesky.sh)
```

The path comes from the `SimdJsonDataDir` MSBuild property (set in `Directory.Build.props`). Override it with `-p:SimdJsonDataDir=...` at build time or with the `SIMDJSON_DATA_DIR` environment variable at run time.

## Tests

```
dotnet test --project tests/SimdJson.Tests -c Release -f net10.0
dotnet test --project tests/SimdJson.Tests -c Release -f net11.0
```

469 tests per runtime, each run against **every kernel** the machine supports:

- JSONTestSuite: every `y_` case is accepted (and matches System.Text.Json), every `n_` case is rejected.
- Real-world files: the tree matches System.Text.Json (doubles compared bit for bit), and the forward reader returns the same tokens as `Utf8JsonReader`.
- 3,000 random documents (escapes, Unicode, numbers of every shape) and 20,000 mutated documents: same results across kernels and with System.Text.Json.
- Stage 1: structural indices match the scalar kernel, on inputs dense in `\` and `"`, on operator-only inputs (64 structurals per block) and at every block boundary.
- UTF-8: 20,000 sequences compared with `Utf8.IsValid`.
- Numbers: 600,000 random values and edge cases (subnormals, round-half-to-even, 2^53+1, more than 19 digits) compared bit for bit with `double.Parse`.
- Strings of 32 MiB and more (length stored outside the tape word).
- Zero allocation: parsing, a full walk and a forward read of every reference file, and failed parses.

## Benchmarks

```
dotnet run -c Release -f net10.0 --project bench/SimdJson.Benchmarks -- quick          # quick throughput (Stopwatch)
dotnet run -c Release -f net10.0 --project bench/SimdJson.Benchmarks -- walk           # parse, parse + walk, parse + reader
dotnet run -c Release -f net10.0 --project bench/SimdJson.Benchmarks -- stage1         # stage 1 only, per kernel
dotnet run -c Release -f net10.0 --project bench/SimdJson.Benchmarks -- phases         # stage 1, tape, number batches
dotnet run -c Release -f net10.0 --project bench/SimdJson.Benchmarks -- ndjson         # small documents (JSONBench lines)
dotnet run -c Release -f net10.0 --project bench/SimdJson.Benchmarks -- --filter "*ParseBenchmarks*"   # BenchmarkDotNet
```

The Stopwatch modes pin the process to one logical processor, `SIMDJSON_BENCH_CORE` (default 4): pick one whose SMT sibling is idle.

### Results

AMD Ryzen 9 7950X (Zen 4, AVX-512 kernel with VBMI2), Windows 11. Throughput in GB/s (10⁹ bytes per second).

**Against simdjson 4.6.11 (C++, MSVC 19.50)**, best of its icelake and haswell kernels for each file. Both sides
measured the same way, back to back: 400 ms warm-up, then the best of 15 rounds of 100 ms, pinned to core 4 at high
priority; .NET 10, one process per file. Parse only (simdjson: DOM parser):

| File | simdjson | SimdJson (.NET 10) | Change |
|---|---:|---:|---:|
| twitterescaped | 1.97 | 3.58 | +82% |
| mesh | 1.06 | 1.86 | +75% |
| numbers | 1.65 | 2.81 | +70% |
| marine_ik | 1.40 | 2.16 | +54% |
| twitter | 3.21 | 4.84 | +51% |
| canada | 1.46 | 2.20 | +51% |
| github_events | 3.85 | 5.66 | +47% |
| citm_catalog | 3.95 | 5.64 | +43% |
| gsoc-2018 | 5.38 | 6.45 | +20% |
| update-center | 3.32 | 3.86 | +16% |

- Parse, then read every value (simdjson: DOM + recursive walk; SimdJson: element API): +11% (update-center) to
  +54% (twitterescaped).
- Without AVX-512 (`DOTNET_EnableAVX512=0`, against simdjson's haswell kernel): +23% to +42% on the number-heavy
  files (marine_ik, canada, mesh, numbers), +2% to +47% on the text files except update-center
  (-2%, within the spread).
- Spread between runs: about 3%, more on gsoc-2018 and update-center.

**Against System.Text.Json** (BenchmarkDotNet 0.15.8, `--job short`, .NET 10.0.15, quiet machine, measured on the
first version of the library; the current version is faster, see above):

| File | Size | SimdJson | STJ `JsonDocument` | STJ `Utf8JsonReader` |
|---|---:|---:|---:|---:|
| gsoc-2018 | 3.35 MB | **7.12** | 2.09 | 2.17 |
| citm_catalog | 1.78 MB | **5.51** | 1.00 | 1.22 |
| github_events | 67 KB | **5.48** | 1.74 | 2.11 |
| twitter | 647 KB | **4.70** | 1.40 | 1.78 |
| update-center | 533 KB | **3.85** | 1.35 | 2.22 |
| twitterescaped | 562 KB | **2.08** | 1.17 | 1.66 |
| numbers | 150 KB | **1.35** | 0.70 | 0.86 |
| canada | 2.25 MB | **1.21** | 0.41 | 0.79 |
| mesh | 724 KB | **1.11** | 0.53 | 0.64 |

**Verifiable version against the first (unsafe) version**, before the number batches and the string work (which
add +70% to +93% on the number-heavy files and +43% on twitterescaped): both builds loaded in one process and timed in alternating
10 ms slices (best of 150, one pinned core), so that both see the same machine conditions; one process per file,
because the JIT profile of the first document parsed shapes the code of stage 2 for all the others (up to 25% apart),
and BenchmarkDotNet also runs each case in its own process. Parse only:

| File | First version (pointers) | Current (verifiable) | Change, .NET 10 | Change, .NET 11 |
|---|---:|---:|---:|---:|
| twitterescaped | 2.01 | 2.45 | +22% | +23% |
| canada | 1.18 | 1.38 | +17% | +15% |
| numbers | 1.30 | 1.43 | +10% | +10% |
| github_events | 5.30 | 5.77 | +9% | +5% |
| twitter | 4.52 | 4.64 | +3% | +3% |
| citm_catalog | 5.46 | 5.55 | +2% | +3% |
| mesh | 1.09 | 1.10 | +1% | +1% |
| gsoc-2018 | 6.83 | 6.78 | -1% | -1% |
| marine_ik | 1.17 | 1.07 | -8% | -8% |
| update-center | 3.93 | 3.71 | -6% to -12% | -10% |

(GB/s columns: .NET 10. Run-to-run spread about 3%, more on update-center.)

- Stage 1 is 20% to 95% faster (VBMI2 `vpcompressb` index extraction). Stage 2 reads two structural indices per
  range check, decodes runs of escapes without reloading a block, and keeps the number parser's slow paths from
  holding registers; it still pays for the bounds checks and for having fewer free registers on documents that mix
  many small objects, strings and numbers (update-center, marine_ik).
- **Parse, then read every value**, same method: the element API is within -6% to +15% of the first version,
  and the forward reader is 3% to 35% faster than the first version's element walk (twitter 3.36 GB/s,
  citm_catalog 3.99, canada 1.15, gsoc-2018 6.02, mesh 0.93, update-center 2.55).
- **Allocation: 0 bytes** for parsing, walking and reading, on every file.
- Float-heavy files (canada, mesh, numbers, marine_ik) are bound by decimal-to-double conversion, which is exact
  (bit for bit with `double.Parse`). One at a time it takes about 10 ns per 17-digit float; eight at a time, these
  files parse 1.7 to 2 times faster with AVX-512 VBMI (`NumberBatch`), 1.4 to 1.8 times faster with AVX2
  (`NumberBatchAvx2`).

To reproduce the BenchmarkDotNet table on a quiet machine:

```
dotnet run -c Release -f net10.0 --project bench/SimdJson.Benchmarks -- --filter "*ParseBenchmarks*" "*ParseAndReadBenchmarks*" --job short
```

### JSONBench load: one billion documents

[JSONBench](https://github.com/ClickHouse/ClickBench/tree/main/json) loads the Bluesky dataset (newline-delimited JSON
events, ~480 bytes each, in 1,000 gzip files of one million documents) into each database, then runs five analytical
queries. A parser runs no queries: `bench/SimdJson.JsonBench` measures the load step only. It reads the first N files,
decompresses them, splits them into lines and parses every document (strict JSON, UTF-8 validated, root must be an
object), on every logical processor. It stores nothing: the result is the number of valid documents.

```
tools/download-bluesky.sh 1000                                     # 1,000 files, 134 GB, into .data/bluesky
dotnet run -c Release -f net11.0 --project bench/SimdJson.JsonBench -- 1000               # 1 billion documents
dotnet run -c Release -f net11.0 --project bench/SimdJson.JsonBench -- 1000 --crosscheck  # also validate with System.Text.Json
```

Each thread claims a file, decompresses it in 4 MiB chunks and parses the complete lines of each chunk while they are in
its cache. Threads with no file left parse the chunks that the others hand over, so one file or the last files of a
load still use every core. On .NET 11 the files are decompressed with `GZipDecoder` (span API, 1 MiB reads), 15% to 20%
faster than `GZipStream`.

AMD Ryzen 9 7950X (16 cores, 32 threads), 64 GB, Samsung 9100 PRO, Windows 11, .NET 11.0.0: wall time of the
process (runtime start included), median of 3 runs. The published results come from the JSONBench dashboard
(m6i.8xlarge: 32 vCPUs on 16 Ice Lake cores, 128 GB, gp3 disks; ClickHouse 26.12, 2026-11-30; DataFusion, the fastest
loader there, 2026-11-25):

| Documents | Loaded | SimdJson | ClickHouse (published) | DataFusion (published) |
|---|---:|---:|---:|---:|
| 1 million | 1,000,000 | **0.58 s** | 5.27 s | 2.9 s |
| 10 million | 9,999,994 | **0.81 s** | 54.4 s | 3.4 s |
| 100 million | 99,999,968 | **3.96 s** | 540 s | 28.7 s |
| 1 billion | 999,999,241 | **42.8 s** | 5,868 s | 223 s |

- The comparison is not like for like. The machines differ (a 7950X core is faster than an Ice Lake core; local NVMe
  against network disks), and the databases do more: ClickHouse builds a sorted, compressed table of 196 GB and syncs
  it to disk, DataFusion writes zstd Parquet. SimdJson does the parser's share of a load: decompression and full
  parsing (the tape of every document is built).
- Decompression dominates: decompressing the billion documents without parsing them takes 40.0 s. Parsing 482 GB of
  JSON adds 2.7 s to that (6%). One core parses these documents at about 2.8 GB/s (170 ns per document, `ndjson`
  mode of the benchmark program).
- 1 billion documents read 134 GB, more than the page cache can hold: those runs read the disk. The first run at
  100 million, just after them, also reads the disk: 4.70 s.
- .NET 10 (`GZipStream`, one run each): 0.67 s, 0.98 s, 5.16 s and 43.5 s.
- Loaded documents: the other 759 lines are broken in the dataset (documents of more than 64 KiB split over two lines,
  nesting deeper than 1,024 levels, invalid UTF-8). The systems disagree on a few of them: ClickHouse loads 999,999,258
  documents, DataFusion 999,999,245. `--crosscheck` validates every line with System.Text.Json as well
  (`Utf8JsonReader`, same maximum depth): it accepts and rejects the same lines, all one billion of them.

## Known limitations

- **ARM64 not tested on hardware**: the AdvSimd paths (table lookup, movemask through pairwise additions, PMULL, `ExtractVector128`) are written but have only run on x64. On x64, the 128-bit kernel is tested through SSSE3. SIMD digit parsing is x86-only (SWAR fallback elsewhere).
- `vpcompressb` index extraction needs AVX-512 VBMI2 (Zen 4 and later, Ice Lake and later). Other CPUs use the scalar extraction. So does the decoding of a block's short escapes at once (`\n`, `\"`...); other CPUs decode them one at a time.
- Number batches need AVX2 and FMA (AVX-512 VBMI, DQ and CD for the 512-bit version). Without them (SSE-only x64, ARM64) numbers are parsed one at a time.
- No lazy *On-Demand* parsing (in the style of `ondemand::parser`): documents are always fully parsed to the tape, then read through elements or the forward reader.
- Maximum input size: `int.MaxValue / 2` bytes (~1 GiB).
- The parser is not thread-safe (like `simdjson::dom::parser`).

## Credits

- simdjson ([repository](https://github.com/simdjson/simdjson), MIT): G. Langdale, D. Lemire, *Parsing Gigabytes of JSON per Second*, VLDB Journal 28(6), 2019.
- UTF-8 validation: J. Keiser, D. Lemire, *Validating UTF-8 In Less Than One Instruction Per Byte*, 2021.
- Numbers: D. Lemire, *Number Parsing at a Gigabyte per Second*, 2021. N. Mushtak, D. Lemire, *Fast Number Parsing Without Fallback*, 2023.
- Data: [JSONTestSuite](https://github.com/nst/JSONTestSuite) (MIT), [simdjson-data](https://github.com/simdjson/simdjson-data).
