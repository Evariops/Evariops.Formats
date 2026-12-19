using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;

namespace Evariops.Formats.SimdJson.AspNetCore.Internal;

/// <summary>Reads request bodies and writes response bodies with SimdJson, over the pipes of ASP.NET Core.</summary>
internal static class Bodies
{
    /// <summary>
    /// Reads the whole body, then the value it holds: SimdJson needs the whole document. The server's limit on the size
    /// of a request body bounds what is kept (Kestrel answers 413 beyond it).
    /// </summary>
    /// <exception cref="BadHttpRequestException">415 for a body that is not JSON, 400 for JSON that does not read.</exception>
    public static async ValueTask<T?> ReadAsync<T>(HttpRequest request, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
    {
        RequireJson(request);
        (T? value, SimdJsonException? exception) = await TryReadAsync<T>(request, cancellationToken).ConfigureAwait(false);
        if (exception is not null)
        {
            throw new BadHttpRequestException("The request body does not read as JSON of the expected type: " + exception.Message,
                StatusCodes.Status400BadRequest, exception);
        }
        return value;
    }

    /// <summary>Reads the whole body, then the value it holds, or what went wrong without throwing.</summary>
    public static async ValueTask<(T? Value, SimdJsonException? Exception)> TryReadAsync<T>(HttpRequest request, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
    {
        PipeReader body = request.BodyReader;
        while (true)
        {
            ReadResult result = await body.ReadAsync(cancellationToken).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;
            if (result.IsCompleted)
            {
                try
                {
                    SimdJsonException? exception = Deserialize(buffer, out T? value);
                    return (value, exception);
                }
                finally
                {
                    body.AdvanceTo(buffer.End);
                }
            }
            body.AdvanceTo(buffer.Start, buffer.End);   // keep it all, and wait for more
        }
    }

    private static SimdJsonException? Deserialize<T>(ReadOnlySequence<byte> utf8Json, out T? value)
        where T : ISimdJsonSerializable<T>
    {
        if (utf8Json.IsSingleSegment)
        {
            return Deserialize(utf8Json.FirstSpan, out value);
        }
        int length = checked((int)utf8Json.Length);
        byte[] copy = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            utf8Json.CopyTo(copy);
            return Deserialize(copy.AsSpan(0, length), out value);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copy);
        }
    }

