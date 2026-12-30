using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// What <see cref="TapeBuilder.BuildInPlace"/> reads or writes once per document, or once per escaped string: behind one
/// reference, it leaves the registers to the loop.
/// </summary>
internal sealed class InPlaceState
{
    /// <summary>The string buffer: a copy of the input, made by stage 1.</summary>
    public byte[] Strings = [];

    /// <summary>The backslashes of each block of 64 bytes, one bit per byte.</summary>
    public ulong[] Escapes = [];

    /// <summary>The blocks of the input.</summary>
    public int Blocks { get; private set; }

    /// <summary>The structural that opens the first document to build.</summary>
    public int Start;

    /// <summary>The structurals that the documents may read: the last one is a closing bracket.</summary>
    public int Bound;

    /// <summary>The tape words after which a call starts no other document: 0 to build one.</summary>
    public int BatchWords;

    /// <summary>Maximum nesting depth.</summary>
    public int MaxDepth;

    /// <summary>The tape words written.</summary>
    public int TapeLength;

    /// <summary>
    /// The first backslash from <see cref="_from"/> on: there is none between the two. It is true of the input, whatever was
    /// built since, so that a stream does not look for it again at each call: the next one may be at the other end of the input.
    /// </summary>
    public int NextBackslash;

    private int _from;

    /// <summary>Forgets the input before.</summary>
    public void Reset(int blocks)
    {
        Blocks = blocks;
        _from = 0;
        NextBackslash = -1;
    }

    /// <summary>The first backslash from <paramref name="at"/> on.</summary>
    public int BackslashFrom(int at)
    {
        if (at < _from || at > NextBackslash)
        {
            _from = at;
            NextBackslash = FindBackslash(at);
        }
        return NextBackslash;
    }

    /// <summary>The position of the first backslash from <paramref name="from"/> on; <see cref="int.MaxValue"/> when there is none.</summary>
    private int FindBackslash(int from)
    {
        ReadOnlySpan<ulong> escapes = Escapes.AsSpan(0, Blocks);
        int block = from >> 6;
        if ((uint)block >= (uint)escapes.Length)
        {
            return int.MaxValue;
        }
        ulong bits = escapes[block] & (ulong.MaxValue << from);
        while (bits == 0)
        {
            block++;
            if ((uint)block >= (uint)escapes.Length)
            {
                return int.MaxValue;
            }
            bits = escapes[block];
        }
        return (block << 6) + BitOperations.TrailingZeroCount(bits);
    }

    /// <summary>
    /// Unescapes a string where it is, from its first backslash, at <paramref name="escape"/>, to its closing quote, at
    /// <paramref name="end"/>, and sets <see cref="NextBackslash"/>. Returns the new end, or -1 when an escape is invalid.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int Unescape(ReadOnlySpan<byte> buf, int escape, int end)
    {
        int newEnd = StringParser.Parse(buf, escape, Strings, escape);
        if (newEnd < 0)
        {
            return -1;
        }
        // The string parser writes whole vectors, up to 64 bytes past the end: put back what follows the string.
        ReadOnlySpan<byte> after = buf.Slice(end);
        if (Vector256.IsHardwareAccelerated && after.Length >= 64)
        {
            Vector256.Create(after).CopyTo(Strings, end); // without a call, which a copy of any length is
            Vector256.Create(after.Slice(32)).CopyTo(Strings, end + 32);
        }
        else
        {
            after.Slice(0, Math.Min(after.Length, 64)).CopyTo(Strings.AsSpan(end));
        }
        _from = end;
        NextBackslash = FindBackslash(end);
        return newEnd;
    }
}

