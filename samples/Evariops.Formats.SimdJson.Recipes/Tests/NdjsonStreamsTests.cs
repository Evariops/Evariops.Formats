using System.IO.Pipelines;
using System.Text;
using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes.Tests;

public class NdjsonStreamsTests
{
    private static byte[] Lines(int count, bool lastNewline = true)
    {
        var text = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            text.Append($$"""{"id":{{i}},"name":"item {{i}}","tags":["a"],"score":1.5}""");
            if (i < count - 1 || lastNewline)
            {
                text.Append(i % 3 == 0 ? "\r\n" : "\n");
            }
        }
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    [Theory]
    [InlineData(1, 7)]        // a byte at a time: lines across many pieces
    [InlineData(100, 1000)]
    [InlineData(65536, 5000)]
    public async Task Every_line_is_read_once_in_order(int piece, int count)
    {
        var pipe = new Pipe();
        Task sending = JsonBodiesTests.SendInPiecesAsync(pipe.Writer, Lines(count), piece);
        long expected = 0;
        await foreach (Item item in NdjsonStreams.ReadAsync<Item>(pipe.Reader, cancellationToken: TestContext.Current.CancellationToken))
        {
            Assert.Equal(expected++, item.Id);
        }
        await sending;
        Assert.Equal(count, expected);
    }

    [Fact]
    public async Task A_last_line_without_its_newline_is_read()
    {
        var pipe = new Pipe();
        Task sending = JsonBodiesTests.SendInPiecesAsync(pipe.Writer, Lines(10, lastNewline: false), 16);
        int read = 0;
        await foreach (Item _ in NdjsonStreams.ReadAsync<Item>(pipe.Reader, cancellationToken: TestContext.Current.CancellationToken))
        {
            read++;
        }
        await sending;
        Assert.Equal(10, read);
    }

    [Fact]
    public async Task A_line_longer_than_the_limit_is_refused()
    {
        // 10,000 bytes and no newline yet, the input still open: the reader must give up rather than wait for more.
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("\"" + new string('a', 10_000)), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (Item _ in NdjsonStreams.ReadAsync<Item>(pipe.Reader, maxLineBytes: 4096, TestContext.Current.CancellationToken))
            {
            }
        });
        await pipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task A_last_line_longer_than_the_limit_is_refused_too()
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("{\"id\":1}\n\"" + new string('a', 10_000) + "\""), TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (Item _ in NdjsonStreams.ReadAsync<Item>(pipe.Reader, maxLineBytes: 4096, TestContext.Current.CancellationToken))
            {
            }
        });
    }

    [Fact]
    public async Task An_invalid_line_stops_the_stream_after_the_lines_before_it()
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("{\"id\":1}\n{\"id\":\"two\"}\n{\"id\":3}\n"), TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();
        var read = new List<long>();
        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (Item item in NdjsonStreams.ReadAsync<Item>(pipe.Reader, cancellationToken: TestContext.Current.CancellationToken))
            {
                read.Add(item.Id);
            }
        });
        Assert.Equal([1], read);
        Assert.StartsWith("Line 2 ", error.Message);
        Assert.Equal("$.id", Assert.IsType<SimdJsonException>(error.InnerException).Path);
    }

    [Fact]
    public async Task A_line_longer_than_the_limit_is_refused_when_it_came_whole()
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("{\"id\":1}\n{\"id\":2,\"name\":\"" + new string('a', 10_000) + "\"}\n{\"id\":3}\n"), TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (Item item in NdjsonStreams.ReadAsync<Item>(pipe.Reader, maxLineBytes: 4096, TestContext.Current.CancellationToken))
            {
                Assert.Equal(1, item.Id);
            }
        });
    }
}
