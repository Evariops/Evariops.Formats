using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Evariops.Formats.SimdJson.AspNetCore.Tests;

/// <summary>What the client gets while a response is written, and when it cannot be written to its end.</summary>
public class ResponseTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async IAsyncEnumerable<Fragile?> Later(IEnumerable<Fragile?> items)
    {
        foreach (Fragile? item in items)
        {
            await Task.Yield();
            yield return item;
        }
    }

    /// <summary>An item of <paramref name="size"/> bytes that fails after them.</summary>
    private static Fragile Failing(int size) => new() { Text = new string('a', size), Fails = true };

    private static IEnumerable<Fragile> FailingAfter(int count)
    {
        for (int i = 0; i < count; i++)
        {
            yield return new Fragile { Text = new string('a', 1000) };
        }
        throw new InvalidOperationException("the source fails");
    }

    private static Task<Server> StartAsync() => Server.StartAsync(app =>
    {
        app.UseExceptionHandler(errors => errors.Run(context => context.Response.WriteAsync("{\"error\":true}")));
        app.MapGet("/json/{size:int}", (int size) => SimdJsonResults.Json(Failing(size)));
        app.MapGet("/written/{size:int}", (HttpResponse response, int size) => response.WriteAsSimdJsonAsync(Failing(size)));
        app.MapGet("/array/{size:int}", (int size) => SimdJsonResults.Array(new[] { Failing(size) }));
        app.MapGet("/stream/{size:int}", (int size) => SimdJsonResults.Array(Later([Failing(size)])));
        app.MapGet("/source/{count:int}", (int count) => SimdJsonResults.Array(FailingAfter(count)));
        app.MapGet("/latersource/{count:int}", (int count) => SimdJsonResults.Array(Later(FailingAfter(count))));
        app.MapGet("/fine", () => SimdJsonResults.Json(new Fragile { Text = "a" }));
    });

    [Theory]
    [InlineData("/json/10")]
    [InlineData("/written/10")]
    [InlineData("/array/10")]
    [InlineData("/stream/10")]
    [InlineData("/source/0")]
    [InlineData("/latersource/0")]
    public async Task A_failure_before_anything_is_in_the_response_is_answered_by_the_handler(string path)
    {
        await using Server server = await StartAsync();
        using HttpResponseMessage response = await server.Client.GetAsync(path, Cancel);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("{\"error\":true}", await response.Content.ReadAsStringAsync(Cancel));
    }

    /// <remarks>
    /// The sources fail after a few sends only: on macOS, when Kestrel aborts a connection after hundreds of them, the client sometimes
    /// waits for an end that never comes, with or without this library.
    /// </remarks>
    [Theory]
    [InlineData("/json/8000")]
    [InlineData("/json/100000")]
    [InlineData("/json/3000000")]
    [InlineData("/written/8000")]
    [InlineData("/array/8000")]
    [InlineData("/array/3000000")]
    [InlineData("/stream/8000")]
    [InlineData("/source/1")]
    [InlineData("/source/100")]
    [InlineData("/latersource/1")]
    [InlineData("/latersource/10")]
    public async Task A_failure_after_that_breaks_the_response(string path)
    {
        await using Server server = await StartAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => server.Client.GetStringAsync(path, Cancel));
        // The server itself goes on.
        Assert.Equal("""{"text":"a","fails":false,"last":1}""", await server.Client.GetStringAsync("/fine", Cancel));
    }

    [Fact]
    public async Task Each_item_is_sent_when_the_next_one_is_not_there_yet()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<Line?> Slow()
        {
            yield return new Line { Quantity = 1 };
            yield return new Line { Quantity = 2 };
            await release.Task;   // until the client has what comes before
            yield return new Line { Quantity = 3 };
        }

        await using Server server = await Server.StartAsync(app => app.MapGet("/slow", () => SimdJsonResults.Array(Slow())));
        using HttpResponseMessage response = await server.Client.GetAsync("/slow", HttpCompletionOption.ResponseHeadersRead, Cancel);
        await using Stream body = await response.Content.ReadAsStreamAsync(Cancel);
        const string before = """[{"product":null,"quantity":1},{"product":null,"quantity":2}""";
        var received = new byte[before.Length];
        await body.ReadExactlyAsync(received, Cancel);
        Assert.Equal(before, Encoding.UTF8.GetString(received));

        release.SetResult();
        using var rest = new StreamReader(body);
        Assert.Equal(""",{"product":null,"quantity":3}]""", await rest.ReadToEndAsync(Cancel));
    }

    [Fact]
    public async Task A_client_that_leaves_stops_the_source()
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<Line?> Endless([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                while (true)
                {
                    yield return new Line { Quantity = 1 };
                    await Task.Delay(1, cancellationToken);
                }
            }
            finally
            {
                stopped.SetResult();
            }
        }

        await using Server server = await Server.StartAsync(app => app.MapGet("/endless", () => SimdJsonResults.Array(Endless())));
        using (HttpResponseMessage response = await server.Client.GetAsync("/endless", HttpCompletionOption.ResponseHeadersRead, Cancel))
        {
            await using Stream body = await response.Content.ReadAsStreamAsync(Cancel);
            await body.ReadExactlyAsync(new byte[100], Cancel);
        }
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
    }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Fragile
{
    public string? Text { get; set; }

    public bool Fails { get; set; }

    public int Last
    {
        get => Fails ? throw new InvalidOperationException("the value fails") : 1;
        set => _ = value;
    }
}
