using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SimdJson.Internal;

/// <summary>Pointers to the buffers used by stage 2. All buffers are pinned and owned by the parser.</summary>
internal unsafe struct Stage2Buffers
{
    public uint* Structurals;
    public ulong* Tape;
    public byte* Strings;
    public ulong* Open;     // frames of the enclosing containers (see TapeBuilder)
    public int MaxDepth;
    public byte* Scratch;   // padded copy of a root scalar
    public int ScratchLength;
}

/// <summary>
/// Stage 2: walks the structural indices and builds the tape (iterative state machine, simdjson's tape_builder).
/// </summary>
/// <remarks>
/// The open container is described by a 64-bit frame kept in a register:
/// bits 0-30 = tape index of the opening word, bit 31 = is array, bits 32-63 = element count.
/// Enclosing frames are pushed to <see cref="Stage2Buffers.Open"/>.
/// </remarks>
internal static unsafe class TapeBuilder
{
    private const ulong ArrayBit = 1UL << 31;
    private const ulong CountOne = 1UL << 32;

    public static SimdJsonError Build(byte* buf, int len, int n, in Stage2Buffers b, out int tapeLength)
    {
        uint* idx = b.Structurals;
        ulong* tape = b.Tape;
        byte* strings = b.Strings;
        byte* sp = strings;
        ulong* open = b.Open;
        int maxDepth = b.MaxDepth;
        byte* end = buf + len;

        int tp = 1; // tape[0] is the root word, written last
        int depth = 0;
        ulong frame = 0;
        int pos = 0;
        byte c;

        tapeLength = 0;

        c = buf[idx[pos++]];
        if (c == (byte)'{')
        {
            // Every value below is followed by another structural as long as the document ends with
            // a closing bracket: this is what makes reading the next structural always safe.
            if (buf[idx[n - 1]] != (byte)'}')
            {
                return SimdJsonError.IncompleteArrayOrObject;
            }
            goto ObjectBegin;
        }
        if (c == (byte)'[')
        {
            if (buf[idx[n - 1]] != (byte)']')
            {
                return SimdJsonError.IncompleteArrayOrObject;
            }
            goto ArrayBegin;
        }

        // Root scalar.
        if (n != 1)
        {
            return SimdJsonError.TrailingContent;
        }
        {
            long r = ParseRootScalar(buf, len, idx[0], tape + tp, sp, strings, b.Scratch, b.ScratchLength);
            if (r < 0)
            {
                return (SimdJsonError)(-r);
            }
            tp += (int)r;
        }
        goto DocumentEnd;

    ObjectBegin:
        if (depth >= maxDepth)
        {
            return SimdJsonError.DepthError;
        }
        open[depth++] = frame;
        frame = (uint)tp;
        tape[tp++] = TapeType.Make(TapeType.StartObject, 0);
        c = buf[idx[pos++]];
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
            byte* dst = sp + 4;
            byte* keyEnd = StringParser.Parse(buf + idx[pos - 1] + 1, end, dst);
            if (keyEnd == null)
            {
                return SimdJsonError.StringError;
            }
            Unsafe.WriteUnaligned(sp, (int)(keyEnd - dst));
            tape[tp++] = TapeType.Make(TapeType.String, (ulong)(sp - strings));
            sp = keyEnd;
        }
        if (buf[idx[pos++]] != (byte)':')
        {
            return SimdJsonError.TapeError;
        }
        c = buf[idx[pos++]];
        if (c == (byte)'"')
        {
            byte* dst = sp + 4;
            byte* strEnd = StringParser.Parse(buf + idx[pos - 1] + 1, end, dst);
            if (strEnd == null)
            {
                return SimdJsonError.StringError;
            }
            Unsafe.WriteUnaligned(sp, (int)(strEnd - dst));
            tape[tp++] = TapeType.Make(TapeType.String, (ulong)(sp - strings));
            sp = strEnd;
        }
        else if (c == (byte)'{')
        {
            goto ObjectBegin;
        }
        else if (c == (byte)'[')
        {
            goto ArrayBegin;
        }
        else
        {
            int words = ParsePrimitive(c, buf + idx[pos - 1], end, tape + tp);
            if (words <= 0)
            {
                return (SimdJsonError)(-words);
            }
            tp += words;
        }

    ObjectContinue:
        frame += CountOne;
        c = buf[idx[pos++]];
        if (c == (byte)',')
        {
            if (buf[idx[pos++]] != (byte)'"')
            {
                return SimdJsonError.TapeError;
            }
            goto ObjectKey;
        }
        if (c != (byte)'}')
        {
            return SimdJsonError.TapeError;
        }

    ObjectEnd:
        {
            int start = (int)(uint)frame;
            ulong count = Math.Min(frame >> 32, TapeType.MaxCount);
            tape[start] = TapeType.Make(TapeType.StartObject, (count << 32) | (uint)(tp + 1));
            tape[tp++] = TapeType.Make(TapeType.EndObject, (uint)start);
        }
        goto ScopeEnd;

    ArrayBegin:
        if (depth >= maxDepth)
        {
            return SimdJsonError.DepthError;
        }
        open[depth++] = frame;
        frame = (uint)tp | ArrayBit;
        tape[tp++] = TapeType.Make(TapeType.StartArray, 0);
        c = buf[idx[pos++]];
        if (c == (byte)']')
        {
            goto ArrayEnd;
        }