internal static partial class TapeBuilder
{
    /// <summary>
    /// <see cref="Build{TOffsets}"/> without a look at the strings: stage 1 has copied the input to the string buffer
    /// (<see cref="Stage1.RunWithCopy{T}"/>), and each string stays where it is in the copy. The tape is the same, but for the
    /// offsets of the strings.
    /// </summary>
    /// <param name="buf">The input, below <see cref="TapeType.LongString"/> bytes: a string word then holds any length.</param>
    /// <param name="idx">The structural indices.</param>
    /// <param name="tape">The tape, as in <see cref="Build{TOffsets}"/>.</param>
    /// <param name="state">The other buffers and sizes, and the tape length on return.</param>
    /// <remarks>
    /// <para>
    /// Only whitespace separates a string from the next structural, so the last quote before that one closes the string: its
    /// length is known without reading it. A string holds an escape when the next backslash of the input comes before its
    /// end, which one comparison tells; only these strings are read, from that backslash on.
    /// </para>
    /// <para>
    /// The copy is the cost: it takes the whole input, whitespace and numbers included. The parser chooses this method for the
    /// documents that have text (<see cref="SimdJsonParser.HasText"/>, <see cref="SimdJsonParser.HasPlainText"/>), where it is
    /// up to a third faster on an Apple M4 Pro.
    /// </para>
    /// <para>
    /// A method of its own for the reason that <see cref="BuildDeferred"/> gives: the register allocator. It keeps few of its
    /// variables in registers across a call, and the parameters come first: hence <paramref name="state"/>.
    /// </para>
    /// </remarks>
    public static int BuildInPlace(ReadOnlySpan<byte> buf, uint[] idx, ulong[] tape, InPlaceState state)
    {
        int tp = 1; // tape[0] is the root word, written last; until then it holds the depth (DepthInTape)
        int depth = 0; // without DepthInTape
        ulong frame = 0;
        int pos = state.Start; // next structural
        int at = (int)idx[pos++]; // input offset of the current structural
        int nextEscape = state.BackslashFrom(at); // the first backslash after the strings built so far
        byte c;
        ReadOnlySpan<uint> pair;

        tape[0] = 0;

        c = buf[at];
        if (c != (byte)'{' && c != (byte)'[')
        {
            return 0; // a scalar document
        }
        if (pos > state.Bound)
        {
            return -(int)SimdJsonError.IncompleteArrayOrObject; // no closing bracket after it
        }
        if (c == (byte)'[')
        {
            goto ArrayBegin;
        }

    ObjectBegin:
        if (DepthInTape)
        {
            if (tape[0] >= (uint)state.MaxDepth)
            {
                return -(int)SimdJsonError.DepthExceeded;
            }
            tape[0]++;
        }
        else
        {
            if (depth >= state.MaxDepth)
            {
                return -(int)SimdJsonError.DepthExceeded;
            }
            depth++;
        }
    ObjectOpen:
        tape[tp] = frame; // parent frame, restored when this object closes
        frame = (ulong)(uint)tp << 32;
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
        return -(int)SimdJsonError.InvalidStructure;

    ObjectKey:
        // The colon, the value and, after a string, the comma and the next name: one range check for the four indices, and
        // one for the two words. The slack of both buffers covers those that the end of the document leaves unused.
        {
            ReadOnlySpan<uint> member = new ReadOnlySpan<uint>(idx, pos, 4);
            Span<ulong> words = new Span<ulong>(tape, tp, 2);
            int next = (int)member[0];
            int end = ClosingQuote(buf, next);
            if (end > nextEscape)
            {
                end = state.Unescape(buf, Math.Max(at + 1, nextEscape), end);
                if (end < 0)
                {
                    return -(int)SimdJsonError.InvalidEscape;
                }
                nextEscape = state.NextBackslash;
            }
            words[0] = StringWord(TapeType.Key, at + 1, end);
            if (buf[next] != (byte)':')
            {
                return -(int)SimdJsonError.InvalidStructure;
            }
            at = (int)member[1];
            c = buf[at];
            if (c != (byte)'"')
            {
                tp++;
                pos += 2;
                goto Value;
            }
            next = (int)member[2];
            end = ClosingQuote(buf, next);
            if (end > nextEscape)
            {
                end = state.Unescape(buf, Math.Max(at + 1, nextEscape), end);
                if (end < 0)
                {
                    return -(int)SimdJsonError.InvalidEscape;
                }
                nextEscape = state.NextBackslash;
            }
            words[1] = StringWord(TapeType.String, at + 1, end);
            tp += 2;
            frame += CountOne;
            c = buf[next];
            if (c == (byte)',')
            {
                at = (int)member[3];
                pos += 4;
                if (buf[at] != (byte)'"')
                {
                    return -(int)SimdJsonError.InvalidStructure;
                }
                goto ObjectKey;
            }
            pos += 3;
            if (c != (byte)'}')
            {
                return -(int)SimdJsonError.InvalidStructure;
            }
            goto ObjectEnd;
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
                return -(int)SimdJsonError.InvalidStructure;
            }
            goto ObjectKey;
        }
        pos++;
        if (c != (byte)'}')
        {
            return -(int)SimdJsonError.InvalidStructure;
        }
        goto ObjectEnd;

