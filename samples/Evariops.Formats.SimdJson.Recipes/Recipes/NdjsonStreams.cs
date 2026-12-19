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
public static class NdjsonStreams
{
    /// <summary>Reads the lines of <paramref name="input"/> as values of <typeparamref name="T"/>, until its end.</summary>
    /// <param name="input">The lines.</param>
    /// <param name="maxLineBytes">The longest line accepted, so that an input without newlines cannot grow without end.</param>
    /// <param name="cancellationToken">Cancels the wait for more lines.</param>
    /// <exception cref="InvalidDataException">A line is longer than <paramref name="maxLineBytes"/>.</exception>
    /// <exception cref="SimdJsonException">A line is not valid JSON, or does not fit <typeparamref name="T"/>.</exception>
    public static async IAsyncEnumerable<T> ReadAsync<T>(PipeReader input, int maxLineBytes = 1 << 20,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
        where T : class, ISimdJsonSerializable<T>
    {
        // One parser for the whole stream: its buffers fit the largest batch of lines, and go with the stream.
        var parser = new SimdJsonParser();
        var batch = new List<T>();
        while (true)
        {
            ReadResult result = await input.ReadAsync(cancellationToken).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;

            // The last line, complete or not, is the only one the limit has not seen yet.
            SequencePosition? lastLine = AfterLastNewline(buffer);
            if ((lastLine is null ? buffer.Length : buffer.Slice(lastLine.Value).Length) > maxLineBytes)
            {
                throw new InvalidDataException($"A line is longer than {maxLineBytes} bytes.");
            }

            // The complete lines: up to the last newline, or everything once the input has ended.
            SequencePosition? end = result.IsCompleted ? buffer.End : lastLine;
            if (end is null)
            {
                input.AdvanceTo(buffer.Start, buffer.End);   // no complete line yet: wait for more
                continue;
            }

            // The values are built before the pipe gets its memory back: nothing read from it outlives this call. The
            // stream of DeserializeMany is a ref struct, which cannot live across the yields below.
            Deserialize(parser, buffer.Slice(0, end.Value), batch);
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

    private static void Deserialize<T>(SimdJsonParser parser, ReadOnlySequence<byte> lines, List<T> into)
        where T : class, ISimdJsonSerializable<T>
    {
        if (lines.IsSingleSegment)
        {
            Deserialize(parser, lines.FirstSpan, into);
            return;
        }
        int length = checked((int)lines.Length);
        byte[] copy = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            lines.CopyTo(copy);
            Deserialize(parser, copy.AsSpan(0, length), into);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copy);
        }
    }

    private static void Deserialize<T>(SimdJsonParser parser, ReadOnlySpan<byte> lines, List<T> into)
        where T : class, ISimdJsonSerializable<T>
    {
        foreach (T? value in parser.DeserializeMany<T>(lines))
        {
            if (value is not null)   // a line that reads "null"
            {
                into.Add(value);
            }
        }
    }

    /// <summary>The position after the last newline of <paramref name="buffer"/>, or null when it has none.</summary>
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
}
