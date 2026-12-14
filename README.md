# Evariops.Formats.SimdJson

SimdJson is a SIMD JSON parser for .NET 10 and .NET 11 that implements the algorithms of [simdjson](https://github.com/simdjson/simdjson) (Langdale & Lemire). The API is built entirely on `Span<T>`, parsing allocates nothing once the buffers are sized, and the library is **100% verifiable code**: no `unsafe`, no pointers, no `Unsafe` or `MemoryMarshal`.

This is an independent C# implementation of the published algorithms. It is not affiliated with or endorsed by the simdjson project.

- **SIMD stage 1**: indexes structural characters and validates UTF-8 in a single pass, with four kernels: AVX-512, AVX2, 128-bit (NEON on ARM64, SSSE3 on x64) and scalar. The kernel is chosen at startup from the CPU's capabilities; the runtime switches turn kernels off (`DOTNET_EnableAVX512=0` falls back to AVX2, `DOTNET_EnableAVX2=0` to 128-bit, `DOTNET_EnableHWIntrinsic=0` to scalar). With AVX-512 VBMI2, the structural indices are extracted with `vpcompressb`.
- **Stage 2**: builds a *tape* of 64-bit words (simdjson's DOM) with an iterative state machine, without recursion.
- **Numbers**: Clinger's fast path, then Eisel-Lemire with an exactly generated 128-bit table. Digits are converted with branch-free SIMD, with an exact fallback for more than 19 significant digits.
- **Zero allocation**: the parser owns its buffers and reuses them. Tests check that parsing, a full walk and a forward read of the reference files allocate nothing (`GC.GetAllocatedBytesForCurrentThread`).
- **Memory safety**: every buffer access is bounds-checked. A bug or a misuse (such as reading a document while another thread parses with the same parser) can throw or return wrong data, but never touches memory outside the parser's buffers. See [Safety](#safety).
- **Typed reads and writes**: `parser.Deserialize<T>()` and `serializer.Serialize<T>()` for types marked `[SimdJsonSerializable]`, with code generated at build time (no reflection, Native AOT compatible), the System.Text.Json attributes and rules, 2.3 to 5.7 times as fast as System.Text.Json's source generator when reading, 1.8 to 3 times when writing. See [Typed reads and writes](#typed-reads-and-writes).

## Usage

```csharp
using Evariops.Formats.SimdJson;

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

- The root element returned by `Parse` reads the parser's buffers, which **the next parse overwrites**, successful or not (with `ParseMany`, the next document). A `SimdJsonElement` (16 bytes: buffers, index, generation), an enumerator or a `SimdJsonReader` from an earlier parse throws `InvalidOperationException` (for a reader: `Read` and the getters that read the parser's buffers).
- Returned `ReadOnlySpan<byte>` values (strings, property names) point into the parser's buffers: copy them if you need them after the next parse.
- A parser is not thread-safe: use one parser per thread.

### API surface

| Type | Role |
|---|---|
| `SimdJsonParser` | `Parse` / `TryParse(ReadOnlySpan<byte>)`, which return the root `SimdJsonElement`, `ParseMany(ReadOnlySpan<byte>)`, `EnsureCapacity`, `MaxDepth` (1024 by default). Typed reads: `Deserialize<T>`, `TryDeserialize<T>`, `DeserializeArray<T>`, `DeserializeList<T>`, `DeserializeMany<T>`, `DeserializeMaxDepth` (64 by default). |
| `SimdJsonDocumentStream` | The documents of `ParseMany`, a `ref struct` enumerated with `foreach`: `MoveNext` (throws `SimdJsonException` at the first invalid document), `TryMoveNext(out SimdJsonError)`, `Current`, `CurrentOffset` (where the current, or invalid, document starts). `SimdJsonDocumentStream<T>`: the same for `DeserializeMany<T>`. |
| `SimdJsonElement` | `ValueKind`, `NumberType`, `Get/TryGet{Boolean, Int32, Int64, UInt64, Double}`, `GetUtf8String`, `TryCopyString(Span<char>)`, `ValueEquals(ReadOnlySpan<byte>/<char>)`, `[int]`, `[ReadOnlySpan<byte>]` and `[ReadOnlySpan<char>]` indexers, `TryGetProperty`, `EnumerateArray`, `EnumerateObject`, `AtPointer`, `CreateReader`, `WriteTo(IBufferWriter<byte>)` and `WriteTo(ref SimdJsonWriter)`, `ToJsonString`. |
| `SimdJsonProperty` | `Utf8Name`, `Name`, `Value`, `NameEquals`. |
| `SimdJsonArrayEnumerator` / `SimdJsonObjectEnumerator` | Struct enumerators (`foreach` without allocation), LINQ-compatible through `IEnumerable<T>`. |
| `SimdJsonReader` | Forward-only `ref struct` reader: `Read`, `TokenType` (`SimdJsonTokenType`), `Skip`, `GetUtf8String`, `GetString`, `ValueEquals`, `GetDouble`, `Get/TryGet{Int64, UInt64, Boolean}`, `NumberType`, `GetElement`, `GetArrayLength`, `GetPropertyCount`; for typed reads, `TryGet` for every supported type (`Int32`, `Single`, `Decimal`, `DateTime`, `Guid`, `TimeSpan`, Base64...) and `Fail`. |
| `SimdJsonSerializer` | Typed writes into a buffer it owns and reuses: `Serialize<T>(T)` (returns a span), `Serialize<T>(T, IBufferWriter<byte>)`, root arrays (`ReadOnlySpan<T>`, `IEnumerable<T>`), `EnsureCapacity`, `MaxDepth` (64 by default), `EscapeHtml`; static methods with one instance per thread and the default settings: `Deserialize<T>`, `TryDeserialize<T>`, `SerializeToUtf8Bytes<T>`, `SerializeToString<T>`. |
| `SimdJsonWriter` | Minified UTF-8 `ref struct` writer: `WriteStartObject`... `WritePropertyName`, `WriteString` (string, UTF-8, dates, `Guid`...), `WriteNumber`, `WriteBoolean`, `WriteNull`, `WriteBase64String`, `WriteRaw`, `Flush`, `EscapeHtml`. |
| `SimdJsonSerializableAttribute` / `ISimdJsonSerializable<TSelf>` | The attribute that asks the source generator for an implementation of the interface (static `TryReadJson` and `WriteJson`), which can also be written by hand. The generated implementation is explicit: it adds nothing to the public surface of the type, and calls internal methods that other generated types call directly. |
| `SimdJsonError` / `SimdJsonException` | Error code returned by `TryParse`, `TryMoveNext` and `TryDeserialize`; exception thrown by `Parse`, `MoveNext`, `Deserialize` and `Serialize`, which carries the code in `Error`, and for typed reads the JSON path of the value at fault in `Path`. |

Everything else is internal. The public API is listed in `src/Evariops.Formats.SimdJson/PublicAPI.*.txt`, and the build fails when it changes without them.

Conventions of the API:

- `TryParse` and `TryDeserialize` return the error code, `SimdJsonError.None` on success, as the `OperationStatus` methods of .NET do: the code says why, without an exception. `TryMoveNext` returns false at the end of a stream as on an error, and its code tells them apart.
- `SimdJsonSerializer.Serialize<T>(T)` returns a span over the serializer's own buffer, valid until its next call: copy it to keep it, or use `SerializeToUtf8Bytes`, or write into an `IBufferWriter<byte>`.
- The static methods of `SimdJsonSerializer` use the default settings; a `SimdJsonParser` or a `SimdJsonSerializer` of your own has the others (depth, HTML escaping).
- There is no `Stream` or `async` API: a document is parsed whole (the SIMD passes need all of it), so read it into memory first.

Parsing and reading allocate nothing, except the methods that return a `string` (`GetString`, `Name`, `ToJsonString`, `ToString`) and typed reads, which allocate the objects they return. Typed writes into a reused buffer allocate nothing, collections declared as interfaces and root sequences included when they hold a `List<T>`, an array or a `Dictionary` (another implementation, such as a `HashSet<T>` or a LINQ query, allocates the enumerator it gives).

### Semantics

- Strict JSON (RFC 8259). UTF-8 is fully validated. A leading UTF-8 BOM is skipped.
- Integers up to `long.MaxValue` are stored as `Int64`, larger ones up to `ulong.MaxValue` as `UInt64`, and anything beyond as `Double`. `-0` is the integer 0. Out-of-range floats (`1e400`) are rejected (`InvalidNumber`), as in simdjson. `ToJsonString` and `WriteTo` write a double whose shortest form is an integer with `.0` (`1.0`, `-0.0`, `100.0` for `1e2`), so that it parses back as a double, with its sign.
- Lone surrogates such as `\uD800` are rejected (`InvalidEscape`).
- `ParseMany` reads documents separated by whitespace or by nothing (`{"a":1}{"b":2}`, `1 2`); a document may span lines. Each document is validated as by `Parse`, but stage 1 checks the whole input first: invalid UTF-8, a control character in a string or an unclosed string anywhere fails the stream before its first document. The stream ends at the first invalid document, and `CurrentOffset` tells where that document starts, so that a caller can skip its line and parse the rest.

## Typed reads and writes

Mark a `partial` class, struct or record with `[SimdJsonSerializable]`: the source generator that ships in the package implements `ISimdJsonSerializable<T>` for it at build time, and the parser and the serializer read and write it with that code. There is no reflection and nothing is generated at run time, so it works under Native AOT and trimming.

```csharp
using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial record Tweet(long Id, string Text)
{
    public User? User { get; init; }
    public List<string>? Tags { get; set; }
    [JsonPropertyName("created_at")] public DateTime CreatedAt { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class User
{
    public required string Name { get; init; }
    public int Followers { get; set; }
}

var parser = new SimdJsonParser();                    // reusable, one per thread
Tweet tweet = parser.Deserialize<Tweet>(utf8Json)!;   // throws SimdJsonException, with the JSON path of the fault
SimdJsonError error = parser.TryDeserialize(utf8Json, out Tweet? maybe);   // no exception, for invalid JSON or a mismatch

foreach (Tweet? t in parser.DeserializeMany<Tweet>(ndjson)) { }   // NDJSON: throws at a document that does not fit (TryMoveNext reports it and goes on)

var serializer = new SimdJsonSerializer();            // owns its output buffer and reuses it
ReadOnlySpan<byte> json = serializer.Serialize(tweet);   // valid until the next call
serializer.Serialize(tweet, bufferWriter);            // or into an IBufferWriter<byte>

string text = SimdJsonSerializer.SerializeToString(tweet);   // static methods: one serializer and one parser per thread
Tweet? back = SimdJsonSerializer.Deserialize<Tweet>(utf8Json);
```

`Deserialize<T>` requires `T : ISimdJsonSerializable<T>`: a type without generated code is a compile error, not an exception at run time.

### What it supports

The rules and attributes are those of System.Text.Json, so a type works with both libraries from one set of annotations, and the System.Text.Json attributes come with the framework (no package to add):

| | Supported |
|---|---|
| Scalars | `bool`, every integer type, `float`, `double`, `decimal`, `char`, `string`, `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, `TimeSpan`, `Guid`, `Uri`, `byte[]` (Base64), enums, `Nullable<T>` of these |
| Objects | classes, structs and records marked `[SimdJsonSerializable]` (nested and recursive types included), and any type that implements `ISimdJsonSerializable<T>` by hand |
| Collections | `T[]` (jagged arrays included), `List<T>` and the interfaces it implements (`IList<T>`, `IEnumerable<T>`, `IReadOnlyList<T>`...), `Dictionary<string, T>` and its interfaces |
| Members | public properties with a public getter (written) or setter / `init` accessor (read), fields and non-public members with `[JsonInclude]`; members of base types, the type's own first (System.Text.Json's order) |
| Creation | the public parameterless constructor, else the only public constructor, or the one marked `[JsonConstructor]` (parameters matched to members by name, ignoring case, their default values when the JSON lacks them); `init` and `required` members |
| Attributes | `[JsonPropertyName]`, `[JsonIgnore]` and its conditions (`WhenWritingNull`, `WhenWritingDefault`...), `[JsonInclude]`, `[JsonRequired]`, `[JsonPropertyOrder]`, `[JsonConstructor]`, `[JsonUnmappedMemberHandling(Disallow)]`, enums as names with `[JsonConverter(typeof(JsonStringEnumConverter<T>))]` (on the enum or the member) and `[JsonStringEnumMemberName]` |
| Naming | `PropertyNamingPolicy` on the attribute (camelCase, snake_case, kebab-case: System.Text.Json's algorithms, applied at build time), or on the assembly (`[assembly: SimdJsonSerializable(...)]`) for every type in it |

The rest (custom converters, polymorphism, `[JsonExtensionData]`, `object` members, `[Flags]` enums as names, non-string dictionary keys, generic types) is a build error (`SIMDJSON001` to `SIMDJSON006`) that names the member and the reason, never a silent difference. A type with such an error still gets a generated part that throws, so that the code that uses it compiles and the build fails on that one error. `SIMDJSON007` would report a failure of the generator itself on one type, without losing the others.

### Behavior

Values convert as System.Text.Json converts them, and the tests check it value by value: numbers into every numeric type (`"1.0"` does not fit an `int`, `float` beyond its range is an infinity, `decimal` keeps its scale: `12.50` stays `12.50`), ISO 8601 dates as System.Text.Json parses them (including `T24:00`, read as the next midnight from .NET 11 on: the rule follows the runtime that runs the code, as System.Text.Json does), `Guid` in the `"D"` format, enum names ignoring case. Unknown properties are skipped, the last of duplicate properties wins, names are matched case-sensitively, `null` reads into reference types and `Nullable<T>`.

Depth: typed reads and writes stop at 64 levels of nesting by default, as in System.Text.Json (`SimdJsonParser.DeserializeMaxDepth`, `SimdJsonSerializer.MaxDepth`). The generated code calls itself once per level of a type that contains itself, where `Parse` uses no stack at any depth and keeps its own `MaxDepth` (1024). Past the limit, and on a thread short of stack whatever the limit, the read or the write fails with `SimdJsonError.DepthExceeded`: a deep document or a cycle in an object graph ends with an error that can be caught, not with a stack overflow, which ends the process.

Differences, all deliberate:

- **Escaping**: strings are escaped minimally (`"`, `\`, controls), and non-ASCII text is written as UTF-8. System.Text.Json's default also escapes non-ASCII and HTML-sensitive characters; with `JavaScriptEncoder.UnsafeRelaxedJsonEscaping` it writes the same bytes as SimdJson, except for the few characters that encoder still escapes (U+007F to U+009F, U+2028, U+2029, characters outside the BMP...). **Security**: JSON embedded in an HTML page or in a `<script>` element must not let a string end it. Set `EscapeHtml` on the serializer or the writer: it also escapes `<`, `>`, `&`, `'`, U+2028 and U+2029, as six-character escapes like System.Text.Json's, in strings, dictionary keys and the strings of elements. Property names and enum names come from the code and are written as declared.
- **Strict input**: the JSON is validated as by `Parse`: no comments or trailing commas, invalid UTF-8, numbers beyond the range of `double` (`1e400`) and lone surrogates (`\uD800`) are rejected, anywhere in the document, also in a property the type does not have (System.Text.Json skips such a value without reading it).
- **`float` midpoints**: a number exactly halfway between two `float` values, written with more digits than a `double` keeps, rounds to the even one, as `float.Parse` and exact arithmetic do; System.Text.Json reads it with `Utf8Parser`, which rounds it up (about 2,000 of 300,000 numbers drawn at such midpoints). SimdJson is the correct one here.

### Errors

`Deserialize<T>` throws `SimdJsonException`; `TryDeserialize<T>` returns the same code without throwing. For invalid JSON the code is the parser's. For valid JSON that does not fit the type, it is one of `UnexpectedType`, `NumberOutOfRange`, `InvalidValue`, `MissingRequiredProperty` or `UnknownProperty`, and `Path` says where: `The JSON number 40000 does not fit in short. Path: $.items[3].count.` The generated code reports the first error and returns at once, so a failed read costs no exception inside `TryDeserialize`, and no setter or constructor runs with a value that stands for an error.

### How it is fast

- **Reading**: the document is parsed to the tape first (SIMD, as `Parse`), then the generated code reads it with `SimdJsonReader`: per object, a loop over the properties, a `switch` on the length of each name, then on its bytes read as one integer, a typed read and an assignment. Nested generated types are called directly. Numbers come parsed from the tape; `decimal` (and `float` in the rare case where rounding the `double` again would be off) is read from the number's text, whose offset typed reads keep in the tape word (plain `Parse` does not pay for it: the tape builder takes that choice as a type argument).
- **Writing**: the names are UTF-8 literals with their separators (`,"name":`), one copy each; doubles are formatted with Ryu (the shortest digits that parse back, byte for byte as `double.TryFormat`, 2 to 2.7 times as fast).

### Performance

Against System.Text.Json's source generator (`JsonSerializerContext`), same models, same inputs in memory; AMD Ryzen 9 7950X, .NET 10.0.15, one pinned core, best of three runs of the `deserialize` and `serialize` modes (each the best of 15 rounds of 100 ms):

| Read | System.Text.Json | SimdJson | Speedup | Allocated (STJ / SimdJson) |
|---|---:|---:|---:|---:|
| twitter (647 KB, 8 classes) | 0.687 ms | 0.293 ms | 2.3x | 365 / 359 KB |
| citm_catalog (1.7 MB, dictionaries) | 2.379 ms | 0.562 ms | 4.2x | 1,057 / 902 KB |
| canada (2.2 MB, `double[][][]`) | 12.699 ms | 2.224 ms | 5.7x | 8,734 / 2,620 KB |
| 30,000 points of 3 doubles (root array) | 8.086 ms | 2.298 ms | 3.5x | 1,919 / 1,406 KB |
| 100,000 NDJSON records (D. Lemire's demo) | 44.626 ms | 16.724 ms | 2.7x | 85,100 / 36,818 KB |

| Write | System.Text.Json | SimdJson | Speedup |
|---|---:|---:|---:|
| twitter | 0.181 ms | 0.093 ms | 1.9x |
| citm_catalog | 0.283 ms | 0.154 ms | 1.8x |
| canada | 8.073 ms | 2.731 ms | 3.0x |
| 30,000 points | 6.817 ms | 2.938 ms | 2.3x |

System.Text.Json writes with relaxed escaping here (its default escaping is slower still). Both libraries write into a reused buffer and allocate nothing; reading allocates the objects, and less than System.Text.Json. The models are in `tests/Evariops.Formats.SimdJson.Tests/Serialization/ReferenceModels.cs`.

## Architecture

```
src/Evariops.Formats.SimdJson/
  SimdJsonParser.cs          entry point, buffers, kernel selection
  SimdJsonDocument.cs        tape + string buffer, generation (internal: Parse returns the root element)
  SimdJsonElement.cs         random-access reads of the tape (16 bytes, no allocation)
  SimdJsonEnumerators.cs     struct enumerators, SimdJsonProperty
  SimdJsonReader.cs          forward-only reader over the tape; the typed TryGet and Fail of generated code
  SimdJsonParser.Deserialize.cs  typed reads (Deserialize, TryDeserialize, root arrays, DeserializeMany)
  SimdJsonSerializer.cs      typed writes, the buffer they reuse, the static methods (one instance per thread)
  SimdJsonWriter.cs          minified UTF-8 writer (minimal escaping, depth limit)
  ISimdJsonSerializable.cs, SimdJsonSerializableAttribute.cs   what the source generator implements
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
    DoubleFormatter.cs       shortest double to text (Ryu), byte for byte as double.TryFormat
    RyuTables.g.cs           Ryu's 5^q tables (generated by tools/GenerateRyuTables.cs)
    Iso8601.cs               dates read and written as System.Text.Json does
    TapePath.cs              the JSON path of a tape position, for the errors of typed reads
src/Evariops.Formats.SimdJson.SourceGeneration/   the incremental source generator (netstandard2.0, Roslyn 5.0), shipped in the
                             package under analyzers/dotnet/cs: ModelBuilder (System.Text.Json's rules), Emitter
                             (the generated code), NamingPolicies, Diagnostics (SIMDJSON001-007)
```

Stage 1 is generic over `IBlockClassifier<T>` (a struct), so the JIT specializes the loop for each kernel and inlines everything. The input is never copied: only the last partial block is copied to the stack and padded with spaces.

Stage 2 first checks that the document ends with the expected closing bracket, which guarantees that every value is followed by another structural. While a container is open, its opening tape word holds the frame of the enclosing container, so no separate stack is needed. Property names have their own tape type (`k`), which makes every tape word self-describing: the forward reader needs no stack either. String lengths are stored in the tape words.

Numbers: after stage 1, three samples of 32 structurals tell whether at least one structural in six is a number. If so (with AVX-512 VBMI, or AVX2 and FMA), stage 2 records each number's tape position and input offset in the index buffer instead of parsing it, and `NumberBatch` converts them eight at a time afterwards: structure read from per-byte class masks, digits aligned with one byte permutation and summed with `pmaddubsw` / `pmaddwd`, then a correctly rounded division by a power of ten (Clinger below 2^53; above, a split mantissa, an FMA remainder and a Fast2Sum check of the rounding). `NumberBatchAvx2` does the same in 256-bit registers: two 16-byte windows per register, `vpshufb` on both halves of a 32-byte window and a blend, trailing zero counts through a float conversion, and the two-part magic-number conversion from 64-bit integers to doubles. Lanes they do not handle (exponents, more than 18 digits, values next to a rounding boundary, invalid numbers) go through the scalar parser. Documents with scattered numbers keep parsing them in place, while their bytes are in the L1 cache. So do documents with fewer than 64 structurals, without sampling: they hold at most 31 numbers, which gain 0% to 7% from a batch, while the sampling costs about 18% of a 480-byte document.

Buffer sizes (see `SimdJsonParser.Grow`): structural indices, one `uint` per input byte; tape, `min(len + 3, 2n + 2)` words where `n` is the number of structurals, sized after stage 1; strings, one byte per input byte.

## Safety

The library compiles without `AllowUnsafeBlocks` and uses only verifiable constructs: spans, array indexers, `Vector*.Create(span)`, `CopyTo(span)`, `BinaryPrimitives` and constant `ReadOnlySpan<byte>` tables. `Microsoft.CodeAnalysis.BannedApiAnalyzers` rejects `Unsafe`, `MemoryMarshal`, `CollectionsMarshal`, `NativeMemory`, `Marshal` and the unchecked `Vector*.LoadUnsafe` / `StoreUnsafe` at build time (`src/Evariops.Formats.SimdJson/BannedSymbols.txt`).

Bounds checks never fail in valid use: the buffer bounds are proven in comments, and the tests run 20,000 mutated documents through every kernel. If an invariant were ever wrong, the result would be an exception, not a memory corruption.

The code the source generator writes into user assemblies follows the same rules (the generator tests check that it holds no `unsafe` code, pointer or banned API). Its one escape hatch is `[UnsafeAccessor]`, a type-checked call that C# would refuse: an `init` accessor outside an object initializer (so that a member the JSON lacks keeps its initial value; for an `init` member of a generic base class, the accessor is declared in a generic class over the same type parameters, as .NET 10 requires) and a constructor that does not set the type's `required` members (the generated code checks them itself). It breaks encapsulation, not memory safety.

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

The CI (`.github/workflows/ci.yml`) builds and tests on Windows x64, Linux x64 and Linux ARM64 (the AdvSimd kernels), with .NET 10 and 11, and packs on Linux.

## Tests

```
dotnet test --project tests/Evariops.Formats.SimdJson.Tests -c Release -f net10.0
dotnet test --project tests/Evariops.Formats.SimdJson.Tests -c Release -f net11.0
dotnet test --project tests/Evariops.Formats.SimdJson.SourceGeneration.Tests -c Release
```

589 tests per runtime in `Evariops.Formats.SimdJson.Tests`, each run against **every kernel** the machine supports:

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

`Evariops.Formats.SimdJson.SourceGeneration.Tests` (125 tests) runs the generator through `CSharpGeneratorDriver`: every diagnostic, generated code that compiles without warnings and without unsafe code, caching of the pipeline steps across unrelated edits, and the naming policies against `JsonNamingPolicy`. `samples/Evariops.Formats.SimdJson.AotSample` checks the generated code under Native AOT (its compilation reports no trimming or AOT warning).

## Benchmarks

```
dotnet run -c Release -f net10.0 --project bench/Evariops.Formats.SimdJson.Benchmarks -- quick          # quick throughput (Stopwatch)
dotnet run -c Release -f net10.0 --project bench/Evariops.Formats.SimdJson.Benchmarks -- walk           # parse, parse + walk, parse + reader
dotnet run -c Release -f net10.0 --project bench/Evariops.Formats.SimdJson.Benchmarks -- stage1         # stage 1 only, per kernel
dotnet run -c Release -f net10.0 --project bench/Evariops.Formats.SimdJson.Benchmarks -- phases         # stage 1, tape, number batches
dotnet run -c Release -f net10.0 --project bench/Evariops.Formats.SimdJson.Benchmarks -- ndjson         # small documents (JSONBench lines)
dotnet run -c Release -f net10.0 --project bench/Evariops.Formats.SimdJson.Benchmarks -- deserialize    # typed reads against System.Text.Json
dotnet run -c Release -f net10.0 --project bench/Evariops.Formats.SimdJson.Benchmarks -- serialize      # typed writes against System.Text.Json
dotnet run -c Release -f net10.0 --project bench/Evariops.Formats.SimdJson.Benchmarks -- --filter "*ParseBenchmarks*"   # BenchmarkDotNet
dotnet run -c Release -f net10.0 --project bench/Evariops.Formats.SimdJson.Benchmarks -- --filter "*DeserializeBenchmarks*" "*SerializeBenchmarks*"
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
dotnet run -c Release -f net10.0 --project bench/Evariops.Formats.SimdJson.Benchmarks -- --filter "*ParseBenchmarks*" "*ParseAndReadBenchmarks*" --job short
```

### JSONBench load: one billion documents

[JSONBench](https://github.com/ClickHouse/ClickBench/tree/main/json) loads the Bluesky dataset (newline-delimited JSON
events, ~480 bytes each, in 1,000 gzip files of one million documents) into each database, then runs five analytical
queries. A parser runs no queries: `bench/Evariops.Formats.SimdJson.JsonBench` measures the load step only. It reads the first N files,
decompresses them, splits them into lines and parses every document (strict JSON, UTF-8 validated, root must be an
object), on every logical processor. It stores nothing: the result is the number of valid documents.

```
tools/download-bluesky.sh 1000                                     # 1,000 files, 134 GB, into .data/bluesky
dotnet run -c Release -f net11.0 --project bench/Evariops.Formats.SimdJson.JsonBench -- 1000               # 1 billion documents
dotnet run -c Release -f net11.0 --project bench/Evariops.Formats.SimdJson.JsonBench -- 1000 --crosscheck  # also validate with System.Text.Json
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

### Compressed NDJSON: D. Lemire's demo

[Parsing compressed JSON at 40 GB/s](https://lemire.me/blog/2026/10/01/parsing-compressed-json-at-40-gb-s/)
(D. Lemire, October 2026) decompresses and parses 5 million small records (812 MB of NDJSON, 160 bytes each, with
four escapes in one string), then answers a query: how many records, how many are active, and the sum of the scores of
the active records whose user has the `admin` tag. `bench/Evariops.Formats.SimdJson.CompressedNdjson` is its C++ demo
([simdjson_compressed_demo](https://github.com/simdjson/simdjson_compressed_demo)) in C#, with the same data (its
generator, ported), the same readers and the same options, on
[ManagedCompressions](https://github.com/Evariops/ManagedCompressions) (C#) for zstd and lz4 and on .NET's
zlib-ng for gzip:

- zstd and lz4: frames of 256 KiB of JSON, each cut after a newline. The file is mapped into memory; N threads take
  frames, decompress them and parse their documents (`ParseMany`).
- gzip: one stream. This thread decompresses it in chunks of 1 MiB, N threads parse them.
- Uncompressed: N threads read slices of the file.
- The time runs from the opening of the file to the last document. Throughput: bytes of decompressed NDJSON per second.

```
dotnet run -c Release -f net11.0 --project bench/Evariops.Formats.SimdJson.CompressedNdjson -- make-data .data/lemire/data.ndjson.zst 5000000
dotnet run -c Release -f net11.0 --project bench/Evariops.Formats.SimdJson.CompressedNdjson -- run --threads 32 .data/lemire/data.ndjson.zst
dotnet publish bench/Evariops.Formats.SimdJson.CompressedNdjson -c Release -f net11.0 -r linux-x64 -p:PublishAot=true -p:IlcInstructionSet=native
dotnet publish bench/Evariops.Formats.SimdJson.CompressedNdjson -c Release -f net11.0 -r linux-x64 --self-contained   # the JIT build
# the demo:         git clone https://github.com/simdjson/simdjson_compressed_demo && cd simdjson_compressed_demo
#                   CC=gcc-14 CXX=g++-14 cmake -S . -B build -DCMAKE_BUILD_TYPE=Release && cmake --build build -j
```

**Against the C++ demo, on the same machine**: WSL 2 (Ubuntu 24.04, 16 virtual processors of the Ryzen 9 7950X),
the demo at 960e878 built with GCC 14.2 (its CMake build, Release: simdjson 5.0.1, zstd 1.5.7, lz4 1.10.0, the
system's zlib 1.3) and SimdJson self-contained for linux-x64 (.NET 11.0.0, JIT), on the same files (written by the
demo's `make_data`; its zstd file is byte for byte this program's). MB/s; the demo: median of 5 runs, as its
`bench.sh`. SimdJson, first run: a new process, median of 3; warm: the best of 5 runs after the first, in the same
process. lz4 also with ManagedCompressions [#138](https://github.com/Evariops/ManagedCompressions/pull/138):

| Input | Threads | C++ demo | SimdJson, first run | SimdJson, warm |
|---|---:|---:|---:|---:|
| gzip | 1 | 1,107 | 1,082 | **1,144** |
| gzip | 1 + 4 parsing | 1,511 | 3,024 | **3,603** |
| zstd | 1 | **1,617** | 902 | 988 |
| zstd | 16 | **18,973** | 5,501 | 13,044 |
| lz4 | 1 | **1,524** | 1,025 | 1,107 |
| lz4 (#138) | 1 | **1,529** | 1,102 | 1,180 |
| lz4 | 16 | **17,759** | 6,037 | 13,656 |
| lz4 (#138) | 16 | **18,683** | 6,809 | 15,611 |
| uncompressed | 1 | **2,794** | 1,330 | 1,405 |
| uncompressed | 16 | **31,116** | 7,917 | 16,307 |
| *decompression only:* gzip | 1 | 1,716 | 4,802 | **4,897** |
| *decompression only:* zstd | 1 | **3,291** | 2,435 | 2,809 |
| *decompression only:* lz4 | 1 | 2,893 | 3,754 | **4,264** |
| *decompression only:* lz4 (#138) | 1 | 2,901 | 5,100 | **5,809** |

- **Where parsing dominates, the demo is faster**: 1.3 to 2 times on one thread, 1.2 to 1.9 times on 16 threads.
  simdjson's On-Demand API reads the three fields the query needs and skips the rest: 58 ns per record on one thread
  (from the uncompressed rate, stage 1 included). SimdJson builds the full tape of every document (every string
  unescaped, every number parsed) before the query reads it: 116 ns, of which 82 to 86 for the tape (`ndjson` mode of
  the benchmark program) and 20 to 35 for the query.
- **Where decompression dominates, SimdJson is faster**: .NET's zlib-ng inflates this gzip file 2.9 times as fast as
  zlib, and ManagedCompressions decodes these lz4 frames 1.5 to 2 times as fast as the demo's lz4frame (whose frames of
  256 KiB have blocks of up to 4 MiB: it decodes them into its own buffer, then copies). libzstd decodes the zstd
  frames 1.17 times as fast as ManagedCompressions here, and that gap belongs to Linux. With the decoders alone, in one
  process (libzstd 1.5.7 through NativeCompressions, as ManagedCompressions' own benchmarks; every frame decoded into
  the same buffer), ManagedCompressions runs at 0.82 to 0.85 times libzstd under WSL (JIT), on these frames with or
  without their checksum, or on 211 MB of the same JSON in one frame. On Windows, same machine, it runs at 0.97 to
  1.00 times libzstd under the JIT: the parity its README reports for x64 (1.01 to 1.10 times, on silesia.tar, under
  Windows). Under Native AOT, 1.01 times without the checksum, 0.91 with it: System.IO.Hashing's XXH64 hashes 12 GB/s
  under Native AOT, 20 under the JIT, where a loop of its own hashes 21 under both
  ([#139](https://github.com/Evariops/ManagedCompressions/pull/139), opened from this work: 0.91 to 1.00 times).
- The published figures of the demo come from a two-socket Intel Xeon Gold 6548N (64 cores, 128 threads, GCC 14):
  about 1.1 GB/s on one thread with gzip, zstd or lz4, 2.5 GB/s for gzip with parsing threads, 40 GB/s (zstd) and
  34 GB/s (lz4) on 64 threads. Uncompressed, its [results](https://github.com/lemire/Code-used-on-Daniel-Lemire-s-blog/tree/master/2026/09/jsonstream)
  give 1.8 GB/s on one thread, 13.4 on 8, 24.5 on 16, 41.4 on 32 and 51.8 on 64. On one thread of the 7950X, the
  demo is as fast with gzip, 1.4 to 1.5 times as fast with zstd and lz4.

**Windows, JIT and Native AOT**: Windows 11, .NET 11.0.0, all 32 threads available, this program's files (`make-data`:
the same NDJSON and zstd file; lz4 from ManagedCompressions' encoder, gzip from zlib-ng at level 6). GB/s; Native AOT:
first run, median of 3:

| Input | Threads | JIT, first run | JIT, warm | Native AOT |
|---|---:|---:|---:|---:|
| gzip | 1 | 0.92 | 1.09 | 0.96 |
| zstd | 1 | 0.83 | 0.93 | 0.84 |
| lz4 | 1 | 0.90 | 1.04 | 0.87 |
| lz4 (#138) | 1 | 0.92 | 1.11 | 0.98 |
| uncompressed | 1 | 1.05 | 1.26 | 1.09 |
| gzip | 1 + 4 parsing | 2.68 | 4.48 | 4.31 |
| zstd | 16 | 3.26 | 10.8 | 9.1 |
| zstd | 32 | 2.87 | 13.7 | 11.3 |
| lz4 | 16 | 3.87 | 10.4 | 8.4 |
| lz4 | 32 | 3.91 | 13.3 | 10.5 |
| lz4 (#138) | 32 | 3.72 | 14.2 | 11.6 |
| uncompressed | 32 | 2.62 | 4.55 | 3.98 |

- In a new process the JIT starts in tier 0 and compiles the hot methods again in the background, with dynamic PGO:
  with 32 threads, the first run takes 4 to 5 times as long as the next ones (zstd: 283 ms, then 59 ms).
  `TieredCompilation=0` brings it to 124 ms; ReadyToRun (with the AVX-512 instruction sets) does not help (338 ms,
  194 ms without PGO). Native AOT is the fastest first run (72 ms) but stays 10% to 20% slower than the warm JIT,
  which has PGO.
- The benchmark sets `OptimizationPreference=Speed` for Native AOT (on one thread: lz4 decoding 525 to 264 ms, zstd
  405 to 305 ms, parsing 612 to 548 ms) and, for the JIT, a call counting delay of 0
  (`System.Runtime.TieredCompilation.CallCountingDelayMs`; first run on one thread, zstd: 1,193 to 984 ms).
- With 32 threads, the uncompressed file is slower than the compressed ones: its 812 MB are read through `ReadFile`
  (copies from the page cache), against 61 MB of zstd frames mapped into memory. Under WSL, `pread` keeps up. Windows
  serves the file's pages at about 5 GB/s, whatever the threads: read, 4.8 to 5.1 GB/s from 8 threads on (WSL shut
  down); mapped (`--map`), 3.5 to 4.5. Loaded into memory before the clock starts (`--in-memory`), the same slices
  parse at 1.43 GB/s on one thread, 10.5 on 8, 17.8 on 16 and 17.7 on 32: the second thread of each core adds nothing.
  Pinned one thread per core: 10.0 to 10.5 GB/s on 8 cores (one CCD, or four on each), 18.3 to 19.2 on the 16; four
  cores with two threads each, 6.6.
- ManagedCompressions [#138](https://github.com/Evariops/ManagedCompressions/pull/138), opened from this work: an XXH32
  of its own (under Native AOT, System.IO.Hashing's calls a function for each 16 bytes) and the content checksum
  computed while blocks decode. lz4 frames decode 1.4 times faster under the JIT, 1.8 (`OptimizationPreference=Speed`)
  to 3.9 times faster under Native AOT.
- Each run is a no-GC region; parsing allocates nothing per document anyway.

## Known limitations

- **ARM64 is tested in CI only**: the AdvSimd paths (table lookup, movemask through pairwise additions, PMULL, `ExtractVector128`) run on the ARM64 runner of the CI, and nowhere else so far. On x64, the 128-bit kernel is tested through SSSE3. SIMD digit parsing is x86-only (SWAR fallback elsewhere).
- `vpcompressb` index extraction needs AVX-512 VBMI2 (Zen 4 and later, Ice Lake and later). Other CPUs use the scalar extraction. So does the decoding of a block's short escapes at once (`\n`, `\"`...); other CPUs decode them one at a time.
- Number batches need AVX2 and FMA (AVX-512 VBMI, DQ and CD for the 512-bit version). Without them (SSE-only x64, ARM64) numbers are parsed one at a time.
- No lazy *On-Demand* parsing (in the style of `ondemand::parser`): documents are always fully parsed to the tape, then read through elements, the forward reader or the generated code.
- Maximum input size: `int.MaxValue / 2` bytes (~1 GiB).
- The parser is not thread-safe (like `simdjson::dom::parser`), and neither is the serializer: use one of each per thread, or the static methods of `SimdJsonSerializer`.
- Typed reads and writes cover the subset described in [What it supports](#what-it-supports): no custom converters, polymorphism, extension data, `object` members, `[Flags]` enums as names, non-string dictionary keys or generic types (each is a build error). Root collections need an element type with generated code (`DeserializeArray<Tweet>`, not `Deserialize<List<int>>`). `Stream` and `async` APIs are not provided: read the input into memory first.
- `decimal` is exact (with its scale) through `Deserialize`, which keeps the text of the numbers; a reader from `SimdJsonElement.CreateReader` has no text and reads a non-integer `decimal` from the shortest form of its `double`.
- Naming policies are applied at build time, with the casing rules of the runtime that hosts the compiler (.NET Framework inside Visual Studio, .NET in the CLI), where System.Text.Json applies them at run time. ASCII names come out the same everywhere; a letter added to Unicode recently could be cased differently.

## Credits

- simdjson ([repository](https://github.com/simdjson/simdjson), MIT): G. Langdale, D. Lemire, *Parsing Gigabytes of JSON per Second*, VLDB Journal 28(6), 2019.
- UTF-8 validation: J. Keiser, D. Lemire, *Validating UTF-8 In Less Than One Instruction Per Byte*, 2021.
- Numbers: D. Lemire, *Number Parsing at a Gigabyte per Second*, 2021. N. Mushtak, D. Lemire, *Fast Number Parsing Without Fallback*, 2023.
- Data: [JSONTestSuite](https://github.com/nst/JSONTestSuite) (MIT), [simdjson-data](https://github.com/simdjson/simdjson-data).
- Double formatting: U. Adams, *Ryū: fast float-to-string conversion*, PLDI 2018 ([ryu](https://github.com/ulfjack/ryu), Apache-2.0 or BSL-1.0).
- Naming policies and ISO 8601 dates follow [System.Text.Json](https://github.com/dotnet/runtime) (MIT).

## License

MIT (see [LICENSE](LICENSE)). The code ported from simdjson, Ryu and System.Text.Json is credited [above](#credits).
