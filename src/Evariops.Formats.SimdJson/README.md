# Evariops.Formats.SimdJson

SimdJson is a SIMD JSON parser for .NET 10 and .NET 11 that implements the algorithms of [simdjson](https://github.com/simdjson/simdjson) (Langdale & Lemire). The API is built entirely on `Span<T>`, parsing allocates nothing once the buffers are sized, and the library is **100% verifiable code**: no `unsafe`, no pointers, no `Unsafe` or `MemoryMarshal`.

This is an independent C# implementation of the published algorithms. It is not affiliated with or endorsed by the simdjson project.

- **SIMD stage 1**: indexes structural characters and validates UTF-8 in a single pass, with four kernels: AVX-512, AVX2, 128-bit (NEON on ARM64, SSSE3 on x64) and scalar. The kernel is chosen at startup from the CPU's capabilities; the runtime switches turn kernels off (`DOTNET_EnableAVX512=0` falls back to AVX2, `DOTNET_EnableAVX2=0` to 128-bit, `DOTNET_EnableHWIntrinsic=0` to scalar). With AVX-512 VBMI2, the structural indices are extracted with `vpcompressb`.
- **Stage 2**: builds a *tape* of 64-bit words (simdjson's DOM) with an iterative state machine, without recursion.
- **Numbers**: Clinger's fast path, then Eisel-Lemire with an exactly generated 128-bit table. Digits are converted with branch-free SIMD, with an exact fallback for more than 19 significant digits.
- **Zero allocation**: the parser owns its buffers and reuses them. Tests check that parsing, a full walk and a forward read of the reference files allocate nothing (`GC.GetAllocatedBytesForCurrentThread`).
- **Memory safety**: every buffer access is bounds-checked. A bug or a misuse (such as reading a document while another thread parses with the same parser) can throw or return wrong data, but never touches memory outside the parser's buffers. See [Safety](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/architecture.md#safety).
- **Typed reads and writes**: `parser.Deserialize<T>()` and `serializer.Serialize<T>()` for types marked `[SimdJsonSerializable]`, with code generated at build time (no reflection, Native AOT compatible), the System.Text.Json attributes and rules, 2.3 to 5.7 times as fast as System.Text.Json's source generator when reading, 1.8 to 3 times when writing. See [Typed reads and writes](#typed-reads-and-writes).

## Requirements

.NET 10 or .NET 11. The library has no native part and no dependency: it runs wherever .NET runs, with SIMD kernels on
x64 (AVX-512, AVX2, SSSE3) and ARM64 (NEON) and a scalar kernel elsewhere. The source generator of typed reads and
writes ships in the package.

```sh
dotnet add package Evariops.Formats.SimdJson
```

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
| `SimdJsonParser` | `Parse` / `TryParse(ReadOnlySpan<byte>)`, which return the root `SimdJsonElement`, `ParseMany(ReadOnlySpan<byte>)`, `EnsureCapacity`, `MaxDepth` (1024 by default). Typed reads: `Deserialize<T>`, `TryDeserialize<T>`, `DeserializeArray<T>`, `DeserializeList<T>`, `DeserializeMany<T>`, `DeserializeMaxDepth` (64 by default). Both depths are constructor arguments. |
| `SimdJsonDocumentStream` | The documents of `ParseMany`, a `ref struct` enumerated with `foreach`: `MoveNext` (throws `SimdJsonException` at the first invalid document), `TryMoveNext(out SimdJsonError)`, `Current`, `CurrentOffset` (where the current, or invalid, document starts). `SimdJsonDocumentStream<T>`: the same for `DeserializeMany<T>`. |
| `SimdJsonElement` | `ValueKind`, `NumberType`, `Get/TryGet{Boolean, Int32, Int64, UInt64, Double}`, `GetUtf8String`, `TryCopyString(Span<char>)`, `ValueEquals(ReadOnlySpan<byte>/<char>)`, `[int]`, `[ReadOnlySpan<byte>]` and `[ReadOnlySpan<char>]` indexers, `TryGetProperty`, `EnumerateArray`, `EnumerateObject`, `AtPointer`, `CreateReader`, `WriteTo(IBufferWriter<byte>)` and `WriteTo(ref SimdJsonWriter)`, `ToJsonString`. |
| `SimdJsonProperty` | `Utf8Name`, `Name`, `Value`, `NameEquals`. |
| `SimdJsonArrayEnumerator` / `SimdJsonObjectEnumerator` | Struct enumerators (`foreach` without allocation), LINQ-compatible through `IEnumerable<T>`. `foreach` starts from the first item whatever `MoveNext` did before, and a `default` enumerator is empty, as with `JsonElement`. |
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

## Performance

On one core of an AMD Ryzen 9 7950X, parsing runs at 1.9 to 6.5 GB/s on the reference files, 16% to 82% faster than
simdjson 4.6.11 (C++) measured the same way. Typed reads are 2.3 to 5.7 times as fast as System.Text.Json's source
generator, typed writes 1.8 to 3 times. Every figure, the method and how to reproduce them:
[docs/simdjson/performance.md](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/performance.md).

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

## Documentation

- [How it works](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/architecture.md): stage 1, the tape, numbers and strings, how typed reads and
  writes are fast, and why the library is memory-safe.
- [Performance](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/performance.md): every benchmark, against simdjson and System.Text.Json, and how to
  run them.
- [Tests](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/testing.md): what the tests check, and the data they read.

## Credits

- simdjson ([repository](https://github.com/simdjson/simdjson), MIT): G. Langdale, D. Lemire, *Parsing Gigabytes of JSON per Second*, VLDB Journal 28(6), 2019.
- UTF-8 validation: J. Keiser, D. Lemire, *Validating UTF-8 In Less Than One Instruction Per Byte*, 2021.
- Numbers: D. Lemire, *Number Parsing at a Gigabyte per Second*, 2021. N. Mushtak, D. Lemire, *Fast Number Parsing Without Fallback*, 2023.
- Data: [JSONTestSuite](https://github.com/nst/JSONTestSuite) (MIT), [simdjson-data](https://github.com/simdjson/simdjson-data).
- Double formatting: U. Adams, *Ryū: fast float-to-string conversion*, PLDI 2018 ([ryu](https://github.com/ulfjack/ryu), Apache-2.0 or BSL-1.0).
- Naming policies and ISO 8601 dates follow [System.Text.Json](https://github.com/dotnet/runtime) (MIT).

## License

MIT (see [LICENSE](https://github.com/Evariops/Evariops.Formats/blob/main/LICENSE)). The code ported from simdjson, Ryu and System.Text.Json is credited
[above](#credits).
