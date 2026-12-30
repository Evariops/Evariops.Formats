using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Evariops.Formats.SimdJson.Recipes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Evariops.Formats.SimdJson.AspNetCore.Tests;

/// <summary>
/// Lines read as they arrive, by the package and by the recipe of docs/simdjson/recipes.md: the same values and the same
/// error, wherever the network cuts the body.
/// </summary>
public partial class NdjsonTests
{
    private const int MaxLineBytes = 40;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // The body; the quantities read; the line at fault, 0 for none; whether that line is too long.
    public static TheoryData<string, int[], int, bool> Bodies => new()
    {
        { "", [], 0, false },
        { "\n\n  \r\n", [], 0, false },
        { """{"quantity":1}""", [1], 0, false },
        { "{\"quantity\":1}\n\n{\"quantity\":2}\r\nnull\n{\"quantity\":3}", [1, 2, 3], 0, false },
        { "{\"quantity\":1}{\"quantity\":2} {}\n", [1, 2, 0], 0, false },
        // A value that does not fit, broken JSON, a character that stage 1 refuses for the whole input.
        { "{\"quantity\":1}\n{\"quantity\":2}\n{\"quantity\":\"x\"}\n{\"quantity\":4}\n", [1, 2], 3, false },
        { "{\"quantity\":1}\n\n{\"quantity\":2}\n{\"quantity\":2,}\n{\"quantity\":4}\n", [1, 2], 4, false },
        { "{\"quantity\":1}\n{\"quantity\":2}\n{\"product\":\"\u0001\"}\n{\"quantity\":4}\n", [1, 2], 3, false },
        { "{\"quantity\":1}\n{\"quantity\":2}\n{\"product\":\"open}\n{\"quantity\":4}\n", [1, 2], 3, false },
        { "{\"quantity\":1}\n{\"quantity\":2} {\"quantity\":[]}\n", [1, 2], 2, false },
        { "{\"quantity\":1}\n{\"quantity\"", [1], 2, false },
        // A value over two lines: it would read in one piece, not in two.
        { "{\"quantity\":1}\n{\"quantity\":\n2}\n{\"quantity\":3}\n", [1], 2, false },
        { "{\"quantity\":1}\n{\"quantity\":2\n}", [1], 2, false },
        // 40 bytes, then 41: with its newline in the same piece or not, first, last, or in between.
        { "{\"product\":\"0123456789012345678901234\" }\n{\"quantity\":2}\n", [0, 2], 0, false },
        { "{\"product\":\"0123456789012345678901234\" }", [0], 0, false },
        { "{\"product\":\"0123456789012345678901234\"  }\n{\"quantity\":2}\n", [], 1, true },
        { "{\"quantity\":1}\n{\"product\":\"0123456789012345678901234\"  }\n{\"quantity\":2}\n", [1], 2, true },
        { "{\"quantity\":1}\n{\"quantity\":2}\n{\"product\":\"0123456789012345678901234\"  }", [1, 2], 3, true },
        // Two lines at fault: the first one counts.
        { "{\"quantity\":1}\n{\"quantity\":\"x\"}\n{\"product\":\"0123456789012345678901234\"  }\n", [1], 2, false },
        { "{\"quantity\":1}\n{\"product\":\"0123456789012345678901234\"  }\n{\"quantity\":\"x\"}\n", [1], 2, true },
    };

    [Theory]
    [MemberData(nameof(Bodies))]
    public async Task What_is_read_does_not_depend_on_the_pieces(string body, int[] quantities, int lineAtFault, bool tooLong)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(body);
        string expected = $"{string.Join(',', quantities)} | {(lineAtFault == 0 ? "" : $"line {lineAtFault}{(tooLong ? " too long" : "")}")}";
        var cuts = new List<int[]> { Array.Empty<int>() };
        cuts.AddRange(Enumerable.Range(1, Math.Max(0, utf8.Length - 1)).Select(cut => new[] { cut }));   // in two, everywhere
        cuts.AddRange(new[] { 1, 2, 7, 16 }.Select(size => Enumerable.Range(1, utf8.Length / size).Select(i => i * size).Where(i => i < utf8.Length).ToArray()));

