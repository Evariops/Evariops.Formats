using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SimdJson.Internal;

/// <summary>
/// Stage 2: walks the structural indices and builds the tape (iterative state machine, simdjson's tape_builder).
/// </summary>
/// <remarks>
/// <para>
/// The open container is described by a 64-bit frame kept in a register:
/// bits 0-30 = tape index of the opening word, bit 31 = is array, bits 32-63 = element count.
/// While a container is open, its opening word holds the frame of the enclosing container; the final
/// opening word is written when the container closes. No separate stack is needed.
/// </para>
/// <para>
/// Every buffer access is bounds-checked. The checks never fail for inputs accepted by stage 1: the document
/// ends with the closing bracket of its root (checked first), so every value is followed by another structural,
/// and the buffers are sized from the bounds documented in <see cref="SimdJsonParser"/>. Structural indices are
/// read two at a time where the grammar allows it (one range check for both); the second may be the first entry
/// past the last structural, which the slack of the index buffer covers (<see cref="Stage1.IndexSlack"/>).
/// </para>
/// </remarks>
internal static class TapeBuilder
{
    private const ulong ArrayBit = 1UL << 31;
    private const ulong CountOne = 1UL << 32;

    /// <summary>Builds the tape of a document whose root is an object or an array.</summary>
    /// <param name="buf">The input.</param>
    /// <param name="idx">The structural indices (the first <paramref name="n"/> entries are valid).</param>
    /// <param name="n">The number of structurals found by stage 1.</param>
    /// <param name="tape">The tape; at least <c>min(buf.Length + 3, 2 * n + 2)</c> words plus 8.</param>
    /// <param name="strings">The string buffer; at least <c>buf.Length + 128</c> bytes.</param>
    /// <param name="maxDepth">Maximum nesting depth.</param>
    /// <param name="tapeLength">Number of tape words written.</param>
    /// <remarks>
    /// <para>
    /// Layout, chosen by measurement (the JIT has 15 general-purpose registers for a dozen loop-carried values):
    /// string values of objects have their own site, which continues in the object directly; every other value
    /// (array values, numbers, literals, nested containers) goes through one shared site followed by
    /// <c>Continue</c>, which dispatches on the array bit of the frame. The string parser is thus inlined three
    /// times and the number parser once (number-heavy documents lose 5% to 25% when it is a call).
    /// </para>
    /// <para>
    /// The buffers are arrays rather than spans: a bounds check then reads the length from the array header, so each
    /// buffer needs one register instead of two.
    /// </para>
    /// </remarks>
    public static SimdJsonError Build(ReadOnlySpan<byte> buf, uint[] idx, int n, ulong[] tape, byte[] strings, int maxDepth, out int tapeLength)
    {
        int tp = 1; // tape[0] is the root word, written last
        int sp = 0;
        int depth = 0;
        ulong frame = 0;
        int pos = 1; // next structural
        int at; // input offset of the current structural
        byte c;
        ReadOnlySpan<uint> pair;

        tapeLength = 0;

        c = buf[(int)idx[0]];
        byte last = buf[(int)idx[n - 1]];
        if (c == (byte)'{')
        {
            // Every value below is followed by another structural as long as the document ends with
            // a closing bracket: this is what keeps the reads of the next structural in range.
            if (last != (byte)'}')
            {
                return SimdJsonError.IncompleteArrayOrObject;
            }
            goto ObjectBegin;
        }
        if (c != (byte)'[' || last != (byte)']')
        {
            return c == (byte)'[' ? SimdJsonError.IncompleteArrayOrObject : SimdJsonError.TapeError;
        }
        goto ArrayBegin;

    ObjectBegin:
        if (depth >= maxDepth)
        {
            return SimdJsonError.DepthError;
        }
        depth++;
        tape[tp] = frame; // parent frame, restored when this object closes
        frame = (uint)tp;
        tp++;
        at = (int)idx[pos++];
        c = buf[at];
        if (c == (byte)'"')
        {
            goto ObjectKey;
        }
        if (c == (byte)'}')
        {
            goto ObjectEnd;
        }
        return SimdJsonError.TapeError;

    ObjectKey:
        {
            int end = StringParser.Parse(buf, at + 1, strings, sp);
            if (end < 0)
            {
                return SimdJsonError.StringError;
            }
            int length = end - sp;
            if ((uint)length < TapeType.LongString)
            {
                tape[tp++] = TapeType.Make(TapeType.Key, ((ulong)(uint)length << TapeType.StringLengthShift) | (uint)sp);
                sp = end;
            }
            else
            {
                tape[tp++] = LongStringWord(TapeType.Key, strings, sp, length);
                sp = end + 4;
            }
        }
        // The colon and the value: one range check for both indices.
        pair = new ReadOnlySpan<uint>(idx, pos, 2);
        if (buf[(int)pair[0]] != (byte)':')
        {
            return SimdJsonError.TapeError;
        }
        at = (int)pair[1];
        pos += 2;
        c = buf[at];
        if (c != (byte)'"')
        {
            goto Value;
        }

        // String values of objects have their own site, which continues in the object without testing the frame.
        {
            int end = StringParser.Parse(buf, at + 1, strings, sp);
            if (end < 0)
            {
                return SimdJsonError.StringError;
            }
            int length = end - sp;
            if ((uint)length < TapeType.LongString)
            {
                tape[tp++] = TapeType.Make(TapeType.String, ((ulong)(uint)length << TapeType.StringLengthShift) | (uint)sp);
                sp = end;
            }
            else
            {
                tape[tp++] = LongStringWord(TapeType.String, strings, sp, length);
                sp = end + 4;
            }
        }

    ObjectContinue:
        // The next structural is never the last one here, so the one after it exists (the index buffer has slack
        // past the last structural in any case): read both indices with one range check.
        frame += CountOne;
        pair = new ReadOnlySpan<uint>(idx, pos, 2);
        c = buf[(int)pair[0]];
        if (c == (byte)',')
        {
            at = (int)pair[1];
            pos += 2;
            if (buf[at] != (byte)'"')
            {
                return SimdJsonError.TapeError;
            }
            goto ObjectKey;
        }
        pos++;
        if (c != (byte)'}')
        {
            return SimdJsonError.TapeError;
        }
        goto ObjectEnd;

    Value:
        if (c == (byte)'"')
        {
            int end = StringParser.Parse(buf, at + 1, strings, sp);
            if (end < 0)
            {
                return SimdJsonError.StringError;
            }
            int length = end - sp;
            if ((uint)length < TapeType.LongString)
            {
                tape[tp++] = TapeType.Make(TapeType.String, ((ulong)(uint)length << TapeType.StringLengthShift) | (uint)sp);
                sp = end;
            }
            else
            {
                tape[tp++] = LongStringWord(TapeType.String, strings, sp, length);
                sp = end + 4;
            }
        }
        else if (c == (byte)'{')
        {
            goto ObjectBegin;
        }
        else if (c == (byte)'[')
        {
            goto ArrayBegin;
        }
        else if ((uint)(c - '0') <= 9 || c == (byte)'-')
        {
            // Inlined at this single site: number-heavy documents gain up to 25% over a call.
            SimdJsonError error = NumberParser.Parse(buf, at, out ulong typeWord, out ulong value);
            if (error != SimdJsonError.None)
            {
                return error;
            }
            Span<ulong> two = tape.AsSpan(tp, 2);
            two[0] = typeWord;
            two[1] = value;
            tp += 2;
        }
        else
        {
            SimdJsonError error = ParseLiteral(c, buf, at, out ulong word);
            if (error != SimdJsonError.None)
            {
                return error;
            }
            tape[tp++] = word;
        }

    Continue:
        if ((frame & ArrayBit) == 0)
        {
            goto ObjectContinue;
        }
        frame += CountOne;
        pair = new ReadOnlySpan<uint>(idx, pos, 2);
        c = buf[(int)pair[0]];
        if (c == (byte)',')
        {
            at = (int)pair[1];
            pos += 2;
            c = buf[at];
            goto Value;
        }
        pos++;
        if (c != (byte)']')
        {
            return SimdJsonError.TapeError;
        }
        goto ArrayEnd;

    ObjectEnd:
        {
            int start = (int)(uint)frame;
            ulong count = Math.Min(frame >> 32, TapeType.MaxCount);
            ulong parent = tape[start];
            tape[start] = TapeType.Make(TapeType.StartObject, (count << 32) | (uint)(tp + 1));
            tape[tp++] = TapeType.Make(TapeType.EndObject, (uint)start);
            frame = parent;
        }
        goto ScopeEnd;

    ArrayBegin:
        if (depth >= maxDepth)
        {
            return SimdJsonError.DepthError;
        }
        depth++;
        tape[tp] = frame; // parent frame, restored when this array closes
        frame = (uint)tp | ArrayBit;
        tp++;
        at = (int)idx[pos++];
        c = buf[at];
        if (c != (byte)']')
        {
            goto Value;
        }

    ArrayEnd:
        {
            int start = (int)(frame & (ArrayBit - 1));
            ulong count = Math.Min(frame >> 32, TapeType.MaxCount);
            ulong parent = tape[start];
            tape[start] = TapeType.Make(TapeType.StartArray, (count << 32) | (uint)(tp + 1));
            tape[tp++] = TapeType.Make(TapeType.EndArray, (uint)start);
            frame = parent;
        }

    ScopeEnd:
        depth--;
        if (depth == 0)
        {
            goto DocumentEnd;
        }
        if (pos >= n)
        {
            return SimdJsonError.IncompleteArrayOrObject;
        }
        goto Continue;

    DocumentEnd:
        if (pos != n)
        {
            return SimdJsonError.TrailingContent;
        }
        tape[0] = TapeType.Make(TapeType.Root, (uint)(tp + 1));
        tape[tp++] = TapeType.Make(TapeType.Root, 0);
        tapeLength = tp;
        return SimdJsonError.None;
    }

