# Evariops.Formats.SimdJson.AspNetCore

ASP.NET Core with [Evariops.Formats.SimdJson](https://github.com/Evariops/Evariops.Formats/blob/main/src/Evariops.Formats.SimdJson/README.md): request bodies read and responses written by SimdJson, in minimal APIs and MVC controllers, for the types that have its generated code. System.Text.Json keeps everything else, `ProblemDetails` included.

Behind Kestrel, on 4 cores of an AMD Ryzen 9 7950X, an endpoint serves more requests than with System.Text.Json's source generator: 11 to 37 % more for request bodies of 200 bytes to 2 KB, 7 to 28 % for responses of that size, and 62 to 105 % more from 200 KB on, where a request costs about half the CPU time ([the figures](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/performance.md#behind-kestrel)).

## Requirements

.NET 10 or .NET 11, and Evariops.Formats.SimdJson, which comes with this package.

```sh
dotnet add package Evariops.Formats.SimdJson.AspNetCore
```

## Minimal APIs

A `SimdJsonBody<T>` parameter reads the body as `[FromBody] T` does, and `SimdJsonResults` writes the response as `TypedResults` does:

```csharp
using Evariops.Formats.SimdJson.AspNetCore;

app.MapPost("/orders", (SimdJsonBody<Order> body) =>
{
    Order order = body.Value!;
    return SimdJsonResults.Json(order, StatusCodes.Status201Created);
});

app.MapGet("/orders", (OrderStore store) => SimdJsonResults.Array(store.All()));   // IEnumerable<T> or IAsyncEnumerable<T>
```

`Order` is a type marked `[SimdJsonSerializable]` ([how](https://github.com/Evariops/Evariops.Formats/blob/main/src/Evariops.Formats.SimdJson/README.md#typed-reads-and-writes)). OpenAPI sees the JSON body and the responses with their types.

It works under Native AOT, with one more word on the model. There, ASP.NET Core writes the code of the endpoints with a source generator of its own, which does not see what SimdJson's generator adds: name the interface on the type, and SimdJson's generator still writes its members.

```csharp
[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Order : ISimdJsonSerializable<Order>   // for Native AOT
{
    public long Id { get; set; }
    public List<Line>? Lines { get; set; }
}
```

What happens to a request:

- **A body that is not JSON** (its `Content-Type`) is answered 415, and **JSON that does not fit the type** 400, as with System.Text.Json. The message names the JSON path of the value at fault (`$.lines[3].quantity`), and no exception is thrown inside the parser for it.
- **The whole body is read first**, then parsed in one go: SimdJson finds the structure of a document with SIMD instructions over all of it. The server's limit on the size of a body applies (Kestrel's `MaxRequestBodySize`, 30 MB by default, or `[RequestSizeLimit]`). While it reads a body, SimdJson takes about ten times its size: keep the limit to what your endpoints need.
- **Parsers are kept for the next requests** in a pool shared by the process, within 128 MiB for all of them, so that steady traffic allocates no parser buffers: only the objects it reads.

What happens to a response: `Json` writes the value straight into Kestrel's memory, whole, then sends it, which suits responses up to a few megabytes. `Array` sends every 64 KB as it writes, so that a long sequence holds little memory and the client starts reading early.

## Bulk uploads: newline-delimited JSON

For large uploads, newline-delimited JSON (NDJSON, JSON Lines) is read as it arrives, and the body is never held whole: the lines received so far are parsed together, in one SIMD pass.

```csharp
app.MapPost("/events", async (HttpRequest request, EventStore store) =>
{
    await foreach (Event e in request.ReadSimdJsonLinesAsync<Event>(cancellationToken: request.HttpContext.RequestAborted))
    {
        store.Add(e);
    }
    return Results.NoContent();
});
```

A line that does not read is answered 400; a line longer than `maxLineBytes` (1 MiB by default) 413.

## Handlers that work on the HttpContext

```csharp
Order? order = await request.ReadFromSimdJsonAsync<Order>(cancellationToken);
await response.WriteAsSimdJsonAsync(order, cancellationToken);
await response.WriteAsSimdJsonArrayAsync(orders, cancellationToken);   // IAsyncEnumerable<T>, sent as it goes
```

## MVC controllers

```csharp
builder.Services.AddControllers().AddSimdJsonFormatters();
```

Actions whose body or result type has SimdJson's code are read and written by SimdJson; the other types go on to System.Text.Json. A body that does not read leaves its error in the model state under its JSON path, as System.Text.Json's formatter does, and `[ApiController]` answers 400. MVC hands the types over at run time, so the formatters make SimdJson's generic methods for them then: they need dynamic code, which Native AOT does not have. Under Native AOT, use minimal APIs.

## Differences from System.Text.Json

The output is the same JSON, with the differences that [SimdJson's README](https://github.com/Evariops/Evariops.Formats/blob/main/src/Evariops.Formats.SimdJson/README.md#where-it-differs-from-systemtextjson) lists. The one that matters most for an API: ASP.NET Core reads JSON with the web defaults, which match property names ignoring case and read numbers written as strings. SimdJson matches names exactly and reads numbers as numbers, so a client that sends `{"Quantity":"2"}` to a model whose property is `quantity` gets a different answer. Check what your clients send before you switch an endpoint.

## API at a glance

| Type | What it does |
|:--|:--|
| `SimdJsonBody<T>` | A minimal API parameter that reads the request body as a `T`: `Value`. |
| `SimdJsonResults` | `Json(value, statusCode)` and `Array(values)`: responses written by SimdJson, as `SimdJsonResult<T>` and `SimdJsonArrayResult<T>`. |
| `SimdJsonHttpExtensions` | `ReadFromSimdJsonAsync<T>`, `ReadSimdJsonLinesAsync<T>` on `HttpRequest`; `WriteAsSimdJsonAsync<T>`, `WriteAsSimdJsonArrayAsync<T>` on `HttpResponse`. |
| `SimdJsonMvcBuilderExtensions` | `AddSimdJsonFormatters()`, for MVC controllers. |

## License

MIT (see [LICENSE](https://github.com/Evariops/Evariops.Formats/blob/main/LICENSE)).
