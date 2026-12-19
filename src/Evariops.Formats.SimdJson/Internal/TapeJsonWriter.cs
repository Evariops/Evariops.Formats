namespace Evariops.Formats.SimdJson.Internal;

/// <summary>Writes a tape range back to minified JSON.</summary>
internal static class TapeJsonWriter
{
    /// <summary>Writes the value at tape <paramref name="index"/>.</summary>
    /// <remarks>
    /// Brackets go through <see cref="SimdJsonWriter.WriteRaw"/>, which counts no depth: the tape is valid and walked
    /// without recursion, and a document parsed with a larger maximum depth than the writer's must still be written.
    /// </remarks>
    public static void Write(SimdJsonDocument doc, int index, ref SimdJsonWriter writer)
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

            if (type == TapeType.EndObject)
            {
                writer.WriteRaw("}"u8);
                needComma = true;
                i++;
                continue;
            }
            if (type == TapeType.EndArray)
            {
                writer.WriteRaw("]"u8);
                needComma = true;
                i++;
                continue;
            }

            if (needComma)
            {
                writer.WriteRaw(","u8);
            }

            switch (type)
            {
                case TapeType.StartObject:
                    writer.WriteRaw("{"u8);
                    needComma = false;
                    i++;
                    continue;
                case TapeType.StartArray:
                    writer.WriteRaw("["u8);
                    needComma = false;
                    i++;
                    continue;
                case TapeType.Key:
                    writer.WriteValidUtf8String(SimdJsonElement.StringAt(strings, word));
                    writer.WriteRaw(":"u8);
                    needComma = false;
                    i++;
                    continue;
                case TapeType.String:
                    writer.WriteValidUtf8String(SimdJsonElement.StringAt(strings, word));
                    i++;
                    break;
                case TapeType.Int64:
                    writer.WriteNumber((long)tape[i + 1]);
                    i += 2;
                    break;
                case TapeType.UInt64:
                    writer.WriteNumber(tape[i + 1]);
                    i += 2;
                    break;
                case TapeType.Double:
                    writer.WriteDocumentDouble(BitConverter.UInt64BitsToDouble(tape[i + 1]));
                    i += 2;
                    break;
                case TapeType.True:
                    writer.WriteRaw("true"u8);
                    i++;
                    break;
                case TapeType.False:
                    writer.WriteRaw("false"u8);
                    i++;
                    break;
                case TapeType.Null:
                    writer.WriteRaw("null"u8);
                    i++;
                    break;
                default:
                    throw new InvalidOperationException("Corrupted tape.");
            }

            needComma = true;
        }
    }
}