    ArrayValue:
        if (c == (byte)'"')
        {
            byte* dst = sp + 4;
            byte* strEnd = StringParser.Parse(buf + idx[pos - 1] + 1, end, dst);
            if (strEnd == null)
            {
                return SimdJsonError.StringError;
            }
            Unsafe.WriteUnaligned(sp, (int)(strEnd - dst));
            tape[tp++] = TapeType.Make(TapeType.String, (ulong)(sp - strings));
            sp = strEnd;
        }
        else if (c == (byte)'{')
        {
            goto ObjectBegin;
        }
        else if (c == (byte)'[')
        {
            goto ArrayBegin;
        }
        else
        {
            int words = ParsePrimitive(c, buf + idx[pos - 1], end, tape + tp);
            if (words <= 0)
            {
                return (SimdJsonError)(-words);
            }
            tp += words;
        }

    ArrayContinue:
        frame += CountOne;
        c = buf[idx[pos++]];
        if (c == (byte)',')
        {
            c = buf[idx[pos++]];
            goto ArrayValue;
        }
        if (c != (byte)']')
        {
            return SimdJsonError.TapeError;
        }

    ArrayEnd:
        {
            int start = (int)(frame & (ArrayBit - 1));
            ulong count = Math.Min(frame >> 32, TapeType.MaxCount);
            tape[start] = TapeType.Make(TapeType.StartArray, (count << 32) | (uint)(tp + 1));
            tape[tp++] = TapeType.Make(TapeType.EndArray, (uint)start);
        }

    ScopeEnd:
        frame = open[--depth];
        if (depth == 0)
        {
            goto DocumentEnd;
        }
        if (pos >= n)
        {
            return SimdJsonError.IncompleteArrayOrObject;
        }
        if ((frame & ArrayBit) != 0)
        {
            goto ArrayContinue;
        }
        goto ObjectContinue;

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

    // "true", "alse" (of "false") and "null" read as little-endian 32-bit integers.
    private const uint TrueLiteral = 0x65757274u;
    private const uint AlseLiteral = 0x65736c61u;
    private const uint NullLiteral = 0x6c6c756eu;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadLiteral(byte* p)
    {
        uint value = Unsafe.ReadUnaligned<uint>(p);
        return BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value);
    }

    /// <summary>
    /// Parses a number or literal (not a string). Returns the number of tape words written, or -error.
    /// The value is never the last structural, so a terminating byte exists before <paramref name="end"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ParsePrimitive(byte c, byte* p, byte* end, ulong* tape)
    {
        if ((uint)(c - '0') <= 9 || c == (byte)'-')
        {
            SimdJsonError error = NumberParser.Parse(p, end, tape);
            return error == SimdJsonError.None ? 2 : -(int)error;
        }
        return ParseLiteral(c, p, end, tape);
    }

    /// <summary>true / false / null. If the literal matches, the byte after it is before the next structural.</summary>
    private static int ParseLiteral(byte c, byte* p, byte* end, ulong* tape)
    {
        switch (c)
        {
            case (byte)'t':
                if (end - p < 4 || ReadLiteral(p) != TrueLiteral || !CharTables.IsStructuralOrWhitespace(p[4]))
                {
                    return -(int)SimdJsonError.TrueAtomError;
                }
                *tape = TapeType.Make(TapeType.True, 0);
                return 1;
            case (byte)'f':
                if (end - p < 5 || ReadLiteral(p + 1) != AlseLiteral || !CharTables.IsStructuralOrWhitespace(p[5]))
                {
                    return -(int)SimdJsonError.FalseAtomError;
                }
                *tape = TapeType.Make(TapeType.False, 0);
                return 1;
            case (byte)'n':
                if (end - p < 4 || ReadLiteral(p) != NullLiteral || !CharTables.IsStructuralOrWhitespace(p[4]))
                {
                    return -(int)SimdJsonError.NullAtomError;
                }
                *tape = TapeType.Make(TapeType.Null, 0);
                return 1;
            default:
                return -(int)SimdJsonError.TapeError;
        }
    }

    /// <summary>
    /// A root scalar is the last structural, so it is parsed from a copy padded with spaces:
    /// number and literal parsing can then look past the value. Returns the tape words written, or -error.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ParseRootScalar(byte* buf, int len, uint start, ulong* tape, byte* sp, byte* strings, byte* scratch, int scratchLength)
    {
        int remaining = len - (int)start;
        if (remaining + 64 > scratchLength)
        {
            return -(int)SimdJsonError.Capacity; // the parser sizes the scratch buffer; never happens
        }
        Unsafe.CopyBlockUnaligned(scratch, buf + start, (uint)remaining);
        Unsafe.InitBlockUnaligned(scratch + remaining, (byte)' ', 64);
        byte* scratchEnd = scratch + remaining + 64;

        if (scratch[0] == (byte)'"')
        {
            byte* dst = sp + 4;
            byte* strEnd = StringParser.Parse(scratch + 1, scratchEnd, dst);
            if (strEnd == null)
            {
                return -(int)SimdJsonError.StringError;
            }
            Unsafe.WriteUnaligned(sp, (int)(strEnd - dst));
            *tape = TapeType.Make(TapeType.String, (ulong)(sp - strings));
            return 1;
        }

        int r = ParsePrimitive(scratch[0], scratch, scratchEnd, tape);
        return r;
    }
}
