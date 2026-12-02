using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace SimdJson.Internal;

/// <summary>Writes a tape range back to minified JSON.</summary>
internal static class TapeJsonWriter
{
    private static readonly SearchValues<byte> s_needsEscape = SearchValues.Create(BuildNeedsEscape());

    public static void Write(SimdJsonDocument doc, int index, IBufferWriter<byte> writer)
    {
        int end = SimdJsonElement.NextIndex(doc, index);
        // A value that comes right after '{' or ',' in an object is a key: track whether the next string is a key.
        // inObject[depth] stores the container kind; afterKey tells whether a ':' was just written.
        Span<bool> inObjectStack = stackalloc bool[64];
        bool[]? rented = null;
        int depth = 0;
        bool needComma = false;
        bool expectKey = false;

        try
        {
            int i = index;
            while (i < end)
            {
                ulong word = SimdJsonElement.Word(doc, i);
                byte type = SimdJsonElement.TypeOf(word);

                if (type == TapeType.EndObject || type == TapeType.EndArray)
                {
                    WriteByte(writer, type);
                    depth--;
                    needComma = true;
                    expectKey = depth > 0 && inObjectStack[depth - 1];
                    i++;
                    continue;
                }

                if (needComma)
                {
                    WriteByte(writer, (byte)',');
                }

                if (expectKey)
                {
                    WriteString(writer, SimdJsonElement.StringAt(doc, word));
                    WriteByte(writer, (byte)':');
                    expectKey = false;
                    needComma = false;
                    i++;
                    continue;
                }

                switch (type)
                {
                    case TapeType.StartObject:
                    case TapeType.StartArray:
                        if (depth == inObjectStack.Length)
                        {
                            bool[] bigger = ArrayPool<bool>.Shared.Rent(depth * 2);
                            inObjectStack.CopyTo(bigger);
                            if (rented is not null)
                            {
                                ArrayPool<bool>.Shared.Return(rented);
                            }
                            rented = bigger;
                            inObjectStack = bigger;
                        }
                        bool isObject = type == TapeType.StartObject;
                        inObjectStack[depth++] = isObject;
                        WriteByte(writer, type);
                        needComma = false;
                        expectKey = isObject;
                        i++;
                        continue;
                    case TapeType.String:
                        WriteString(writer, SimdJsonElement.StringAt(doc, word));
                        i++;
                        break;
                    case TapeType.Int64:
                        WriteFormattable(writer, (long)SimdJsonElement.Word(doc, i + 1));
                        i += 2;
                        break;
                    case TapeType.UInt64:
                        WriteFormattable(writer, SimdJsonElement.Word(doc, i + 1));
                        i += 2;
                        break;
                    case TapeType.Double:
                        WriteFormattable(writer, BitConverter.UInt64BitsToDouble(SimdJsonElement.Word(doc, i + 1)));
                        i += 2;
                        break;
                    case TapeType.True:
                        WriteBytes(writer, "true"u8);
                        i++;
                        break;
                    case TapeType.False:
                        WriteBytes(writer, "false"u8);
                        i++;
                        break;
                    case TapeType.Null:
                        WriteBytes(writer, "null"u8);
                        i++;
                        break;
                    default:
                        throw new InvalidOperationException("Corrupted tape.");
                }

                needComma = true;
                expectKey = depth > 0 && inObjectStack[depth - 1];
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<bool>.Shared.Return(rented);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteByte(IBufferWriter<byte> writer, byte value)
    {
        writer.GetSpan(1)[0] = value;
        writer.Advance(1);
    }

    private static void WriteBytes(IBufferWriter<byte> writer, ReadOnlySpan<byte> value)
    {
        value.CopyTo(writer.GetSpan(value.Length));
        writer.Advance(value.Length);
    }

    private static void WriteFormattable<T>(IBufferWriter<byte> writer, T value)
        where T : IUtf8SpanFormattable
    {
        Span<byte> span = writer.GetSpan(32);
        if (!value.TryFormat(span, out int written, default, CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException("Number formatting failed.");
        }
        writer.Advance(written);
    }

    private static void WriteString(IBufferWriter<byte> writer, ReadOnlySpan<byte> value)
    {
        WriteByte(writer, (byte)'"');
        while (true)
        {
            int special = value.IndexOfAny(s_needsEscape);
            ReadOnlySpan<byte> plain = special < 0 ? value : value[..special];
            if (!plain.IsEmpty)
            {
                WriteBytes(writer, plain);
            }
            if (special < 0)
            {
                break;
            }

            byte c = value[special];
            switch (c)
            {
                case (byte)'"': WriteBytes(writer, "\\\""u8); break;
                case (byte)'\\': WriteBytes(writer, "\\\\"u8); break;
                case (byte)'\b': WriteBytes(writer, "\\b"u8); break;
                case (byte)'\f': WriteBytes(writer, "\\f"u8); break;
                case (byte)'\n': WriteBytes(writer, "\\n"u8); break;
                case (byte)'\r': WriteBytes(writer, "\\r"u8); break;
                case (byte)'\t': WriteBytes(writer, "\\t"u8); break;
                default:
                    Span<byte> span = writer.GetSpan(6);
                    "\\u00"u8.CopyTo(span);
                    span[4] = (byte)"0123456789abcdef"[c >> 4];
                    span[5] = (byte)"0123456789abcdef"[c & 0xF];
                    writer.Advance(6);
                    break;
            }
            value = value[(special + 1)..];
        }
        WriteByte(writer, (byte)'"');
    }

    private static byte[] BuildNeedsEscape()
    {
        var bytes = new List<byte> { (byte)'"', (byte)'\\' };
        for (int c = 0; c < 0x20; c++)
        {
            bytes.Add((byte)c);
        }
        return [.. bytes];
    }
}