    /// <summary>
    /// Builds the tape of a document whose root is a scalar. The scalar is the last structural, so it is parsed
    /// from <paramref name="scratch"/>, a copy padded with spaces: number and literal parsing can then look past it.
    /// </summary>
    public static SimdJsonError BuildScalarDocument(ReadOnlySpan<byte> buf, ReadOnlySpan<uint> idx, Span<ulong> tape, byte[] strings, Span<byte> scratch, out int tapeLength)
    {
        tapeLength = 0;
        if (idx.Length != 1)
        {
            return SimdJsonError.TrailingContent;
        }

        ReadOnlySpan<byte> value = buf.Slice((int)idx[0]);
        scratch = scratch.Slice(0, value.Length + 64);
        value.CopyTo(scratch);
        scratch.Slice(value.Length).Fill((byte)' ');

        int words;
        if (scratch[0] == (byte)'"')
        {
            int end = StringParser.ParseGeneral(scratch, 1, strings, 0);
            if (end < 0)
            {
                return SimdJsonError.StringError;
            }
            tape[1] = (uint)end < TapeType.LongString
                ? TapeType.Make(TapeType.String, (ulong)(uint)end << TapeType.StringLengthShift)
                : LongStringWord(TapeType.String, strings, 0, end);
            words = 1;
        }
        else
        {
            SimdJsonError error = ParsePrimitive(scratch[0], scratch, 0, out ulong word0, out ulong word1, out words);
            if (error != SimdJsonError.None)
            {
                return error;
            }
            tape[1] = word0;
            tape[2] = word1;
        }

        int tp = 1 + words;
        tape[0] = TapeType.Make(TapeType.Root, (uint)(tp + 1));
        tape[tp++] = TapeType.Make(TapeType.Root, 0);
        tapeLength = tp;
        return SimdJsonError.None;
    }