        foreach (int[] cut in cuts)
        {
            foreach (bool oneRead in new[] { false, true })   // pieces read one by one, or together as a sequence of segments
            {
                Assert.Equal(expected, await ReadAsync(input => ReadRequestAsync(input), utf8, cut, oneRead));
                Assert.Equal(expected, await ReadAsync(input => NdjsonStreams.ReadAsync<Line>(input, MaxLineBytes, Cancel), utf8, cut, oneRead));
            }
        }
    }

    private static IAsyncEnumerable<Line> ReadRequestAsync(PipeReader input)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IRequestBodyPipeFeature>(new Body(input));
        return context.Request.ReadSimdJsonLinesAsync<Line>(MaxLineBytes, Cancel);
    }

    private sealed class Body(PipeReader reader) : IRequestBodyPipeFeature
    {
        public PipeReader Reader => reader;
    }

    /// <summary>The quantities read, and the line at fault in the message of the exception.</summary>
    private static async Task<string> ReadAsync(Func<PipeReader, IAsyncEnumerable<Line>> read, byte[] body, int[] cuts, bool oneRead)
    {
        // Segments of the pieces' size, for a body in one read to be a sequence cut where the pieces are.
        var pipe = new Pipe(new PipeOptions(minimumSegmentSize: 1, useSynchronizationContext: false, pool: new ExactPool()));
        async Task SendAsync()
        {
            int start = 0;
            foreach (int end in cuts.Append(body.Length))
            {
                body.AsSpan(start, end - start).CopyTo(pipe.Writer.GetSpan(Math.Max(1, end - start)));
                pipe.Writer.Advance(end - start);
                start = end;
                if (!oneRead)
                {
                    await pipe.Writer.FlushAsync(Cancel);
                    await Task.Yield();
                }
            }
            await pipe.Writer.CompleteAsync();
        }

        Task sending = oneRead ? Task.CompletedTask : SendAsync();
        if (oneRead)
        {
            await SendAsync();
        }
        var quantities = new List<int>();
        string error = "";
        try
        {
            await foreach (Line line in read(pipe.Reader))
            {
                quantities.Add(line.Quantity);
            }
        }
        catch (Exception exception) when (exception is BadHttpRequestException or InvalidDataException)
        {
            bool tooLong = exception.Message.Contains("longer than", StringComparison.Ordinal);
            Assert.Equal(tooLong, exception.InnerException is not SimdJsonException);
            if (exception is BadHttpRequestException badRequest)
            {
                Assert.Equal(tooLong ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status400BadRequest, badRequest.StatusCode);
            }
            error = $"line {LineNumber().Match(exception.Message).Groups[1].Value}{(tooLong ? " too long" : "")}";
            // The pipe is ready for whoever reads the rest. Whether all was sent is asked first: the last piece may come after
            // TryRead has found nothing.
            bool sent = sending.IsCompleted;
            Assert.True(pipe.Reader.TryRead(out ReadResult rest) || !sent);
            pipe.Reader.AdvanceTo(rest.Buffer.End);
        }
        await sending;
        return $"{string.Join(',', quantities)} | {error}";
    }

    [GeneratedRegex(@"^Line (\d+) ")]
    private static partial Regex LineNumber();

    private sealed class ExactPool : System.Buffers.MemoryPool<byte>
    {
        public override int MaxBufferSize => int.MaxValue;

        public override System.Buffers.IMemoryOwner<byte> Rent(int minBufferSize = -1) => new Owner(new byte[Math.Max(1, minBufferSize)]);

        protected override void Dispose(bool disposing)
        {
        }

        private sealed record Owner(byte[] Bytes) : System.Buffers.IMemoryOwner<byte>
        {
            public Memory<byte> Memory => Bytes;

            public void Dispose()
            {
            }
        }
    }

    [Fact]
    public async Task The_connection_goes_on_after_a_line_at_fault()
    {
        var read = new List<int>();
        await using Server server = await Server.StartAsync(app => app.MapPost("/lines", async (HttpRequest request) =>
        {
            // Kestrel closes the connection when the exception reaches it; a handler that answers itself keeps it.
            try
            {
                await foreach (Line line in request.ReadSimdJsonLinesAsync<Line>(MaxLineBytes, request.HttpContext.RequestAborted))
                {
                    read.Add(line.Quantity);
                }
                return Results.NoContent();
            }
            catch (BadHttpRequestException exception)
            {
                return Results.StatusCode(exception.StatusCode);
            }
        }));

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Client.BaseAddress!.Port, Cancel);
        NetworkStream stream = client.GetStream();
        async Task<string> PostAsync(string body)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST /lines HTTP/1.1\r\nHost: localhost\r\nContent-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n{body}"), Cancel);
            var received = new byte[4096];
            int length = 0;
            while (length < 4 || !received.AsSpan(0, length).EndsWith("\r\n\r\n"u8))
            {
                int count = await stream.ReadAsync(received.AsMemory(length), Cancel);
                Assert.NotEqual(0, count);
                length += count;
            }
            return Encoding.ASCII.GetString(received, 0, length).Split('\r')[0];
        }

        Assert.Equal("HTTP/1.1 400 Bad Request", await PostAsync("{\"quantity\":1}\n{\"quantity\":2}\n{\"quantity\":\"x\"}\n"));
        Assert.Equal("HTTP/1.1 413 Payload Too Large", await PostAsync("{\"quantity\":3}\n\"" + new string('a', 100) + "\"\n"));
        Assert.Equal("HTTP/1.1 204 No Content", await PostAsync("{\"quantity\":4}\n"));
        Assert.Equal([1, 2, 3, 4], read);
    }
}