    // Bodies come from anyone, and are often invalid: the parser reports a failure without throwing.
    private static SimdJsonException? Deserialize<T>(ReadOnlySpan<byte> utf8Json, out T? value)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonParser parser = ParserPool.Shared.Rent();
        try
        {
            parser.TryDeserialize(utf8Json, out value, out SimdJsonException? exception);
            return exception;
        }
        finally
        {
            ParserPool.Shared.Return(parser);
        }
    }

    /// <summary>
    /// Reads newline-delimited JSON as it arrives: the complete lines received so far go through one
    /// <see cref="SimdJsonParser.DeserializeMany{T}"/>, what follows the last newline waits for the next read.
    /// </summary>
    public static async IAsyncEnumerable<T> ReadLinesAsync<T>(HttpRequest request, int maxLineBytes,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where T : class, ISimdJsonSerializable<T>
    {
        PipeReader input = request.BodyReader;
        var batch = new List<T>();
        SimdJsonParser parser = ParserPool.Shared.Rent();
        try
        {
            while (true)
            {
                ReadResult result = await input.ReadAsync(cancellationToken).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;
                // The last line, complete or not, is the only one the limit has not seen yet.
                SequencePosition? lastLine = AfterLastNewline(buffer);
                if ((lastLine is null ? buffer.Length : buffer.Slice(lastLine.Value).Length) > maxLineBytes)
                {
                    input.AdvanceTo(buffer.End);
                    throw new BadHttpRequestException($"A line of the request body is longer than {maxLineBytes} bytes.", StatusCodes.Status413PayloadTooLarge);
                }
                SequencePosition? end = result.IsCompleted ? buffer.End : lastLine;
                if (end is null)
                {
                    input.AdvanceTo(buffer.Start, buffer.End);
                    continue;
                }

                // The values are built before the pipe gets its memory back, and before the yields below: the stream of
                // DeserializeMany is a ref struct, which cannot live across them.
                ReadLines(parser, buffer.Slice(0, end.Value), batch);
                input.AdvanceTo(end.Value, buffer.End);
                foreach (T value in batch)
                {
                    yield return value;
                }
                batch.Clear();
                if (result.IsCompleted)
                {
                    yield break;
                }
            }
        }
        finally
        {
            ParserPool.Shared.Return(parser);
        }
    }

    private static void ReadLines<T>(SimdJsonParser parser, ReadOnlySequence<byte> lines, List<T> into)
        where T : class, ISimdJsonSerializable<T>
    {
        if (lines.IsSingleSegment)
        {
            ReadLines(parser, lines.FirstSpan, into);
            return;
        }
        int length = checked((int)lines.Length);
        byte[] copy = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            lines.CopyTo(copy);
            ReadLines(parser, copy.AsSpan(0, length), into);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copy);
        }
    }

    private static void ReadLines<T>(SimdJsonParser parser, ReadOnlySpan<byte> lines, List<T> into)
        where T : class, ISimdJsonSerializable<T>
    {
        SimdJsonDocumentStream<T> documents = parser.DeserializeMany<T>(lines);
        SimdJsonError error;
        while (documents.TryMoveNext(out error))
        {
            if (documents.Current is T value)   // a line that reads "null" is skipped
            {
                into.Add(value);
            }
        }
        if (error != SimdJsonError.None)
        {
            throw new BadHttpRequestException($"A line of the request body does not read as JSON of the expected type ({error}).",
                StatusCodes.Status400BadRequest);
        }
    }

    private static SequencePosition? AfterLastNewline(ReadOnlySequence<byte> buffer)
    {
        long offset = 0, found = -1;
        foreach (ReadOnlyMemory<byte> segment in buffer)
        {
            int last = segment.Span.LastIndexOf((byte)'\n');
            if (last >= 0)
            {
                found = offset + last + 1;
            }
            offset += segment.Length;
        }
        return found < 0 ? null : buffer.GetPosition(found);
    }

    /// <summary>415 unless the request says its body is JSON, as System.Text.Json's binding does.</summary>
    public static void RequireJson(HttpRequest request)
    {
        if (!request.HasJsonContentType())
        {
            throw new BadHttpRequestException($"The request body is not JSON (Content-Type: {request.ContentType}).", StatusCodes.Status415UnsupportedMediaType);
        }
    }

    /// <summary>Writes a value straight into the response's pipe, then sends it.</summary>
    public static async Task WriteAsync<T>(HttpResponse response, T? value, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
    {
        response.ContentType ??= ContentType;
        Write(response.BodyWriter, value);
        await response.BodyWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void Write<T>(PipeWriter body, T? value)
        where T : ISimdJsonSerializable<T>
    {
        var writer = new SimdJsonWriter(body);
        T.WriteJson(ref writer, value);
        writer.Flush();
    }

    /// <summary>Writes a JSON array, sent whenever <see cref="FlushBytes"/> are waiting.</summary>
    public static async Task WriteArrayAsync<T>(HttpResponse response, IEnumerable<T?> values, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
    {
        response.ContentType ??= ContentType;
        PipeWriter body = response.BodyWriter;
        long pending = WriteRaw(body, "["u8);
        bool first = true;
        foreach (T? value in values)
        {
            pending += WriteItem(body, value, first);
            first = false;
            if (pending >= FlushBytes)
            {
                if (await IsGoneAsync(body, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
                pending = 0;
            }
        }
        WriteRaw(body, "]"u8);
        await body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc cref="WriteArrayAsync{T}(HttpResponse, IEnumerable{T}, CancellationToken)"/>
    public static async Task WriteArrayAsync<T>(HttpResponse response, IAsyncEnumerable<T?> values, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
    {
        response.ContentType ??= ContentType;
        PipeWriter body = response.BodyWriter;
        long pending = WriteRaw(body, "["u8);
        bool first = true;
        await foreach (T? value in values.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            pending += WriteItem(body, value, first);
            first = false;
            if (pending >= FlushBytes)
            {
                if (await IsGoneAsync(body, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
                pending = 0;
            }
        }
        WriteRaw(body, "]"u8);
        await body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The bytes after which a sequence is sent: the response holds at most about this much.</summary>
    internal const int FlushBytes = 64 * 1024;

    internal const string ContentType = "application/json; charset=utf-8";

    private static async ValueTask<bool> IsGoneAsync(PipeWriter body, CancellationToken cancellationToken)
    {
        FlushResult flushed = await body.FlushAsync(cancellationToken).ConfigureAwait(false);
        return flushed.IsCanceled || flushed.IsCompleted;
    }

    // The writer is a ref struct, which cannot live across an await: one per value.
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
        return body.CanGetUnflushedBytes ? body.UnflushedBytes - before : last;
    }

    private static int WriteRaw(PipeWriter body, ReadOnlySpan<byte> utf8)
    {
        body.Write(utf8);
        return utf8.Length;
    }
}