    /// <summary>
    /// Tape word of a string of 32 MiB or more (<paramref name="length"/> bytes at <paramref name="offset"/>): moves the
    /// content 4 bytes up and stores the length before it. The string buffer has room for it: such a string takes at
    /// least 32 MiB of input, and the buffer slack covers the 4 extra bytes of every one of them.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong LongStringWord(byte type, byte[] strings, int offset, int length)
    {
        strings.AsSpan(offset, length).CopyTo(strings.AsSpan(offset + 4));
        BinaryPrimitives.WriteInt32LittleEndian(strings.AsSpan(offset, 4), length);
        return TapeType.Make(type, ((ulong)TapeType.LongString << TapeType.StringLengthShift) | (uint)(offset + 4));
    }

    // "true", "alse" (of "false") and "null" read as little-endian 32-bit integers.
    private const uint TrueLiteral = 0x65757274u;
    private const uint AlseLiteral = 0x65736c61u;
    private const uint NullLiteral = 0x6c6c756eu;

    /// <summary>
    /// Parses a number or a literal (not a string) into one or two tape words.
    /// The value is never the last byte of <paramref name="buf"/>: a terminating byte exists after it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SimdJsonError ParsePrimitive(byte c, ReadOnlySpan<byte> buf, int p, out ulong word0, out ulong word1, out int words)
    {
        if ((uint)(c - '0') <= 9 || c == (byte)'-')
        {
            words = 2;
            return NumberParser.Parse(buf, p, out word0, out word1);
        }
        words = 1;
        word1 = 0;
        return ParseLiteral(c, buf, p, out word0);
    }

    /// <summary>true / false / null. If the literal matches, the byte after it is before the next structural.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SimdJsonError ParseLiteral(byte c, ReadOnlySpan<byte> buf, int p, out ulong word)
    {
        switch (c)
        {
            case (byte)'t':
                word = TapeType.Make(TapeType.True, 0);
                return buf.Length - p >= 5
                    && BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(p, 4)) == TrueLiteral
                    && CharTables.IsStructuralOrWhitespace(buf[p + 4])
                    ? SimdJsonError.None : SimdJsonError.TrueAtomError;
            case (byte)'f':
                word = TapeType.Make(TapeType.False, 0);
                return buf.Length - p >= 6
                    && BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(p + 1, 4)) == AlseLiteral
                    && CharTables.IsStructuralOrWhitespace(buf[p + 5])
                    ? SimdJsonError.None : SimdJsonError.FalseAtomError;
            case (byte)'n':
                word = TapeType.Make(TapeType.Null, 0);
                return buf.Length - p >= 5
                    && BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(p, 4)) == NullLiteral
                    && CharTables.IsStructuralOrWhitespace(buf[p + 4])
                    ? SimdJsonError.None : SimdJsonError.NullAtomError;
            default:
                word = 0;
                return SimdJsonError.TapeError;
        }
    }
}