    Value:
        if (c == (byte)'"')
        {
            int end = ClosingQuote(buf, (int)idx[pos]);
            if (end > nextEscape)
            {
                end = state.Unescape(buf, Math.Max(at + 1, nextEscape), end);
                if (end < 0)
                {
                    return -(int)SimdJsonError.InvalidEscape;
                }
                nextEscape = state.NextBackslash;
            }
            tape[tp++] = StringWord(TapeType.String, at + 1, end);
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
            if ((NumberParser.HasRuns || CallsNumberParser) && (frame & ArrayBit) != 0)
            {
                int run = NumberParser.ParseRun<NoNumberOffsets>(buf, idx, pos - 1, tape, tp);
                if (run < 0)
                {
                    return -(int)SimdJsonError.InvalidNumber;
                }
                tp += 2 * run;
                pos += 2 * (run - 1);
                frame += CountOne * (ulong)(run - 1);
                goto Continue;
            }
            ulong typeWord, value;
            if (!CallsNumberParser || !NumberParser.TryParseShort(buf, at, (int)idx[pos], out typeWord, out value))
            {
                SimdJsonError error = CallsNumberParser
                    ? ParseNumber(buf, at, out typeWord, out value)
                    : NumberParser.Parse(buf, at, out typeWord, out value);
                if (error != SimdJsonError.None)
                {
                    return -(int)error;
                }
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
                return -(int)error;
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
            return -(int)SimdJsonError.InvalidStructure;
        }
        goto ArrayEnd;

    ObjectEnd:
        {
            int start = (int)(frame >> 32);
            ulong count = Math.Min(frame & (ArrayBit - 1), TapeType.MaxCount);
            ulong parent = tape[start];
            tape[start] = TapeType.Make(TapeType.StartObject, (count << 32) | (uint)(tp + 1));
            tape[tp++] = TapeType.Make(TapeType.EndObject, (uint)start);
            frame = parent;
        }
        goto ScopeEnd;

    ArrayBegin:
        if (DepthInTape)
        {
            if (tape[0] >= (uint)state.MaxDepth)
            {
                return -(int)SimdJsonError.DepthExceeded;
            }
            tape[0]++;
        }
        else
        {
            if (depth >= state.MaxDepth)
            {
                return -(int)SimdJsonError.DepthExceeded;
            }
            depth++;
        }
    ArrayOpen:
        tape[tp] = frame; // parent frame, restored when this array closes
        frame = ((ulong)(uint)tp << 32) | ArrayBit;
        tp++;
        at = (int)idx[pos++];
        c = buf[at];
        if (c != (byte)']')
        {
            goto Value;
        }

    ArrayEnd:
        {
            int start = (int)(frame >> 32);
            ulong count = Math.Min(frame & (ArrayBit - 1), TapeType.MaxCount);
            ulong parent = tape[start];
            tape[start] = TapeType.Make(TapeType.StartArray, (count << 32) | (uint)(tp + 1));
            tape[tp++] = TapeType.Make(TapeType.EndArray, (uint)start);
            frame = parent;
        }

    ScopeEnd:
        if (DepthInTape)
        {
            // The root's parent frame is 0; any other frame holds a tape index of at least 1.
            if (frame == 0)
            {
                goto DocumentEnd;
            }
            tape[0]--;
        }
        else
        {
            depth--;
            if (depth == 0)
            {
                goto DocumentEnd;
            }
        }
        if (pos >= state.Bound)
        {
            return -(int)SimdJsonError.IncompleteArrayOrObject;
        }
        goto Continue;

    DocumentEnd:
        // As in BuildNext: the closing root word holds the structural after the document, and the next document follows on
        // the tape, past the test of the depth, while the call has written fewer than BatchWords words.
        tape[tp++] = TapeType.Make(TapeType.Root, (uint)pos);
        if (pos < state.Bound && tp < state.BatchWords)
        {
            at = (int)idx[pos];
            c = buf[at];
            if (c == (byte)'{' || c == (byte)'[')
            {
                pos++;
                if (!DepthInTape)
                {
                    depth = 1;
                }
                if (c == (byte)'{')
                {
                    goto ObjectOpen;
                }
                goto ArrayOpen;
            }
        }
        tape[0] = TapeType.Make(TapeType.Root, (uint)tape[1] + 1);
        state.TapeLength = tp;
        return pos;
    }

    /// <summary>
    /// Whether <see cref="BuildInPlace"/> converts short numbers inline and calls the parser for the others and for arrays, as
    /// <see cref="BuildNext{TOffsets}"/> does: on x64. The whole number parser, inlined, takes registers that the loop needs
    /// there (15 of them, 31 on ARM64): without it, D. Lemire's records take 13% less cycles and twitter 7% less, on Zen 4.
    /// </summary>
    private static bool CallsNumberParser => Vector256.IsHardwareAccelerated;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SimdJsonError ParseNumber(ReadOnlySpan<byte> buf, int at, out ulong typeWord, out ulong value)
        => NumberParser.Parse(buf, at, out typeWord, out value);

    /// <summary>The position of the quote that closes the string before the structural at <paramref name="next"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ClosingQuote(ReadOnlySpan<byte> buf, int next)
    {
        int end = next - 1;
        if (buf[end] == (byte)'"')
        {
            return end;
        }
        // Whitespace first, as at the end of an indented object: the last quote of the 16 bytes before it.
        if (end >= 16)
        {
            ulong quotes = ByteMask.Of(Vector128.Equals(Vector128.Create(buf.Slice(end - 16, 16)), Vector128.Create((byte)'"')));
            if (quotes != 0)
            {
                return end - 16 + ByteMask.Last(quotes);
            }
        }
        return ClosingQuoteFar(buf, end);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ClosingQuoteFar(ReadOnlySpan<byte> buf, int end) => buf.Slice(0, end).LastIndexOf((byte)'"');

    /// <summary>The word of the string from <paramref name="start"/> to <paramref name="end"/> in the string buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong StringWord(byte type, int start, int end)
        => TapeType.Make(type, ((ulong)(uint)(end - start) << TapeType.StringLengthShift) | (uint)start);
}
