using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Evariops.Formats.SimdJson.AspNetCore.Tests;

public class MinimalApiTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static StringContent Json(string json, string mediaType = "application/json") => new(json, Encoding.UTF8, mediaType);

    private static string OrderJson(int lines)
        => "{\"id\":7,\"customer\":\"ada\",\"lines\":[" + string.Join(',', Enumerable.Range(0, lines).Select(i => $"{{\"product\":\"p{i}\",\"quantity\":{i}}}")) + "]}";

    private static Task<Server> StartAsync(long? maxRequestBodySize = null) => Server.StartAsync(app =>
    {
        app.MapPost("/orders", (SimdJsonBody<Order> body) => SimdJsonResults.Json(body.Value, StatusCodes.Status201Created));
        app.MapPost("/count", async (HttpRequest request) =>
        {
            Order? order = await request.ReadFromSimdJsonAsync<Order>(request.HttpContext.RequestAborted);
            return Results.Text(order!.Lines!.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        });
        app.MapPost("/lines", async (HttpRequest request) =>
        {
            int count = 0;
            long sum = 0;
            await foreach (Line line in request.ReadSimdJsonLinesAsync<Line>(maxLineBytes: 4096, request.HttpContext.RequestAborted))
            {
                count++;
                sum += line.Quantity;
            }
            return Results.Text($"{count} {sum}");
        });
        app.MapGet("/orders/{count:int}", (int count) => SimdJsonResults.Array(Enumerable.Range(0, count).Select(i => new Order { Id = i, Customer = "c" + i })));
        app.MapGet("/stream/{count:int}", (int count) => SimdJsonResults.Array(Orders(count)));
        app.MapGet("/written", async (HttpResponse response) => await response.WriteAsSimdJsonAsync(new Order { Id = 1 }, response.HttpContext.RequestAborted));
    }, maxRequestBodySize: maxRequestBodySize);

    private static async IAsyncEnumerable<Order> Orders(int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (i % 100 == 0)
            {
                await Task.Yield();
            }
            yield return new Order { Id = i, Customer = "c" + i };
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20_000)]   // about 600 KB: a body in many pieces
    public async Task A_body_binds_and_the_result_is_written(int lines)
    {
        await using Server server = await StartAsync();
        using HttpResponseMessage response = await server.Client.PostAsync("/orders", Json(OrderJson(lines)), Cancel);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(OrderJson(lines), await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task Invalid_json_is_a_400_and_another_media_type_a_415()
    {
        await using Server server = await StartAsync();
        using HttpResponseMessage invalid = await server.Client.PostAsync("/orders", Json("""{"id":"seven"}"""), Cancel);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using HttpResponseMessage broken = await server.Client.PostAsync("/orders", Json("""{"id":7,"""), Cancel);
        Assert.Equal(HttpStatusCode.BadRequest, broken.StatusCode);
        using HttpResponseMessage text = await server.Client.PostAsync("/orders", Json("{}", "text/plain"), Cancel);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, text.StatusCode);

        // The server keeps working, and its parsers too.
        using HttpResponseMessage valid = await server.Client.PostAsync("/orders", Json(OrderJson(3)), Cancel);
        Assert.Equal(HttpStatusCode.Created, valid.StatusCode);
    }

    [Fact]
    public async Task The_servers_body_size_limit_holds()
    {
        await using Server server = await StartAsync(maxRequestBodySize: 10_000);
        using HttpResponseMessage response = await server.Client.PostAsync("/orders", Json(OrderJson(1000)), Cancel);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task A_handler_reads_the_body_itself()
    {
        await using Server server = await StartAsync();
        using HttpResponseMessage response = await server.Client.PostAsync("/count", Json(OrderJson(42)), Cancel);
        Assert.Equal("42", await response.Content.ReadAsStringAsync(Cancel));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(100_000)]
    public async Task Lines_are_read_as_they_arrive(int count)
    {
        await using Server server = await StartAsync();
        var body = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            body.Append($$"""{"product":"p","quantity":{{i % 10}}}""").Append(i % 2 == 0 ? "\n" : "\r\n");
        }
        using HttpResponseMessage response = await server.Client.PostAsync("/lines", Json(body.ToString(), "application/x-ndjson"), Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"{count} {Enumerable.Range(0, count).Sum(i => i % 10)}", await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task An_invalid_line_is_a_400_and_a_line_too_long_a_413()
    {
        await using Server server = await StartAsync();
        using HttpResponseMessage invalid = await server.Client.PostAsync("/lines", Json("{\"quantity\":1}\n{\"quantity\":\"x\"}\n", "application/x-ndjson"), Cancel);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using HttpResponseMessage tooLong = await server.Client.PostAsync("/lines", Json("\"" + new string('a', 100_000) + "\"", "application/x-ndjson"), Cancel);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLong.StatusCode);
    }

    [Theory]
    [InlineData("/orders/0")]
    [InlineData("/orders/3")]
    [InlineData("/orders/20000")]
    [InlineData("/stream/0")]
    [InlineData("/stream/20000")]
    public async Task Sequences_are_written_as_arrays(string path)
    {
        int count = int.Parse(path[(path.LastIndexOf('/') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        await using Server server = await StartAsync();
        byte[] body = await server.Client.GetByteArrayAsync(path, Cancel);
        Order?[] orders = new SimdJsonParser().DeserializeArray<Order>(body)!;
        Assert.Equal(count, orders.Length);
        if (count > 0)
        {
            Assert.Equal("c" + (count - 1), orders[^1]!.Customer);
        }
    }

    [Fact]
    public async Task A_response_is_written_by_the_extension()
    {
        await using Server server = await StartAsync();
        using HttpResponseMessage response = await server.Client.GetAsync("/written", Cancel);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("""{"id":1,"customer":null,"lines":null}""", await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task OpenAPI_sees_the_body_and_the_responses()
    {
        await using Server server = await StartAsync();
        RouteEndpoint[] endpoints = server.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToArray();

        RouteEndpoint post = endpoints.Single(e => e.RoutePattern.RawText == "/orders" && e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains("POST"));
        IAcceptsMetadata accepts = post.Metadata.GetMetadata<IAcceptsMetadata>()!;
        Assert.Equal(typeof(Order), accepts.RequestType);
        Assert.Contains("application/json", accepts.ContentTypes);
        IProducesResponseTypeMetadata produces = post.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().Single(m => m.Type == typeof(Order));
        Assert.Contains("application/json", produces.ContentTypes);

        RouteEndpoint list = endpoints.Single(e => e.RoutePattern.RawText == "/orders/{count:int}");
        Assert.Contains(list.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>(), m => m.Type == typeof(Order[]));
    }
}
