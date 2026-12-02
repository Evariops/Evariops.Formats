# SimdJson for .NET 10 and 11

A SIMD JSON parser for .NET 10 and .NET 11 that implements the algorithms of [simdjson](https://github.com/simdjson/simdjson) (Langdale & Lemire). The API is built entirely on `Span<T>`, and parsing allocates nothing once the buffers are sized.

This is an independent C# implementation of the published algorithms. It is not affiliated with or endorsed by the simdjson project.

- **SIMD stage 1**: indexes structural characters and validates UTF-8 in a single pass, with four kernels: AVX-512, AVX2, 128-bit (NEON on ARM64, SSSE3 on x64) and scalar. The kernel is chosen at startup from the CPU's capabilities.
- **Stage 2**: builds a *tape* of 64-bit words (simdjson's DOM) with an iterative state machine, without recursion.
- **Numbers**: Clinger's fast path, then Eisel-Lemire with an exactly generated 128-bit table. Digits are converted with branch-free SIMD, with an exact fallback for more than 19 significant digits.
- **Zero allocation**: the parser owns all its buffers (pinned and reused). Tests check that parsing and a full walk of the reference files allocate nothing (`GC.GetAllocatedBytesForCurrentThread`).

## Usage

```csharp
using SimdJson;

var parser = new SimdJsonParser();          // reusable, one per thread
parser.EnsureCapacity(1 << 20);             // optional: pre-size for 1 MB inputs

SimdJsonDocument doc = parser.Parse(utf8Bytes);   // ReadOnlySpan<byte>
SimdJsonElement root = doc.Root;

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

// Without exceptions:
SimdJsonError error = parser.TryParse(utf8Bytes, out SimdJsonDocument d);
if (error != SimdJsonError.None)
{
    Console.WriteLine(error);   // e.g. SimdJsonError.Utf8Error
}
```

### Lifetime rules

- The `SimdJsonDocument` belongs to the parser and **is overwritten by the next parse**. A `SimdJsonElement` (16 bytes: document, index, generation) from an earlier parse throws `InvalidOperationException`. It never reads invalid memory.
- Returned `ReadOnlySpan<byte>` values (strings, property names) point into the document: copy them if you need them after the next parse.
- A parser is not thread-safe: use one parser per thread.

### API surface

| Type | Role |
|---|---|
| `SimdJsonParser` | `Parse` / `TryParse(ReadOnlySpan<byte>)`, `EnsureCapacity`, kernel choice (`SimdJsonImplementation`), `MaxDepth` (1024 by default). |
| `SimdJsonDocument` | `Root`, `IsValid`. |
| `SimdJsonElement` | `ValueKind`, `NumberType`, `Get/TryGet{Boolean, Int32, Int64, UInt64, Double}`, `GetUtf8String`, `TryCopyString(Span<char>)`, `ValueEquals(ReadOnlySpan<byte>/<char>)`, `[int]`, `[ReadOnlySpan<byte>]` and `[ReadOnlySpan<char>]` indexers, `TryGetProperty`, `EnumerateArray`, `EnumerateObject`, `AtPointer`, `WriteTo(IBufferWriter<byte>)`, `ToJsonString`. |
| `SimdJsonProperty` | `Utf8Name`, `Name`, `Value`, `NameEquals`. |
| `SimdJsonArrayEnumerator` / `SimdJsonObjectEnumerator` | Struct enumerators (`foreach` without allocation), LINQ-compatible through `IEnumerable<T>`. |

Only the methods that return a `string` allocate (`GetString`, `Name`, `ToJsonString`, `ToString`).

### Semantics

- Strict JSON (RFC 8259). UTF-8 is fully validated. A leading UTF-8 BOM is skipped.
- Integers up to `long.MaxValue` are stored as `Int64`, larger ones up to `ulong.MaxValue` as `UInt64`, and anything beyond as `Double`. Out-of-range floats (`1e400`) are rejected (`NumberError`), as in simdjson.
- Lone surrogates such as `\uD800` are rejected (`StringError`).

## Architecture

```
src/SimdJson/
  SimdJsonParser.cs          entry point, buffers, kernel selection
  SimdJsonDocument.cs        tape + string buffer, generation
  SimdJsonElement.cs         tape reader (16 bytes, no allocation)
  SimdJsonEnumerators.cs     struct enumerators, SimdJsonProperty
  Internal/
    Stage1.cs                generic 64-byte block loop + bit scanner (escapes, prefix XOR via
                             PCLMULQDQ / PMULL, scalar starts) + index flattening
    Avx512Classifier.cs      AVX-512 kernel (k-masks, 512-bit vpshufb, Keiser-Lemire UTF-8)
    Avx2Classifier.cs        AVX2 kernel
    Vector128Classifier.cs   128-bit kernel (NEON / SSSE3), nibble-based classification
    ScalarClassifier.cs      scalar kernel (reference for the tests)
    TapeBuilder.cs           stage 2: goto state machine, current container frame kept in a register
    StringParser.cs          unescaping in 32-byte blocks, \uXXXX and surrogate pairs
    NumberParser.cs          integers, Clinger, Eisel-Lemire, SIMD digit parsing
    PowersOfFive.g.cs        128-bit 5^q table (generated by tools/GeneratePowersOfFive.cs)
```

Stage 1 is generic over `IBlockClassifier` (a struct), so the JIT specializes the loop for each kernel and inlines everything. The input is never copied: only the last partial block is copied to the stack and padded with spaces. Stage 2 first checks that the document ends with the expected closing bracket, which guarantees that no read goes past the input. The buffer bounds are proven in the comments of `SimdJsonParser.Grow`: tape ≤ length + 3 words, strings ≤ 4/3 of the length.

## Test and benchmark data

The data files are not in the repository: the tests and the benchmarks read them from `.data` at its root (git-ignored), a directory or a link to one on a larger disk:

```
.data/
  jsonexamples/     twitter, citm_catalog, canada, gsoc-2018, mesh, ... (simdjson-data repository)
  JSONTestSuite/    test_parsing/ (318 y_/n_/i_ cases, MIT license, Nicolas Seriot)
```

The path comes from the `SimdJsonDataDir` MSBuild property (set in `Directory.Build.props`). Override it with `-p:SimdJsonDataDir=...` at build time or with the `SIMDJSON_DATA_DIR` environment variable at run time.

## Tests

```
dotnet test --project tests/SimdJson.Tests -c Release -f net10.0
dotnet test --project tests/SimdJson.Tests -c Release -f net11.0
```

436 tests per runtime, each run against **every kernel** the machine supports:

- JSONTestSuite: every `y_` case is accepted (and matches System.Text.Json), every `n_` case is rejected.
- Real-world files: the tree matches System.Text.Json (doubles compared bit for bit).
- 3,000 random documents (escapes, Unicode, numbers of every shape) and 20,000 mutated documents: same results across kernels and with System.Text.Json.
- Stage 1: structural indices match the scalar kernel, on inputs dense in `\` and `"` and at every block boundary.
- UTF-8: 20,000 sequences compared with `Utf8.IsValid`.
- Numbers: 600,000 random values and edge cases (subnormals, round-half-to-even, 2^53+1, more than 19 digits) compared bit for bit with `double.Parse`.
- Zero allocation: parsing and a full walk of every reference file, and failed parses.

## Benchmarks

```
dotnet run -c Release -f net10.0 --project bench/SimdJson.Benchmarks -- quick          # quick throughput (Stopwatch)
dotnet run -c Release -f net10.0 --project bench/SimdJson.Benchmarks -- stage1         # stage 1 only, per kernel
dotnet run -c Release -f net10.0 --project bench/SimdJson.Benchmarks -- --filter "*ParseBenchmarks*"   # BenchmarkDotNet
```

Measured with BenchmarkDotNet 0.15.8 (`--job short`) on an AMD Ryzen 9 7950X (Zen 4, AVX-512 kernel), Windows 11 and .NET 10.0.15. Throughput in GB/s (10⁹ bytes per second: file size divided by mean time):

| File | Size | SimdJson | STJ `JsonDocument` | STJ `Utf8JsonReader` | Speedup vs `JsonDocument` |
|---|---:|---:|---:|---:|---:|
| gsoc-2018 | 3.35 MB | **7.12** | 2.09 | 2.17 | 3.4× |
| citm_catalog | 1.78 MB | **5.51** | 1.00 | 1.22 | 5.5× |
| github_events | 67 KB | **5.48** | 1.74 | 2.11 | 3.2× |
| twitter | 647 KB | **4.70** | 1.40 | 1.78 | 3.4× |
| update-center | 533 KB | **3.85** | 1.35 | 2.22 | 2.9× |
| twitterescaped | 562 KB | **2.08** | 1.17 | 1.66 | 1.8× |
| numbers | 150 KB | **1.35** | 0.70 | 0.86 | 1.9× |
| canada | 2.25 MB | **1.21** | 0.41 | 0.79 | 3.0× |
| mesh | 724 KB | **1.11** | 0.53 | 0.64 | 2.1× |

- **Allocation: 0 bytes** for SimdJson on every file. `JsonDocument` allocates 82 B to 57 KB per parse, not counting the buffers it rents from `ArrayPool`.
- `Utf8JsonReader` only reads tokens and builds no document, so it is a lower bound for any parser built on it. SimdJson builds a complete, navigable DOM and is still faster.
- **Parse, then read every value** (`ParseAndReadBenchmarks`): twitter 3.25 GB/s vs 0.71 for `JsonDocument` (4.6×), citm_catalog 3.70 vs 0.68 (5.5×), canada 0.89 vs 0.22 (4.0×). Still 0 bytes allocated, vs 115 KB to 1.1 MB for `JsonDocument`, which materializes strings.
- Float-heavy files (canada, mesh, numbers) are bound by decimal-to-double conversion. It is exact and goes through Eisel-Lemire, at about 10 ns per number.
- Stage 1 alone (`-- stage1`) reaches 10 to 14 GB/s with the AVX-512 kernel.

**.NET 11** (`quick` mode, same machine): throughput matches .NET 10 within noise, for example twitter 4.69, citm_catalog 5.39, gsoc-2018 6.89 and canada 1.15 GB/s.

**Per kernel** (`quick` mode, .NET 11, GB/s):

| File | Scalar | 128-bit | AVX2 | AVX-512 |
|---|---:|---:|---:|---:|
| twitter | 0.60 | 3.54 | 4.25 | 4.69 |
| citm_catalog | 0.63 | 3.92 | 4.86 | 5.39 |
| gsoc-2018 | 0.64 | 4.56 | 5.94 | 6.89 |
| canada | 0.44 | 1.06 | 1.12 | 1.15 |

The scalar kernel is the reference for the tests, not meant for production.

## Known limitations

- **ARM64 not tested on hardware**: the AdvSimd paths (table lookup, movemask through pairwise additions, PMULL, `ExtractVector128`) are written but have only run on x64. On x64, the 128-bit kernel is tested through SSSE3. SIMD digit parsing is x86-only (SWAR fallback elsewhere).
- No *On-Demand* API yet (lazy reading in the style of `ondemand::parser`): only the DOM/tape API exists.
- Maximum input size: `int.MaxValue / 2` bytes (~1 GiB).
- The parser is not thread-safe (like `simdjson::dom::parser`).

## Credits

- simdjson ([repository](https://github.com/simdjson/simdjson), MIT): G. Langdale, D. Lemire, *Parsing Gigabytes of JSON per Second*, VLDB Journal 28(6), 2019.
- UTF-8 validation: J. Keiser, D. Lemire, *Validating UTF-8 In Less Than One Instruction Per Byte*, 2021.
- Numbers: D. Lemire, *Number Parsing at a Gigabyte per Second*, 2021. N. Mushtak, D. Lemire, *Fast Number Parsing Without Fallback*, 2023.
- Data: [JSONTestSuite](https://github.com/nst/JSONTestSuite) (MIT), [simdjson-data](https://github.com/simdjson/simdjson-data).
