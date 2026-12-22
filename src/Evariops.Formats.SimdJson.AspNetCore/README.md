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
    return SimdJsonResults.Created($"/orders/{order.Id}", order);
});

app.MapGet("/orders/latest", (OrderStore store) => SimdJsonResults.Json(store.Latest()));
app.MapGet("/orders", (OrderStore store) => SimdJsonResults.Array(store.All()));   // IEnumerable<T> or IAsyncEnumerable<T>
```

`Order` is a type marked `[SimdJsonSerializable]` ([how](https://github.com/Evariops/Evariops.Formats/blob/main/src/Evariops.Formats.SimdJson/README.md#typed-reads-and-writes)). OpenAPI sees the JSON body and the responses with their types and status: 200 for `Json` and `Array`, 201 for `Created`. `Json` takes another status code, `Json(order, 202)`, but OpenAPI reads the types and not the calls: add `.Produces<Order>(202)` to the endpoint for it.

In a handler's tests, `new SimdJsonBody<Order>(order)` stands for the request.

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
- **A body in another charset than UTF-8**, `charset=utf-16` for instance, is transcoded first, as System.Text.Json does; a charset .NET does not know is answered 415.
- **The whole body is read first**, then parsed in one go: SimdJson finds the structure of a document with SIMD instructions over all of it. The server's limit on the size of a body applies (Kestrel's `MaxRequestBodySize`, 30 MB by default). While it reads a body, SimdJson takes about ten times its size, and up to thirteen times for arrays of small numbers: a few bodies of 30 MB at once take more than a gigabyte. Give each endpoint the limit it needs, with `[RequestSizeLimit(1 << 20)]` on an MVC action or `.WithMetadata(new RequestSizeLimitAttribute(1 << 20))` on a minimal API.
- **Parsers are kept for the next requests** in a pool shared by the process, within 128 MiB for all of them, so that steady traffic allocates no parser buffers: only the objects it reads. A parser that does not fit in the budget is dropped after its request, and its buffers are allocated again for the next one: that is the case of every body above about 10 MB, and of smaller ones when many come at once. If they are your ordinary traffic, raise the budget when the application starts, `SimdJsonRequestParsers.MaxRetainedBytes = 1L << 30;`, and look at `SimdJsonRequestParsers.RetainedBytes` to see what the pool holds.
- **What a body held stays in memory for a while**, in the pool's parsers and in the array pool of .NET, neither of which clears its buffers, until another request overwrites it. That is usual in .NET, and nothing reads it there; but if a memory dump of your application must not hold the secrets it receives, set the budget to 0 and read those bodies another way.

What happens to a response: `Json` writes the value straight into Kestrel's memory, whole, then sends it, which suits responses up to a few megabytes. `Array` sends every 64 KB as it writes, so that a long sequence holds little memory and the client starts reading early; an `IAsyncEnumerable<T>` is also sent whenever its next item is not there yet, so that a slow source reaches the client item by item.

When a value fails to write, because one of its properties throws for instance, your exception handler answers as usual if nothing is in the response yet: in practice, during the first 4 KB or so. After that, the connection is aborted, and the client gets a broken response rather than the start of the JSON followed by the error.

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

A line that does not read is answered 400; a line longer than `maxLineBytes` (1 MiB by default) 413. The message has the number of the line, and the handler gets the values of all the lines before it first, however the network has cut the body: a handler that keeps what it has read can say where to start again. To answer something else than the bare status, catch `BadHttpRequestException` around the loop. Each value stands on one line.

## Handlers that work on the HttpContext

```csharp
Order? order = await request.ReadFromSimdJsonAsync<Order>(cancellationToken);
await response.WriteAsSimdJsonAsync(order, cancellationToken);
await response.WriteAsSimdJsonArrayAsync(orders, cancellationToken);   // IEnumerable<T> or IAsyncEnumerable<T>, sent as it goes
```

## MVC controllers

```csharp
builder.Services.AddControllers().AddSimdJsonFormatters();
```

Actions whose body or result type has SimdJson's code are read and written by SimdJson, alone or in a sequence: `Order`, but also `Order[]`, `List<Order>` and the interfaces it implements, and for results any `IEnumerable<Order>` or `IAsyncEnumerable<Order>`. The other types go on to System.Text.Json.

That includes the types that hold a model without having SimdJson's code, such as `Dictionary<string, Order>` or a `Page<Order>` of yours. System.Text.Json knows nothing of `[SimdJsonSerializable(PropertyNamingPolicy = ...)]`: it writes the same `Order` with the names of its own options, camelCase in ASP.NET Core. Either give the wrapper its own `[SimdJsonSerializable]`, or keep one naming policy on both sides.

A result is written as what it is, as System.Text.Json's formatter does: an action that declares `ActionResult<Person>` and returns an `Employee` writes an `Employee`, if that type has code, and a `Person` otherwise. A base type whose code you write by hand, to [tell its derived types apart](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/recipes.md#polymorphic-types), writes them all itself.

A body that does not read leaves its error in the model state under its JSON path, as System.Text.Json's formatter does, and `[ApiController]` answers 400. MVC hands the types over at run time, so the formatters make SimdJson's generic methods for them then: they need dynamic code, which Native AOT does not have. Under Native AOT, use minimal APIs.

## Differences from System.Text.Json

The output is the same JSON, with the differences that [SimdJson's README](https://github.com/Evariops/Evariops.Formats/blob/main/src/Evariops.Formats.SimdJson/README.md#where-it-differs-from-systemtextjson) lists. The one that matters most for an API: ASP.NET Core reads JSON with the web defaults, which match property names ignoring case and read numbers written as strings. SimdJson matches names exactly and reads numbers as numbers, so a client that sends `{"Quantity":"2"}` to a model whose property is `quantity` gets a different answer. Check what your clients send before you switch an endpoint. Responses are always UTF-8: MVC's `Accept-Charset` is not read.

## API at a glance

| Type | What it does |
|:--|:--|
| `SimdJsonBody<T>` | A minimal API parameter that reads the request body as a `T`: `Value`. Its constructor is for tests. |
| `SimdJsonResults` | `Json(value, statusCode)`, `Created(uri, value)` and `Array(values)`: responses written by SimdJson, as `SimdJsonResult<T>`, `SimdJsonCreatedResult<T>` and `SimdJsonArrayResult<T>`. |
| `SimdJsonHttpExtensions` | `ReadFromSimdJsonAsync<T>`, `ReadSimdJsonLinesAsync<T>` on `HttpRequest`; `WriteAsSimdJsonAsync<T>`, `WriteAsSimdJsonArrayAsync<T>` on `HttpResponse`. |
| `SimdJsonMvcBuilderExtensions` | `AddSimdJsonFormatters()`, for MVC controllers. |
| `SimdJsonRequestParsers` | The parsers kept between requests: `MaxRetainedBytes` sets their budget, `RetainedBytes` says what they hold. |

## License

MIT (see [LICENSE](https://github.com/Evariops/Evariops.Formats/blob/main/LICENSE)).
