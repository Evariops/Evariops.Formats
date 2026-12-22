using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes;

/// <summary>
/// Reads newline-delimited JSON (NDJSON, JSON Lines) as it arrives: the lines received so far, cut at the last newline,
/// go through <see cref="SimdJsonParser.DeserializeMany{T}"/> at once, which finds the structure of all of them in one
/// SIMD pass. What follows the last newline waits for the next read.
/// </summary>
/// <remarks>
/// A network cuts its input anywhere, and never twice the same way. What the caller sees depends on the lines alone: the
/// limit holds for each of them, and every value before a line at fault is given before the exception.
/// </remarks>
public static class NdjsonStreams
{
    /// <summary>Reads the lines of <paramref name="input"/> as values of <typeparamref name="T"/>, until its end.</summary>
    /// <param name="input">The lines.</param>
    /// <param name="maxLineBytes">The longest line accepted, so that an input without newlines cannot grow without end.</param>
    /// <param name="cancellationToken">Cancels the wait for more lines.</param>
    /// <exception cref="InvalidDataException">
    /// A line is longer than <paramref name="maxLineBytes"/>, or does not read as a <typeparamref name="T"/>: its
    /// <see cref="Exception.InnerException"/> is then the <see cref="SimdJsonException"/> that says why, and where in the line.
    /// </exception>
    public static async IAsyncEnumerable<T> ReadAsync<T>(PipeReader input, int maxLineBytes = 1 << 20,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
        where T : class, ISimdJsonSerializable<T>
    {
        // One parser for the whole stream: its buffers fit the largest batch of lines, and go with the stream.
        var parser = new SimdJsonParser();
        var batch = new List<T>();
        long linesRead = 0;   // before the buffer
        long searched = 0;    // bytes at the start of the buffer that hold no newline: the previous read has seen them
        while (true)
        {
            ReadResult result = await input.ReadAsync(cancellationToken).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;

            // The complete lines: up to the last newline, or everything once the input has ended.
            (long end, long count, bool tooLong) = FindLines(buffer, searched, maxLineBytes);
            if (result.IsCompleted && !tooLong)
            {
                end = buffer.Length;
            }
            searched = buffer.Length - end;

            // The values are built before the pipe gets its memory back: nothing read from it outlives this call. The
            // stream of DeserializeMany is a ref struct, which cannot live across the yields below.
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
                throw new InvalidDataException($"Line {linesRead + lineAtFault} does not read as a {typeof(T).Name}: {exception.Message}", exception);
            }
            linesRead += count;
            if (tooLong)
            {
                throw new InvalidDataException($"Line {linesRead + 1} is longer than {maxLineBytes} bytes.");
            }
            if (result.IsCompleted)
            {
                yield break;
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

            // Now that its end is known: a value over several lines would read here, but not in an input cut in between.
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
