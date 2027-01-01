using System.Buffers.Text;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

public ref partial struct SimdJsonWriter
{
    /// <summary>Room for a comma and any token but a string: the longest is a double.</summary>
    private const int TokenRoom = 1 + DoubleFormatter.BufferLength + 2;

    /// <summary>Room around a string: a comma, its quotes, a colon, and a vector past its end.</summary>
    private const int StringRoom = 1 + 2 + 1 + 32;

    /// <summary>Writes a value of a parsed document as minified JSON.</summary>
    /// <remarks>
    /// The brackets count no depth: the tape is valid and walked without recursion, and a document parsed with a larger maximum
    /// depth than the writer's must still be written.
    /// </remarks>
    /// <param name="tape">The tape of the document.</param>
    /// <param name="strings">Its strings.</param>
    /// <param name="index">Where the value starts on the tape.</param>
    internal void WriteTape(ulong[] tape, byte[] strings, int index)
    {
        ArrangedItems<OrderOfTheDocument> none = default;
        WriteTape(tape, strings, index, ref none);
    }

    /// <summary>The same as <see cref="WriteTape(ulong[], byte[], int)"/>, with the items of the arrays in another order.</summary>
    internal void WriteTape<TOrder>(ulong[] tape, byte[] strings, int index, TOrder order)
        where TOrder : struct, ISimdJsonItemOrder
    {
        var items = new ArrangedItems<TOrder>(order);
        try
        {
            WriteTape(tape, strings, index, ref items);
        }
        finally
        {
            items.Dispose();
        }
    }

    /// <summary>For the JIT, which compiles the loop for it without what moves items.</summary>
    private readonly struct OrderOfTheDocument : ISimdJsonItemOrder
    {
        public void Arrange(Span<int> positions)
        {
        }
    }

    private void WriteTape<TOrder>(ulong[] tape, byte[] strings, int index, scoped ref ArrangedItems<TOrder> items)
        where TOrder : struct, ISimdJsonItemOrder
    {
        int end = SimdJsonElement.NextIndex(tape, index);
        // In registers while nothing is called: written back before each call that uses them.
        Span<byte> buffer = _buffer;
        int position = _position;

        // Property names have their own type, so the tape alone says where commas and colons go: a comma comes before every value
        // or name but the first of a container and a value after its name.
        int comma = 0;
        int i = index;
        while (true)
        {
            if (i >= end && (typeof(TOrder) == typeof(OrderOfTheDocument) || !items.TryNext(tape, ref i, ref end)))
            {
                break;
            }
            if (buffer.Length - position < TokenRoom)
            {
                _position = position;
                position = Grow(TokenRoom);
                buffer = _buffer;
            }
            ulong word = tape[i];
            byte type = SimdJsonElement.TypeOf(word);
            if (type is TapeType.EndObject or TapeType.EndArray)
            {
                buffer[position++] = type;
                comma = 1;
                i++;
                continue;
            }

            buffer[position] = (byte)','; // written over when there is none
            position += comma;
            comma = 1;
            switch (type)
            {
                case TapeType.StartObject:
                    buffer[position++] = type;
                    comma = 0;
                    i++;
                    break;
                case TapeType.StartArray when typeof(TOrder) != typeof(OrderOfTheDocument) && ((word >> 32) & TapeType.MaxCount) > 1:
                    buffer[position++] = type;
                    comma = 0;
                    items.Open(tape, i, end);
                    i = end; // the first item is next
                    break;
                case TapeType.StartArray:
                    if (NumberArrayFormatter.IsSupported && TapePairs.MayStart(tape, i, end))
                    {
                        _position = position;
                        int next = WritePairs(tape, i);
                        position = _position;
                        buffer = _buffer;
                        if (next != i)
                        {
                            i = next;
                            break;
                        }
                    }
                    buffer[position++] = type;
                    comma = 0;
                    i++;
                    break;
                case TapeType.Key:
                case TapeType.String:
                    int written = _escapeHtml ? TryCopyHtmlString(strings, word, buffer.Slice(position)) : TryCopyString<MinimalEscapes>(strings, word, buffer.Slice(position));
                    if (written == 0)
                    {
                        _position = position;
                        WriteValidUtf8String(SimdJsonElement.StringAt(strings, word));
                        WriteByte((byte)':');
                        position = _position - 1;
                        buffer = _buffer;
                    }
                    else
                    {
                        position += written;
                    }
                    // The colon is there: it counts after a name.
                    if (type == TapeType.Key)
                    {
                        position++;
                        comma = 0;
                    }
                    i++;
                    break;
                case TapeType.Int64:
                    long signed = (long)tape[i + 1];
                    i += 2;
                    if (ByteMask.HasShuffle && (ulong)signed >= ValueFormatter.LongInteger)
                    {
                        // Identifiers and timestamps; negative numbers too, once cast.
                        position += ValueFormatter.WriteLong(signed, buffer.Slice(position));
                        break;
                    }
                    Utf8Formatter.TryFormat(signed, buffer.Slice(position), out int digits);
                    position += digits;
                    break;
                case TapeType.UInt64:
                    position += ValueFormatter.WriteLong(tape[i + 1], buffer.Slice(position));   // more than 2^63
                    i += 2;
                    break;
                case TapeType.Double:
                    _position = position;
                    i = WriteDocumentDoubles(tape, i, end);
                    position = _position;
                    buffer = _buffer;
                    break;
                case TapeType.True:
                    "true"u8.CopyTo(buffer.Slice(position));
                    position += 4;
                    i++;
                    break;
                case TapeType.False:
                    "false"u8.CopyTo(buffer.Slice(position));
                    position += 5;
                    i++;
                    break;
                case TapeType.Null:
                    "null"u8.CopyTo(buffer.Slice(position));
                    position += 4;
                    i++;
                    break;
                default:
                    throw new InvalidOperationException("Corrupted tape.");
            }
        }
        _position = position;
    }

    /// <summary>
    /// Copies a string with its quotes and a colon, checked for escapes in the same pass.
    /// </summary>
    /// <returns>The bytes written without the colon, or 0 when the string is for <see cref="WriteValidUtf8String"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int TryCopyString<TEscapes>(byte[] strings, ulong word, Span<byte> destination)
        where TEscapes : struct
    {
        int length = (int)((uint)(word >> TapeType.StringLengthShift) & TapeType.LongString);
        int offset = (int)(word & 0x7FFFFFFF);
        // No room is asked for: a long string is written in several times. The strings of a document have more than a vector after them.
        if (!Vector128.IsHardwareAccelerated || length == (int)TapeType.LongString || length > destination.Length - StringRoom)
        {
            return 0;
        }
        destination[0] = (byte)'"';
        int at = 0;
        do
        {
            if (!Vector256.IsHardwareAccelerated)
            {
                int plain = Utf8StringWriter.CopyPlain<TEscapes>(strings.AsSpan(offset + at, 16), destination.Slice(1 + at, 16));
                if (plain != 16 && at + plain < length)
                {
                    return 0;
                }
                at += 16;
                continue;
            }
            Vector256<byte> bytes = Vector256.Create(strings.AsSpan(offset + at, 32));
            bytes.CopyTo(destination.Slice(1 + at));
            uint special = Utf8StringWriter.Escaped(bytes).ExtractMostSignificantBits();
            if (typeof(TEscapes) == typeof(HtmlEscapes))
            {
                special |= Utf8StringWriter.Html(bytes).ExtractMostSignificantBits();
            }
            if (special != 0 && at + BitOperations.TrailingZeroCount(special) < length)
            {
                return 0;
            }
            at += 32;
        }
        while (at < length);
        destination[length + 1] = (byte)'"';
        destination[length + 2] = (byte)':';
        return length + 2;
    }

    // Not in the loop of the document, whose code it would double.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int TryCopyHtmlString(byte[] strings, ulong word, Span<byte> destination) => TryCopyString<HtmlEscapes>(strings, word, destination);

    /// <summary>Writes the pairs of numbers from <paramref name="index"/> on, four at a time, as many as there is room for.</summary>
    /// <returns>The tape index after them: that of the first one when they must be written another way.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int WritePairs(ulong[] tape, int index)
    {
        Span<byte> span = Reserve(NumberArrayFormatter.Room);
        int length = NumberArrayFormatter.FormatPairs(new TapePairs(tape, index), 0, span, out int read);
        _position += Math.Max(length - 1, 0); // without the comma after the last one
        return index + (read * TapePairs.Words);
    }

    /// <summary>
    /// Writes the double at <paramref name="index"/>, and those that follow it, each after a comma.
    /// </summary>
    /// <returns>The tape index after them.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int WriteDocumentDoubles(ulong[] tape, int index, int end)
    {
        WriteDocumentDouble(BitConverter.UInt64BitsToDouble(tape[index + 1]));
        index += 2;
        if (NumberArrayFormatter.IsSupported && index + (2 * NumberArrayFormatter.Smallest<double>()) <= end && SimdJsonElement.TypeOf(tape[index]) == TapeType.Double)
        {
            index = WriteMoreDoubles(tape, index, end);
        }
        return index;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int WriteMoreDoubles(ulong[] tape, int index, int end)
    {
        Span<double> values = stackalloc double[CopiedNumbers];
        while (true)
        {
            int count = 0;
            ReadOnlySpan<ulong> words = tape.AsSpan(index, Math.Min(end - index, 2 * CopiedNumbers));
            for (int i = 0; i + 1 < words.Length && count < values.Length; i += 2)
            {
                double value = BitConverter.UInt64BitsToDouble(words[i + 1]);
                // An integer needs its ".0": see WriteDocumentDouble.
                if (SimdJsonElement.TypeOf(words[i]) != TapeType.Double || Math.Truncate(value) == value)
                {
                    break;
                }
                values[count++] = value;
            }
            if (count == 0)
            {
                return index;
            }
            WriteBatches<double>(values.Slice(0, count), isFirst: false);
            index += 2 * count;
        }
    }
}
