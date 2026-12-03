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
        ulong[] tape = doc.Tape;
        byte[] strings = doc.Strings;
        int end = SimdJsonElement.NextIndex(tape, index);

        // Property names have their own tape type, so the tape alone says where commas and colons go:
        // a comma precedes every value or name except the first of a container and a value after its name.
        bool needComma = false;
        int i = index;
        while (i < end)
        {
            ulong word = tape[i];
            byte type = SimdJsonElement.TypeOf(word);

            if (type == TapeType.EndObject || type == TapeType.EndArray)
            {
                WriteByte(writer, type);
                needComma = true;
                i++;
                continue;
            }

            if (needComma)
            {
                WriteByte(writer, (byte)',');
            }

            switch (type)
            {
                case TapeType.StartObject:
                case TapeType.StartArray:
                    WriteByte(writer, type);
                    needComma = false;
                    i++;
                    continue;
                case TapeType.Key:
                    WriteString(writer, SimdJsonElement.StringAt(strings, word));
                    WriteByte(writer, (byte)':');
                    needComma = false;
                    i++;
                    continue;
                case TapeType.String:
                    WriteString(writer, SimdJsonElement.StringAt(strings, word));
                    i++;
                    break;
                case TapeType.Int64:
                    WriteFormattable(writer, (long)tape[i + 1]);
                    i += 2;
                    break;
                case TapeType.UInt64:
                    WriteFormattable(writer, tape[i + 1]);
                    i += 2;
                    break;
                case TapeType.Double:
                    WriteFormattable(writer, BitConverter.UInt64BitsToDouble(tape[i + 1]));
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
