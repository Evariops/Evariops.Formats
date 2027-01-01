# Evariops.Formats.SimdJson

A JSON parser for .NET 10 and .NET 11, built on the algorithms of [simdjson](https://github.com/simdjson/simdjson), with typed reads and writes generated at build time.

- **Fast.** On one core of an AMD Ryzen 9 7950X, it parses simdjson's reference files at 2.1 to 8.3 GB/s, and reads every value 1.5 to 5.9 times as fast as System.Text.Json's `JsonDocument`. Typed reads run 2.3 to 4.9 times as fast as System.Text.Json's source generator, typed writes 1.9 to 2.4 times ([performance](#performance)).
- **No allocation.** The parser owns its buffers and reuses them. Once they have grown to the largest document, parsing and reading allocate nothing.
- **Memory-safe.** The library is verifiable C#: no `unsafe`, no pointers, no `Unsafe`, and `MemoryMarshal` in one place, to see a span of `char` as a span of `ushort` of the same length. A bug or a misuse can throw or return wrong data, but never read or write memory outside the parser's buffers.
- **System.Text.Json's rules.** Typed reads and writes use the System.Text.Json attributes you already know, convert values as it does, and work under trimming and Native AOT.

SimdJson is an independent C# implementation of the published algorithms. It is not affiliated with or endorsed by the simdjson project.

## Requirements

.NET 10 or .NET 11. The package has no dependency and no native code, so it runs wherever .NET runs. On x64 it uses AVX-512, AVX2 or SSSE3, on ARM64 NEON, and a scalar version of the same algorithms on any other processor. The source generator ships in the package.

```sh
dotnet add package Evariops.Formats.SimdJson
```

## Reading a document

```csharp
using Evariops.Formats.SimdJson;

var parser = new SimdJsonParser();                 // keep it and reuse it, one operation at a time
SimdJsonElement root = parser.Parse(utf8Json);     // a ReadOnlySpan<byte> in, the root value out

long id = root["user"u8]["id"u8].GetInt64();       // UTF-8 keys: no conversion
string name = root["user"]["name"].GetString();    // string keys work too, compared without allocating
ReadOnlySpan<byte> text = root["text"u8].GetUtf8String();   // the unescaped string, not copied

foreach (SimdJsonElement item in root["items"u8].EnumerateArray())
{
    double price = item["price"u8].GetDouble();
}

foreach (SimdJsonProperty property in root.EnumerateObject())
{
    Console.WriteLine($"{property.Name}: {property.Value.ValueKind}");
}

SimdJsonElement first = root.AtPointer("/statuses/0/id"u8);   // JSON Pointer (RFC 6901)
```

`parser.EnsureCapacity(bytes)` sizes the buffers ahead of the first document, if you know how large documents get. Elements and enumerators are structs, and enumerating allocates nothing.

### Visiting every value

To go through a whole document, `SimdJsonReader` is the fastest way: it reads the values in order, like `Utf8JsonReader`, and can skip what you do not need.

```csharp
SimdJsonReader reader = root.CreateReader();   // any element can read its own value this way
while (reader.Read())
{
    switch (reader.TokenType)
    {
        case SimdJsonTokenType.PropertyName when reader.ValueEquals("debug"u8):
            reader.Skip();                     // skips the property's value, however large
            break;
        case SimdJsonTokenType.Number:
            double n = reader.GetDouble();
            break;
    }
}
```

### Many documents in one input

Newline-delimited JSON, JSON Lines and concatenated documents go through `ParseMany`. The SIMD pass runs once over the whole input, then each document is parsed as the loop reaches it.

```csharp
foreach (SimdJsonElement document in parser.ParseMany(utf8Lines))
{
    long score = document["score"u8].GetInt64();   // valid until the next document
}
```

Documents may be separated by whitespace or by nothing at all (`{"a":1}{"b":2}`), and a document may span several lines. The stream ends at the first invalid document, where the loop throws `SimdJsonException`. Calling `TryMoveNext` yourself gets the error code instead, and `CurrentOffset` says where the invalid document starts: skip its line and call `ParseMany` again on the rest. (`foreach` works on a copy of the stream, a struct, so the `CurrentOffset` of your own does not move: to stop and go on, call `MoveNext` or `TryMoveNext`.) Stage 1 checks the whole input before the first document, though: invalid UTF-8, a control character in a string or an unclosed string anywhere fails the stream before it starts.

#### On several cores

When the input is large and each document is on one line, `SimdJsonLines` cuts it at its newlines and reads the blocks side by side:

```csharp
// The values in their order, while the next ones are read ahead.
await foreach (Tweet? tweet in SimdJsonLines.DeserializeAsync<Tweet>(utf8Lines)) { }

// Or on the tasks that read them: in no order, several at a time, and faster.
await SimdJsonLines.ForEachAsync<Tweet>(utf8Lines, tweet => Handle(tweet));
await SimdJsonLines.ForEachElementAsync(utf8Lines, element => Handle(element));   // valid until it returns
```

Each takes the number of tasks, one per processor by default, and a `CancellationToken`. When a line cannot be read, the exception has its number, and the lines before it are read first. On 4 virtual processors, 64 MiB of orders are read 3.4 to 3.9 times as fast as with `DeserializeMany`, and 2.7 to 3 times in order. A server that already has a request per core gains nothing from it.

### Without exceptions

```csharp
SimdJsonError error = parser.TryParse(utf8Json, out SimdJsonElement root);
if (error != SimdJsonError.None)
{
    Console.WriteLine(error);   // SimdJsonError.InvalidUtf8, for instance; root is then default
}
```

`TryParse` and `TryDeserialize` return an error code where `Parse` and `Deserialize` throw `SimdJsonException`, as the `OperationStatus` methods of .NET do: the code says why, without an exception. When you need the message and the JSON path too, `TryDeserialize` has an overload that gives the exception without throwing it ([when a read fails](#when-a-read-fails)). `TryMoveNext` returns false at the end of a stream and on an error, and its code tells them apart.

### How long values live

An element reads the parser's buffers, and **the next parse overwrites them**, successful or not; with `ParseMany`, the next document does. So:

- an element, an enumerator or a reader from an earlier parse throws `InvalidOperationException` instead of reading another document's values; so does one from before an `EnsureCapacity` that had to replace the buffers;
- a `ReadOnlySpan<byte>` you get from the parser, a string or a property name, points into its buffers: copy it to keep it past the next parse;
- a parser is not thread-safe: use one for each operation in progress, from a pool for instance.

### How much memory a parser keeps

A parser keeps its buffers at the size of the largest document it has read: about 10 bytes per byte of that document for JSON of short objects, 13 at most, and up to one more once it has run `ParseMany`. The buffers grow by half at least, so that documents each a little larger than the last do not allocate every time: after such a sequence, a parser holds up to half more than that. `RetainedBytes` gives the exact figure.

A parser that reads one large document then many small ones keeps the large one's buffers. If you keep parsers in a pool, compare `RetainedBytes` with your own cap after each use and drop a parser above it: the next one starts small.

```csharp
SimdJsonParser parser = pool.Rent();
try
{
    // ... parse, read ...
}
finally
{
    if (parser.RetainedBytes <= 4 << 20)
    {
        pool.Return(parser);            // kept for the next caller, on any thread
    }
}
```

[The recipes](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/recipes.md#keeping-parsers) have such a pool, with a budget for all its parsers together. Do not keep a parser in a thread-static field: after an `await`, a method may go on with another thread.

### What the parser accepts

SimdJson reads strict JSON (RFC 8259): no comments, no trailing commas. It validates all of the UTF-8, and skips a leading byte order mark. A lone surrogate such as `\uD800` is refused (`InvalidEscape`).

Integers up to `long.MaxValue` are stored as `Int64`, larger ones up to `ulong.MaxValue` as `UInt64`, anything beyond as `Double`; `-0` is the integer 0. A number beyond the range of `double`, such as `1e400`, is refused (`InvalidNumber`), as simdjson does. When `ToJsonString` and `WriteTo` write a value back, a double whose shortest form is an integer gets a `.0` (`1.0`, `-0.0`, `100.0` for `1e2`), so that it parses back as a double, with its sign.

An object may have two properties with one name, as the RFC allows: `TryGetProperty`, `GetProperty` and the indexer give the **first**, `EnumerateObject` and the reader both, and typed reads keep the **last**, as System.Text.Json does everywhere. If you check a document through its elements and then read it into a type, the two can see different values: check the object you have read instead.

Documents can nest 1,024 levels deep by default (`MaxDepth`, a constructor argument). Parsing uses no stack at any depth.

## Typed reads and writes

Mark a `partial` class, struct or record with `[SimdJsonSerializable]`. At build time, the source generator writes the code that reads and writes it: no reflection, nothing generated at run time, so it works under trimming and Native AOT.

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
```

Reading goes through the parser, writing through a serializer. Both keep their buffers from one call to the next:

```csharp
var parser = new SimdJsonParser();
Tweet tweet = parser.Deserialize<Tweet>(utf8Json)!;

var serializer = new SimdJsonSerializer();
ReadOnlySpan<byte> json = serializer.Serialize(tweet);   // the serializer's own buffer: valid until its next call
serializer.Serialize(tweet, bufferWriter);               // or into an IBufferWriter<byte>

foreach (Tweet? t in parser.DeserializeMany<Tweet>(ndjson)) { }   // one per line
```

With `DeserializeMany<T>`, a document that does not fit the type stops the loop with an exception, but not the stream: `TryMoveNext` reports it and reads the next one. Invalid JSON ends the stream, as with `ParseMany`.

For occasional calls, the static methods of `SimdJsonSerializer` keep parsers and serializers for you, in a pool that every thread shares:

```csharp
string text = SimdJsonSerializer.SerializeToString(tweet);
Tweet? back = SimdJsonSerializer.Deserialize<Tweet>(utf8Json);
```

The parsers of documents above 16 KB may hold 64 MiB together, about ten times the size of the documents read at the same time. A call that finds no room there builds a new parser: to read documents of several megabytes often, keep parsers of your own.

`Deserialize<T>` requires `T : ISimdJsonSerializable<T>`, so a type without generated code is a compile error rather than an exception at run time.

### What it supports

The rules and attributes are System.Text.Json's, so one set of annotations serves both libraries. The attributes come with .NET: there is no package to add.

| | Supported |
|:--|:--|
| Scalars | `bool`, every integer type, `float`, `double`, `decimal`, `char`, `string`, `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, `TimeSpan`, `Guid`, `Uri`, `byte[]` as Base64, enums, and `Nullable<T>` of these |
| Objects | classes, structs and records marked `[SimdJsonSerializable]`, nested or recursive, generic or not, and any type that implements `ISimdJsonSerializable<T>` by hand |
| Collections | arrays, jagged ones included; `List<T>` and the interfaces it implements (`IList<T>`, `IEnumerable<T>`, `IReadOnlyList<T>`...); `Dictionary<string, T>` and its interfaces |
| Members | public properties, written if they have a public getter and read if they have a setter or an `init` accessor; fields and non-public members marked `[JsonInclude]`; members of base types, after the type's own, in System.Text.Json's order. A member that hides one of a base type (`new`, `override`) is settled as System.Text.Json settles it: a private one hides nothing, and two that have different JSON names are both written |
| Construction | the public parameterless constructor, or else the only public one, or the one marked `[JsonConstructor]`, whose parameters match members by name, ignoring case, and take their default value when the JSON lacks them; `init` and `required` members |
| Attributes | `[JsonPropertyName]`, `[JsonIgnore]` and its conditions, `[JsonInclude]`, `[JsonRequired]`, `[JsonPropertyOrder]`, `[JsonConstructor]`, `[JsonUnmappedMemberHandling(Disallow)]`, enums as names with `[JsonConverter(typeof(JsonStringEnumConverter<T>))]` and `[JsonStringEnumMemberName]` |
| Naming | camelCase, snake_case and kebab-case, with System.Text.Json's algorithms, set on the type or for a whole assembly (`[assembly: SimdJsonSerializable(...)]`) |
| Of its own | `[SimdJsonRepeated]` and `[SimdJsonSkippable]`: [below](#large-objects-kept-in-memory) |

A generic type reads and writes the members of its type parameters with the code of the type arguments, so each parameter used by a member needs the constraint that says it has such code:

```csharp
[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Page<T> where T : ISimdJsonSerializable<T>
{
    public List<T>? Items { get; set; }
    public string? Next { get; set; }
}

Page<Tweet>? page = parser.Deserialize<Page<Tweet>>(utf8Json);
```

Anything else is a build error that names the member and the reason, never a silent difference: custom converters, on a member, a type or an enum (a class derived from `JsonStringEnumConverter` is one), polymorphism, unions, `[JsonExtensionData]`, `object` members, `[Flags]` enums as names, dictionary keys other than strings, type parameters without that constraint, and types nested in a generic type (`SIMDJSON001` to `SIMDJSON006`). So is any other attribute of System.Text.Json, such as those .NET 11 adds: `[JsonNamingPolicy]`, `[JsonIgnore]` on a type, `[JsonUnion]`. And so is a declaration that System.Text.Json itself refuses at run time, such as a required member marked `[JsonIgnore]`. Polymorphism takes a few lines by hand: [the recipes](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/recipes.md#polymorphic-types) show how. A type with such an error still gets generated code, which throws, so that the code using it compiles and the build reports that one error. `SIMDJSON007` reports a failure of the generator itself on one type, without losing the others.

### Large objects kept in memory

A cache that holds thousands of objects pays for what they have in common and for what nobody reads. Two attributes, which System.Text.Json ignores, spare both:

```csharp
[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Machine
{
    public string? Id { get; set; }
    [SimdJsonRepeated] public string? Region { get; set; }                        // a few regions, thousands of machines
    [SimdJsonRepeated] public Dictionary<string, string>? Labels { get; set; }    // keys and values
    [SimdJsonSkippable] public List<Change>? History { get; set; }                // large, and seldom read
}

var parser = new SimdJsonParser { SkipSkippableMembers = true };                  // History stays null
```

- **`[SimdJsonRepeated]`** gives the same `string` for the same text, for a `string`, a collection of strings, or the keys and strings of a dictionary. The strings come from a table that the whole process shares: the last ones read, 4,096 at most, ASCII only, up to 128 characters. Do not mark a member that may hold a secret, which would stay in memory, nor one whose values are all different, such as an identifier: it would gain nothing, and push the others out. It saves memory, not time: finding a string costs about as much as creating it, so it gains nothing for objects dropped right after they are read.
- **`[SimdJsonSkippable]`** changes nothing until a parser is created with `SkipSkippableMembers`. That parser reads the object as if the JSON did not have the member: the member keeps its initial value, or a constructor parameter its default one. The JSON is still validated. A `required` member cannot be skipped: that is a build error.

A member whose shape you do not know can also be [kept as its text](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/recipes.md#raw-values), and read later or passed on as it came.

### How values convert

As System.Text.Json converts them, and the tests check it value by value. A number fits a numeric type or is refused: `1.0` does not fit an `int`, a `float` beyond its range becomes an infinity, a `decimal` keeps its scale (`12.50` stays `12.50`). Dates are ISO 8601 as System.Text.Json reads them, `T24:00` included, which reads as the next midnight from .NET 11 on: the rule follows the runtime that runs your code, as it does in System.Text.Json. `Guid` uses the `"D"` format, and enum names are matched ignoring case. An enum value that has several names is written with the first one declared; System.Text.Json may choose another one in an enum of more than 16 members that are not declared in the order of their values.

Unknown properties are skipped, the last of duplicate properties wins, names match case-sensitively, and `null` reads into reference types and `Nullable<T>`.

Typed reads and writes stop at 64 levels of nesting by default, as System.Text.Json does (`SimdJsonParser.DeserializeMaxDepth`, `SimdJsonSerializer.MaxDepth`). The generated code calls itself once per level of a type that contains itself, so past the limit, or on a thread short of stack whatever the limit, the call fails with `SimdJsonError.DepthExceeded`. A deep document or a cycle in an object graph ends with an error you can catch, not with a stack overflow, which would end the process.

### Where it differs from System.Text.Json

Four differences, all deliberate:

- **Escaping.** SimdJson escapes the minimum: `"`, `\` and control characters. It writes other text as UTF-8. That is what System.Text.Json writes with `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`, but for the few characters that encoder still escapes (U+007F to U+009F, U+2028, U+2029, characters outside the BMP...). System.Text.Json's default also escapes non-ASCII and HTML-sensitive characters.

  If your JSON ends up in an HTML page or a `<script>` element, a string must not be able to end it: set `EscapeHtml` on the serializer or the writer. It then escapes `<`, `>`, `&`, `'`, U+2028 and U+2029 too, as six-character escapes like System.Text.Json's, in strings, dictionary keys and the strings of elements. Property names and enum names come from your code and are written as declared.
- **Strict input.** The JSON is validated as `Parse` validates it, everywhere in the document, including in a property the type does not have, which System.Text.Json skips without reading. So comments, trailing commas, invalid UTF-8, numbers beyond the range of `double` and lone surrogates are refused.
- **`float` rounding.** A number exactly halfway between two `float` values, written with more digits than a `double` keeps, rounds to the even one, as `float.Parse` and exact arithmetic do. System.Text.Json reads it through `Utf8Parser`, which rounds it up. This concerns about 2,000 of 300,000 numbers drawn at such midpoints, and SimdJson is the correct one.
- **`double` rounding.** The same goes for a `double`: a number exactly halfway between two of them and followed by zeros, such as `10000000000000001.00000`, rounds to the even one, `10000000000000000`, as `double.Parse` does. System.Text.Json reads `10000000000000002`.

### When a read fails

`Deserialize<T>` throws `SimdJsonException`, and `TryDeserialize<T>` returns the same code without throwing. A second overload of `TryDeserialize<T>` also gives that exception as an `out` parameter, with its message and its path, without throwing it: that is the one for input that is often invalid, such as request bodies from anyone. `TryDeserializeArray<T>` and `TryDeserializeList<T>` have both forms. For invalid JSON, the code is the parser's. For valid JSON that does not fit the type, it is one of `UnexpectedType`, `NumberOutOfRange`, `InvalidValue`, `MissingRequiredProperty` or `UnknownProperty`, and the exception's `Path` says where:

```
The JSON number 40000 does not fit in short. Path: $.items[3].count.
```

The generated code stops at the first error. A failed read inside `TryDeserialize` costs no exception, and no setter or constructor ever runs with a value that stands for an error.

### Allocations

Typed reads allocate the objects they return, less the strings that [`[SimdJsonRepeated]`](#large-objects-kept-in-memory) finds again, and nothing else, except for a `List<T>` or a dictionary of objects: its length is not known before it is read, so it grows as one that you fill yourself. Typed writes into a reused buffer allocate nothing, including collections declared as interfaces and root sequences, as long as they hold a `List<T>`, an array or a `Dictionary`; another implementation, such as a `HashSet<T>` or a LINQ query, allocates the enumerator it hands out. Elsewhere, only the methods that return a `string` allocate: `GetString`, `Name`, `ToJsonString` and `ToString`.

## Performance

On one core of an AMD Ryzen 9 7950X, under Linux:

- **Parsing** runs at 2.1 to 8.3 GB/s on simdjson's reference files; parsing and reading every value, 1.5 to 5.9 times as fast as `JsonDocument`. Against simdjson itself, built with GCC, SimdJson is 12 to 44 % faster on the files made mostly of numbers, which it converts eight at a time with AVX-512, and level to 23 % slower on the others.
- **Typed reads** run 2.3 to 4.9 times as fast as System.Text.Json's source generator, and allocate less.
- **Typed writes** run 1.9 to 2.4 times as fast.

On an Apple M4 Pro, whose vectors have 128 bits, parsing runs at 2.0 to 6.7 GB/s, level with simdjson to 53 % faster depending on the file. Typed reads run 3.8 to 6.3 times as fast as System.Text.Json's source generator, typed writes 2.1 to 8.6 times.

Every figure, how it was measured, and how to run the benchmarks: [docs/simdjson/performance.md](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/performance.md).

## API at a glance

| Type | What it does |
|:--|:--|
| `SimdJsonParser` | Parses: `Parse`, `TryParse`, `ParseMany`, `EnsureCapacity`, `RetainedBytes`, `MaxDepth` (1,024 by default). Reads typed values: `Deserialize<T>`, `DeserializeArray<T>` and `DeserializeList<T>`, each with its `Try` forms, `DeserializeMany<T>`, `DeserializeMaxDepth` (64 by default), `SkipSkippableMembers`. Both depths are constructor arguments. |
| `SimdJsonElement` | A value of the document: `ValueKind`, `NumberType`, `GetInt64` and the other getters with their `TryGet` forms, `GetUtf8String`, `TryCopyString`, `ValueEquals`, indexers by position and by name, `TryGetProperty`, `EnumerateArray`, `EnumerateObject`, `AtPointer`, `CreateReader`, `WriteTo`, `ToJsonString`. |
| `ISimdJsonItemOrder` | The order in which `WriteTo` writes the items of arrays, when it is not that of the document. |
| `SimdJsonProperty` | A property: `Utf8Name`, `Name`, `Value`, `NameEquals`. |
| `SimdJsonArrayEnumerator`, `SimdJsonObjectEnumerator` | Struct enumerators that also implement `IEnumerable<T>`, for LINQ. `foreach` starts from the first item whatever `MoveNext` did before, and a `default` enumerator is empty, as with `JsonElement`. |
| `SimdJsonDocumentStream`, `SimdJsonDocumentStream<T>` | The documents of `ParseMany` and `DeserializeMany<T>`: `MoveNext`, `TryMoveNext`, `Current`, `CurrentOffset`. |
| `SimdJsonLines` | One document per line, on several cores: `DeserializeAsync<T>`, in order, `ForEachAsync<T>` and `ForEachElementAsync`. |
| `SimdJsonReader` | The forward-only reader: `Read`, `TokenType`, `Skip`, `GetUtf8String`, `GetString`, `ValueEquals`, the number and Boolean getters, `GetElement`, `GetArrayLength`, `GetPropertyCount`; for hand-written typed reads, `ReadProperty`, `ReadElement`, `TryReadValue<T>`, `TryReadNumbers<T>`, `TryReadRawValue`, `GetCountHint`, `GrowList<T>`, `GrowArray<T>`, a `TryGet` for every supported type and `Fail`; what the generated code calls for the two attributes, `ReadRepeatedProperty`, `TryGetRepeatedString` and `SkipSkippableMembers`. |
| `SimdJsonSerializer` | Writes typed values into a buffer it owns and reuses: `Serialize<T>`, into its buffer or an `IBufferWriter<byte>`, root arrays and sequences, `EnsureCapacity`, `MaxDepth` (64), `EscapeHtml`. Its static methods share a pool of instances with the default settings: `Deserialize<T>`, `TryDeserialize<T>`, `SerializeToUtf8Bytes<T>`, `SerializeToString<T>`. |
| `SimdJsonWriter` | A writer of minified UTF-8: `WriteStartObject`, `WritePropertyName`, `WriteString`, `WriteNumber`, `WriteNumbers<T>`, `WriteNumberArrays`, `WriteBoolean`, `WriteNull`, `WriteBase64String`, `WriteRaw`, `Flush`, `EscapeHtml`. |
| `SimdJsonSerializableAttribute`, `ISimdJsonSerializable<TSelf>` | The attribute asks the generator to implement the interface, whose two static methods, `TryReadJson` and `WriteJson`, can also be written by hand. A hand-written read that goes through its value once, in order, may say so with `ReadsWithoutTape`, and the types that hold it are then read faster. The generated implementation is explicit and adds nothing to the public surface of your type. |
| `SimdJsonRepeatedAttribute`, `SimdJsonSkippableAttribute` | Members whose strings come again and again, and members that a parser may skip ([above](#large-objects-kept-in-memory)). |
| `SimdJsonError`, `SimdJsonException` | The error codes, and the exception that carries one in `Error`, with the JSON path of the value at fault in `Path` for typed reads. |

Everything else is internal. The public API is listed in `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt`, and the build fails when it changes without them.

No method reads from a `Stream`: the SIMD passes need the whole document, so read it into memory first. The methods of `SimdJsonLines` are asynchronous for their tasks, and read from memory too.

## Limitations

- **ARM64 has 128-bit vectors.** Stage 1, strings and numbers have NEON code of their own, tested on CI's ARM64 runner and, [for the most part](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/architecture.md#typed-reads-and-writes), measured on an Apple M4 Pro. Numbers are converted one at a time: there are no batches. SVE is not used: Apple's processors do not offer it to .NET.
- **Some speedups need recent x64 processors.** Extracting structural positions with `vpcompressb`, decoding a block's short escapes at once, and transcoding all text beyond ASCII with the widest vectors need AVX-512 VBMI2: Zen 4 and later, Ice Lake and later. Number batches need AVX2 and FMA, and AVX-512 VBMI, DQ and CD for the 512-bit version. Without them, the same work is done one item at a time.
- **No On-Demand API.** simdjson's `ondemand::parser` reads only the values you ask for. SimdJson always checks the whole document: `Parse` writes all of it to the tape, and typed reads, which mostly do without the tape, still check the values they skip.
- **Documents up to about 1 GiB** (`int.MaxValue / 2` bytes).
- **One parser, and one serializer, for each operation in progress**, as with `simdjson::dom::parser`, or the static methods of `SimdJsonSerializer`, which any thread can call.
- **Typed reads and writes cover a subset** of System.Text.Json, described in [What it supports](#what-it-supports). Root collections need an element type with generated code: `DeserializeArray<Tweet>`, not `Deserialize<List<int>>`.
- **`decimal` keeps its exact value through `Deserialize`**, which reads the number's text. A reader created with `SimdJsonElement.CreateReader` has no text, and reads a non-integer `decimal` from the shortest form of its `double`; its `TryReadRawValue` gives the value written again, as `WriteTo` does.
- **Naming policies are applied at build time**, with the casing rules of the runtime that hosts the compiler: .NET Framework inside Visual Studio, .NET on the command line. System.Text.Json applies them at run time. ASCII names come out the same everywhere; a letter added to Unicode recently could be cased differently.

## Documentation

| Where | What you find |
|:--|:--|
| [Recipes](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/recipes.md) | which entry point for which job, keeping parsers, request bodies and streams, responses, errors, polymorphism |
| [How it works](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/architecture.md) | the two passes over the input, the tape, numbers and strings, the generated code, and why it is memory-safe |
| [Performance](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/performance.md) | every benchmark, against simdjson, System.Text.Json, ClickHouse and DataFusion, and how to run them |
| [How it is tested](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/testing.md) | what the tests compare SimdJson with, what CI runs, and the data they read |
| [Contributing](https://github.com/Evariops/Evariops.Formats/blob/main/CONTRIBUTING.md) | building, testing, pull requests and releases |
| [Security](https://github.com/Evariops/Evariops.Formats/blob/main/SECURITY.md) | how to report a vulnerability, and what counts as one |

## Credits

- simdjson ([repository](https://github.com/simdjson/simdjson), MIT): G. Langdale and D. Lemire, *Parsing Gigabytes of JSON per Second*, VLDB Journal 28(6), 2019.
- UTF-8 validation: J. Keiser and D. Lemire, *Validating UTF-8 In Less Than One Instruction Per Byte*, 2021.
- Numbers: D. Lemire, *Number Parsing at a Gigabyte per Second*, 2021; N. Mushtak and D. Lemire, *Fast Number Parsing Without Fallback*, 2023.
- Double formatting: U. Adams, *Ryū: fast float-to-string conversion*, PLDI 2018 ([ryu](https://github.com/ulfjack/ryu), Apache-2.0 or BSL-1.0).
- Naming policies and ISO 8601 dates follow [System.Text.Json](https://github.com/dotnet/runtime) (MIT).
- Test data: [JSONTestSuite](https://github.com/nst/JSONTestSuite) (MIT) and [simdjson-data](https://github.com/simdjson/simdjson-data).

## License

MIT (see [LICENSE](https://github.com/Evariops/Evariops.Formats/blob/main/LICENSE)). The code ported from simdjson, Ryu and System.Text.Json is credited [above](#credits).
