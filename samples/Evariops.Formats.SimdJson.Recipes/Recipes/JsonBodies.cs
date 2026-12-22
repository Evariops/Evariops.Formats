using System.Buffers;
using System.IO.Pipelines;
using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes;

/// <summary>
/// Reads and writes whole JSON bodies through System.IO.Pipelines: an ASP.NET Core request or response
/// (<c>HttpRequest.BodyReader</c>, <c>HttpResponse.BodyWriter</c>), or any <see cref="Stream"/> through
/// <see cref="PipeReader.Create(Stream, StreamPipeReaderOptions?)"/>.
/// </summary>
public static class JsonBodies
{
    /// <summary>
    /// Reads the whole body, then reads it as a <typeparamref name="T"/>. SimdJson needs the whole document: the waiting
    /// happens here, and the parse after it, without a pause.
    /// </summary>
    /// <param name="body">The body.</param>
    /// <param name="maxBytes">The largest body accepted. A parser takes about ten times the body's size.</param>
    /// <param name="cancellationToken">Cancels the wait for the body.</param>
    /// <exception cref="InvalidDataException">The body is longer than <paramref name="maxBytes"/>.</exception>
    /// <exception cref="SimdJsonException">The body is not valid JSON, or does not fit <typeparamref name="T"/>.</exception>
    public static async ValueTask<T?> ReadAsync<T>(PipeReader body, long maxBytes, CancellationToken cancellationToken = default)
        where T : ISimdJsonSerializable<T>
    {
        while (true)
        {
            ReadResult result = await body.ReadAsync(cancellationToken).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;
            if (buffer.Length > maxBytes)
            {
                body.AdvanceTo(buffer.End);
                throw new InvalidDataException($"The body is longer than {maxBytes} bytes.");
            }
            if (result.IsCompleted)
            {
                try
                {
                    return Deserialize<T>(buffer);
                }
                finally
                {
                    body.AdvanceTo(buffer.End);
                }
            }
            body.AdvanceTo(buffer.Start, buffer.End);   // keep it all, and wait for more
        }
    }

    /// <summary>Reads a body held in memory: in place when it is contiguous, through a pooled copy otherwise.</summary>
    public static T? Deserialize<T>(ReadOnlySequence<byte> utf8Json)
        where T : ISimdJsonSerializable<T>
    {
        if (utf8Json.IsSingleSegment)
        {
            return Deserialize<T>(utf8Json.FirstSpan);
        }
        int length = checked((int)utf8Json.Length);
        byte[] copy = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            utf8Json.CopyTo(copy);
            return Deserialize<T>(copy.AsSpan(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copy);
        }
    }

    // A pooled parser rather than the static methods of SimdJsonSerializer: those keep no parser past 2 MiB of buffers,
    // which bodies above about 200 KB need.
    private static T? Deserialize<T>(ReadOnlySpan<byte> utf8Json)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonParser parser = SimdJsonParserPool.Shared.Rent();
        try
        {
            return parser.Deserialize<T>(utf8Json);
        }
        finally
        {
            SimdJsonParserPool.Shared.Return(parser);
        }
    }

    /// <summary>Writes <paramref name="value"/> into <paramref name="body"/>, then sends it.</summary>
    /// <remarks>
    /// The writer writes straight into the pipe's memory: no intermediate buffer. The whole value is written before the
    /// pipe sends anything, which suits responses of up to a few megabytes; <see cref="WriteArrayAsync{T}"/> sends a
    /// long sequence as it goes. A value that fails to write (a property that throws) leaves its first bytes in the pipe,
    /// which does not take them back: write nothing else after them, and abort the connection instead.
    /// </remarks>
    public static ValueTask<FlushResult> WriteAsync<T>(PipeWriter body, T? value, CancellationToken cancellationToken = default)
        where T : ISimdJsonSerializable<T>
    {
        var writer = new SimdJsonWriter(body);
        T.WriteJson(ref writer, value);
        writer.Flush();
        return body.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// Writes <paramref name="values"/> as a JSON array, and sends it whenever <paramref name="flushBytes"/> bytes are
    /// waiting, or the next value is not there yet: the memory a response holds stays bounded, and the client gets each
    /// value when there is one.
    /// </summary>
    public static async ValueTask WriteArrayAsync<T>(PipeWriter body, IAsyncEnumerable<T?> values, int flushBytes = 64 * 1024,
        CancellationToken cancellationToken = default)
        where T : ISimdJsonSerializable<T>
    {
        long waiting = WriteRaw(body, "["u8);
        bool first = true;
        IAsyncEnumerator<T?> items = values.GetAsyncEnumerator(cancellationToken);
        await using (items.ConfigureAwait(false))
        {
            while (true)
            {
                Task<bool> next = items.MoveNextAsync().AsTask();
                if (waiting >= flushBytes || (waiting > 0 && !next.IsCompleted))
                {
                    waiting = 0;
                    bool gone = true;
                    try
                    {
                        FlushResult flushed = await body.FlushAsync(cancellationToken).ConfigureAwait(false);
                        gone = flushed.IsCanceled || flushed.IsCompleted;
                    }
                    finally
                    {
                        if (gone)
                        {
                            // A source at work cannot be disposed of: let it finish first.
                            await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        }
                    }
                    if (gone)
                    {
                        return;   // the reader is gone: nothing more to send
                    }
                }
                if (!await next.ConfigureAwait(false))
                {
                    break;
                }
                // The writer is a ref struct, which cannot live across an await: one per value.
                waiting += WriteItem(body, items.Current, first);
                first = false;
            }
        }
        WriteRaw(body, "]"u8);
        await body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static long WriteItem<T>(PipeWriter body, T? value, bool first)
        where T : ISimdJsonSerializable<T>
    {
        long before = body.CanGetUnflushedBytes ? body.UnflushedBytes : 0;
        var writer = new SimdJsonWriter(body);
        if (!first)
        {
            writer.WriteRaw(","u8);
        }
        T.WriteJson(ref writer, value);
        int last = writer.BytesPending;
        writer.Flush();
        // Without UnflushedBytes, the bytes of the writer's last chunk are a lower bound: enough to flush now and then.
        return body.CanGetUnflushedBytes ? body.UnflushedBytes - before : last;
    }

    private static int WriteRaw(PipeWriter body, ReadOnlySpan<byte> utf8)
    {
        body.Write(utf8);
        return utf8.Length;
    }
}
