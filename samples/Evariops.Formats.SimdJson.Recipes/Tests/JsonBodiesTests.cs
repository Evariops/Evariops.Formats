using System.IO.Pipelines;
using System.Text;
using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes.Tests;

public class JsonBodiesTests
{
    [Theory]
    [InlineData(200)]
    [InlineData(200_000)]
    [InlineData(2_000_000)]
    public async Task A_body_that_arrives_in_pieces_reads_whole(int size)
    {
        byte[] json = Data.BatchJson(size, out int count);
        var pipe = new Pipe();
        Task sending = SendInPiecesAsync(pipe.Writer, json, 4096);
        Batch? batch = await JsonBodies.ReadAsync<Batch>(pipe.Reader, maxBytes: 4 << 20, TestContext.Current.CancellationToken);
        await sending;
        Assert.Equal(count, batch!.Items!.Count);
        Assert.Equal($"item {count - 1}", batch.Items[^1].Name);
    }

    [Fact]
    public async Task A_body_over_the_limit_is_refused_before_it_is_parsed()
    {
        byte[] json = Data.BatchJson(100_000, out _);
        var pipe = new Pipe();
        Task sending = SendInPiecesAsync(pipe.Writer, json, 4096);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await JsonBodies.ReadAsync<Batch>(pipe.Reader, maxBytes: 50_000, TestContext.Current.CancellationToken));
        await pipe.Reader.CompleteAsync();
        await sending;
    }

    [Fact]
    public async Task Invalid_json_throws_with_its_path()
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync("""{"items":[{"id":1},{"id":"two"}]}"""u8.ToArray(), TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();
        SimdJsonException error = await Assert.ThrowsAsync<SimdJsonException>(async () =>
            await JsonBodies.ReadAsync<Batch>(pipe.Reader, 1 << 20, TestContext.Current.CancellationToken));
        Assert.Equal("$.items[1].id", error.Path);
    }

    [Fact]
    public async Task A_value_is_written_into_the_pipe_and_reads_back()
    {
        var pipe = new Pipe();
        var batch = new Batch { Items = [Data.Item(1), Data.Item(2)] };
        await JsonBodies.WriteAsync(pipe.Writer, batch, TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();
        Batch? back = await JsonBodies.ReadAsync<Batch>(pipe.Reader, 1 << 20, TestContext.Current.CancellationToken);
        Assert.Equal("item 2", back!.Items![1].Name);
    }

    [Fact]
    public async Task A_long_array_is_sent_as_it_is_written()
    {
        // A pipe that holds at most 256 KB unread: the writer must flush, and wait for the reader, as it goes.
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 256 * 1024, resumeWriterThreshold: 128 * 1024, useSynchronizationContext: false));
        const int Count = 50_000;
        Task writing = Task.Run(async () =>
        {
            await JsonBodies.WriteArrayAsync(pipe.Writer, Items(Count), flushBytes: 16 * 1024, TestContext.Current.CancellationToken);
            await pipe.Writer.CompleteAsync();
        }, TestContext.Current.CancellationToken);
        using var received = new MemoryStream();
        await pipe.Reader.CopyToAsync(received, TestContext.Current.CancellationToken);
        await writing;

        Item?[] items = new SimdJsonParser().DeserializeArray<Item>(received.ToArray())!;
        Assert.Equal(Count, items.Length);
        Assert.Equal(Count - 1, items[^1]!.Id);
    }

    [Fact]
    public async Task An_item_is_sent_when_the_next_one_is_not_there_yet()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<Item?> Slow()
        {
            yield return Data.Item(1);
            await release.Task;   // until the reader has the first item
            yield return Data.Item(2);
        }

        var pipe = new Pipe();
        Task writing = Task.Run(async () =>
        {
            await JsonBodies.WriteArrayAsync(pipe.Writer, Slow(), cancellationToken: TestContext.Current.CancellationToken);
            await pipe.Writer.CompleteAsync();
        }, TestContext.Current.CancellationToken);
        ReadResult read = await pipe.Reader.ReadAsync(TestContext.Current.CancellationToken);
        string received = Encoding.UTF8.GetString(read.Buffer);
        Assert.Contains("item 1", received);
        Assert.DoesNotContain("item 2", received);
        pipe.Reader.AdvanceTo(read.Buffer.Start, read.Buffer.End);
        release.SetResult();
        await writing;
        read = await pipe.Reader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, new SimdJsonParser().DeserializeArray<Item>(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(read.Buffer)))!.Length);
    }

    [Fact]
    public async Task An_empty_array_is_written_as_such()
    {
        var pipe = new Pipe();
        await JsonBodies.WriteArrayAsync(pipe.Writer, Items(0), cancellationToken: TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();
        ReadResult read = await pipe.Reader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal("[]", Encoding.UTF8.GetString(read.Buffer));
    }

    private static async IAsyncEnumerable<Item?> Items(int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (i % 1000 == 0)
            {
                await Task.Yield();
            }
            yield return Data.Item(i);
        }
    }

    internal static async Task SendInPiecesAsync(PipeWriter writer, byte[] data, int piece)
    {
        for (int offset = 0; offset < data.Length; offset += piece)
        {
            FlushResult result = await writer.WriteAsync(data.AsMemory(offset, Math.Min(piece, data.Length - offset)));
            if (result.IsCompleted)
            {
                break;   // the reader stopped
            }
        }
        await writer.CompleteAsync();
    }
}
