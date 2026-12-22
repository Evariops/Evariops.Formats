using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;

namespace Evariops.Formats.SimdJson.AspNetCore.Internal;

/// <summary>Reads newline-delimited JSON as it arrives.</summary>
/// <remarks>
/// The network cuts a body anywhere, and never twice the same way. What the caller sees depends on the lines alone: the
/// limit holds for each of them, and every value before a line at fault is given before the exception.
/// (<c>NdjsonStreams.cs</c> in the recipes is the same code over any pipe; <c>NdjsonTests.cs</c> runs both.)
/// </remarks>
internal static class RequestLines
{
    /// <summary>
    /// The complete lines received so far go through one <see cref="SimdJsonParser.DeserializeMany{T}"/>; what follows the
    /// last newline waits for the next read.
    /// </summary>
    public static async IAsyncEnumerable<T> ReadAsync<T>(HttpRequest request, int maxLineBytes, [EnumeratorCancellation] CancellationToken cancellationToken)
        where T : class, ISimdJsonSerializable<T>
    {
        PipeReader input = RequestBodies.OpenUtf8(request, out bool transcoded);
        SimdJsonParser parser = ParserPool.Shared.Rent();
        var batch = new List<T>();
        long linesRead = 0;   // before the buffer
        long searched = 0;    // bytes at the start of the buffer that hold no newline: the previous read has seen them
        try
        {
            while (true)
            {
                ReadResult result = await input.ReadAsync(cancellationToken).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;
                (long end, long count, bool tooLong) = FindLines(buffer, searched, maxLineBytes);
                if (result.IsCompleted && !tooLong)
                {
                    end = buffer.Length;   // the last line may have no newline
                }
                searched = buffer.Length - end;

                // The values are built before the pipe gets its memory back, and before the yields below: the stream of
                // DeserializeMany is a ref struct, which cannot live across them.
                SimdJsonException? exception = null;
                long lineAtFault = 0;
                try
                {
                    if (end > 0)
                    {
                        exception = ReadLines(parser, buffer.Slice(0, end), batch, out lineAtFault);
                    }
                }
                finally
                {
                    input.AdvanceTo(buffer.GetPosition(end), buffer.End);
                }

                foreach (T value in batch)
                {
                    yield return value;
                }
                batch.Clear();

                if (exception is not null)
                {
                    throw new BadHttpRequestException($"Line {linesRead + lineAtFault} of the request body does not read as JSON of the expected type: {exception.Message}",
                        StatusCodes.Status400BadRequest, exception);
                }
                linesRead += count;
                if (tooLong)
                {
                    throw new BadHttpRequestException($"Line {linesRead + 1} of the request body is longer than {maxLineBytes} bytes.", StatusCodes.Status413PayloadTooLarge);
                }
                if (result.IsCompleted)
                {
                    yield break;
                }
            }
        }
        finally
        {
            ParserPool.Shared.Return(parser);
            if (transcoded)
            {
                await input.CompleteAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Finds the lines that <paramref name="buffer"/> holds whole, up to the first one longer than
    /// <paramref name="maxLineBytes"/>, the last one included when its newline has not come yet.
    /// </summary>
    /// <returns>Where they end, how many they are, and whether the line that follows them is too long.</returns>
    private static (long End, long Count, bool TooLong) FindLines(ReadOnlySequence<byte> buffer, long searched, int maxLineBytes)
    {
        long start = 0, count = 0, position = 0;
        foreach (ReadOnlyMemory<byte> segment in buffer)
        {
            ReadOnlySpan<byte> rest = segment.Span;
            long next = position + rest.Length;
            if (searched > position)
            {
                rest = rest.Slice((int)Math.Min(searched - position, rest.Length));
                position = next - rest.Length;
            }
            int newline;
            while ((newline = rest.IndexOf((byte)'\n')) >= 0)
            {
                if (position + newline - start > maxLineBytes)
                {
                    return (start, count, true);
                }
                rest = rest.Slice(newline + 1);
                position += newline + 1;
                start = position;
                count++;
            }
            position = next;
        }
        return (start, count, position - start > maxLineBytes);
    }

    private static SimdJsonException? ReadLines<T>(SimdJsonParser parser, ReadOnlySequence<byte> lines, List<T> into, out long lineAtFault)
        where T : class, ISimdJsonSerializable<T>
    {
        if (lines.IsSingleSegment)
        {
            return ReadLines(parser, lines.FirstSpan, into, out lineAtFault);
        }
        int length = checked((int)lines.Length);
        byte[] copy = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            lines.CopyTo(copy);
            return ReadLines(parser, copy.AsSpan(0, length), into, out lineAtFault);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copy);
        }
    }

    /// <summary>
    /// Reads the lines together, then, from the first one at fault, one by one: SimdJson checks the whole input before its
    /// first document, so that an invalid character in the last line would hide the valid lines before it.
    /// </summary>
    /// <returns>What is wrong with the line <paramref name="lineAtFault"/>, counted from 1, or null.</returns>
    private static SimdJsonException? ReadLines<T>(SimdJsonParser parser, ReadOnlySpan<byte> lines, List<T> into, out long lineAtFault)
        where T : class, ISimdJsonSerializable<T>
    {
        int start = ReadTogether(parser, lines, into);
        while (start < lines.Length)
        {
            int newline = lines.Slice(start).IndexOf((byte)'\n');
            int end = newline < 0 ? lines.Length : start + newline + 1;
            try
            {
                foreach (T? value in parser.DeserializeMany<T>(lines.Slice(start, end - start)))
                {
                    if (value is not null)
                    {
                        into.Add(value);
                    }
                }
            }
            catch (SimdJsonException exception)
            {
                lineAtFault = lines.Slice(0, start).Count((byte)'\n') + 1;
                return exception;
            }
            start = end;
        }
        lineAtFault = 0;
        return null;
    }

    /// <summary>Reads the lines in one pass, up to the first value at fault.</summary>
    /// <returns>Where that value starts; the end of the lines when there is none.</returns>
    private static int ReadTogether<T>(SimdJsonParser parser, ReadOnlySpan<byte> lines, List<T> into)
        where T : class, ISimdJsonSerializable<T>
    {
        SimdJsonDocumentStream<T> documents = parser.DeserializeMany<T>(lines);
        int start = 0;
        T? value = null;
        while (true)
        {
            bool read = documents.TryMoveNext(out SimdJsonError error);
            int next = read || error != SimdJsonError.None ? documents.CurrentOffset : lines.Length;

            // Now that its end is known: a value over several lines would read here, but not in a body cut in between.
            if (!IsOnOneLine(lines.Slice(start, next - start)))
            {
                return start;
            }
            if (value is not null)   // a line that reads "null" is skipped
            {
                into.Add(value);
            }
            if (!read)
            {
                return next;
            }
            start = next;
            value = documents.Current;
        }
    }

    /// <summary>Whether nothing but whitespace follows the first newline.</summary>
    private static bool IsOnOneLine(ReadOnlySpan<byte> document)
    {
        int newline = document.IndexOf((byte)'\n');
        return newline < 0 || newline == document.Length - 1 || document.Slice(newline + 1).IndexOfAnyExcept(" \t\r\n"u8) < 0;
    }
}
