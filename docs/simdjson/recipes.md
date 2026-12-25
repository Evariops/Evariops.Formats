# SimdJson recipes

This page shows how to get the most out of SimdJson in the situations that come up most: reading a request body or a stream, writing a response, keeping parsers, handling errors and polymorphic types. Each recipe is a short piece of code in [samples/Evariops.Formats.SimdJson.Recipes](../../samples/Evariops.Formats.SimdJson.Recipes), which CI compiles and runs, so you can copy it as it is.

## Which entry point

| You have | Use | Why |
|:--|:--|:--|
| a document now and then | `SimdJsonSerializer.Deserialize<T>`, `SerializeToUtf8Bytes<T>` | parsers and serializers kept for you, in a pool that every thread shares |
| large documents, read often | a `SimdJsonParser` you keep, or a [pool](#keeping-parsers) | the static methods keep 64 MiB of parsers for them, about ten times the size of the documents read at the same time |
| a document to explore, or two to compare | `parser.Parse`, then `SimdJsonElement` | random access: indexers, `TryGetProperty`, `AtPointer` |
| a whole document to visit once | `element.CreateReader()` | the fastest way through every value |
| many documents, one per line | `parser.ParseMany`, `parser.DeserializeMany<T>` | one SIMD pass over all of them |
| many megabytes of them, and idle cores | `SimdJsonLines.ForEachAsync<T>`, or `DeserializeAsync<T>` to keep the order | the lines are read in blocks, side by side |
| a body or a stream that arrives in pieces | [the recipes below](#reading-a-body) | the parser needs the whole document: the waiting happens first |

## Keeping parsers

A parser keeps its buffers at the size of the largest document it has read, about ten times that size ([up to twice that in the worst case](architecture.md#stage-2-and-the-tape)). That is what makes it fast on the next document, and what makes a rare large document expensive to keep. `SimdJsonParser.RetainedBytes` says how much a parser holds: keep parsers only within a budget of your own.

[SimdJsonParserPool](../../samples/Evariops.Formats.SimdJson.Recipes/Recipes/SimdJsonParserPool.cs) is a pool of a few parsers that any thread can rent, with a budget for all of them together, 128 MiB by default. A budget rather than a cap per parser keeps a few large parsers when large documents come often, and drops them when too many come at once:

```csharp
SimdJsonParser parser = SimdJsonParserPool.Shared.Rent();
try
{
    Order? order = parser.Deserialize<Order>(utf8Json);
}
finally
{
    SimdJsonParserPool.Shared.Return(parser);   // kept if it fits in the pool's budget, dropped otherwise
}
```

A document is valid until its parser parses again. To keep two documents at once, to compare them for instance, rent two parsers.

## Reading a body

With ASP.NET Core, [Evariops.Formats.SimdJson.AspNetCore](../../src/Evariops.Formats.SimdJson.AspNetCore/README.md) does all of what follows for you, in minimal APIs and MVC. The recipes show how, for other hosts or to adapt them.

SimdJson finds the structure of a document with SIMD instructions over all of it, so it needs the whole document in memory. With an ASP.NET Core request or any `Stream`, wait for the whole body first, then parse it in one go. [JsonBodies.ReadAsync](../../samples/Evariops.Formats.SimdJson.Recipes/Recipes/JsonBodies.cs) does it over a `PipeReader`:

```csharp
Order? order = await JsonBodies.ReadAsync<Order>(request.BodyReader, maxBytes: 8 << 20, cancellationToken);

// Any stream: a response of HttpClient, a file...
Order? fromStream = await JsonBodies.ReadAsync<Order>(PipeReader.Create(stream), maxBytes: 8 << 20, cancellationToken);
```

It asks the pipe to keep everything until the body ends, then parses the body in place when it lies in one piece of memory, or copies it into a pooled buffer when it does not. The cap matters: a parser takes about ten times the body's size.

## Reading a stream of lines

Newline-delimited JSON can be read as it arrives. [NdjsonStreams.ReadAsync](../../samples/Evariops.Formats.SimdJson.Recipes/Recipes/NdjsonStreams.cs) cuts what it has received at the last newline, reads all the complete lines with one `DeserializeMany` call, and keeps the rest for the next read:

```csharp
await foreach (Event e in NdjsonStreams.ReadAsync<Event>(PipeReader.Create(stream), cancellationToken: cancellationToken))
{
    Handle(e);
}
```

The values of each batch are built before the next `yield`: the stream of `DeserializeMany` is a `ref struct`, which cannot live across a `yield` or an `await`.

Most of the recipe is there for one thing: a network cuts its input anywhere, and the caller must not see where. So the limit on the length of a line holds for every line, not only for the one still coming; a value written over two lines is refused even when both came together; and when a line is at fault, the values before it are given first, then the exception, with the number of the line. SimdJson checks the whole input before its first document, so that part reads the lines one by one, from the first it could not read.

## Writing a body

`SimdJsonWriter` writes into any `IBufferWriter<byte>`, and a `PipeWriter` is one, so a response is written straight into Kestrel's memory. [JsonBodies.WriteAsync](../../samples/Evariops.Formats.SimdJson.Recipes/Recipes/JsonBodies.cs) is four lines:

```csharp
var writer = new SimdJsonWriter(response.BodyWriter);
T.WriteJson(ref writer, value);
writer.Flush();
await response.BodyWriter.FlushAsync(cancellationToken);
```

The whole value is written before anything is sent, which suits responses up to a few megabytes. For a long sequence, `JsonBodies.WriteArrayAsync` writes one item at a time and sends what it has every 64 KB, or as soon as the next item makes it wait, so the memory a response holds stays small and the client gets each item early. The writer is a `ref struct` too: it cannot live across the `await`, so there is one per item.

A pipe does not take bytes back. When a value fails to write, because one of its properties throws, its first bytes may be in the response already: abort the connection (`HttpContext.Abort()`) rather than let an error page follow them.

Do not hold the span that `SimdJsonSerializer.Serialize` returns across an `await` either: it is the serializer's buffer, which its next call overwrites.

## When a read fails

`Deserialize<T>` throws a `SimdJsonException` whose `Error` says what went wrong and whose `Path` says where (`$.items[3].id`). When a failure is rare, as with the responses of a known API, catch it once and wrap it: that costs nothing when the read succeeds, and the error comes from the same parse. [ReadErrors.Read](../../samples/Evariops.Formats.SimdJson.Recipes/Recipes/ReadErrors.cs) does that.

When failures are common, as with request bodies from anyone, do not throw at all: `parser.TryDeserialize(utf8Json, out T? value, out SimdJsonException? exception)` gives the same exception, with its path, without throwing it. It costs an object instead of the unwinding of the stack, and nothing when the read succeeds.

`TryDeserialize<T>` without that parameter returns the code alone, and does not work the path out: use it to try one type and then another.

## Polymorphic types

The generator does not handle polymorphism, but a base type can do it by hand in a few lines, and leave the rest to the generated code of its derived types. [Shapes.cs](../../samples/Evariops.Formats.SimdJson.Recipes/Recipes/Shapes.cs) reads a `kind` property to choose between `Circle` and `Rectangle`:

```csharp
if (!reader.GetElement().TryGetProperty("kind"u8, out SimdJsonElement kind))
{
    return reader.Fail(SimdJsonError.MissingRequiredProperty, "Shape.kind");
}
if (kind.ValueEquals("circle"u8))
{
    return Read<Circle>(ref reader, out value);   // Circle's generated code, on the same reader
}
```

`GetElement` looks at the whole object without moving the reader, so `kind` can come anywhere in it. Each derived type writes its `kind` itself, as a read-only property that comes first. A `List<Shape>` member of a generated type then works with no more code.

## Raw values

A member whose shape the model does not know can be kept as JSON, and passed on or read later. [RawValue.cs](../../samples/Evariops.Formats.SimdJson.Recipes/Recipes/RawValue.cs) copies its text with `TryReadRawValue` and writes it back with `WriteRaw`:

```csharp
if (!reader.TryReadRawValue(out ReadOnlySpan<byte> json))
{
    value = null;
    return false;               // not valid JSON: the parser says why
}
value = new RawValue(json.ToArray());
```

The text is the document's own, byte for byte: whitespace, escapes, and numbers as they were written (`0.10`, `1e2`, more digits than a `double` keeps). It has been validated like the rest. It points into the input, so copy it to keep it.

A value kept this way does not send the types that hold it back to the tape, as `GetElement` does: the type says so with `ReadsWithoutTape`. The one case without the text is a reader made by `SimdJsonElement.CreateReader`, which knows the parsed values only: it writes them again, without whitespace and with the shortest form of each number.
