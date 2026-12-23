using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>The sizes reported by <see cref="TapeBuilder.BuildDeferred"/>.</summary>
/// <param name="tapeLength">Number of tape words written.</param>
/// <param name="numbers">
/// Number of numbers recorded for <see cref="NumberBatch"/>: the first <c>2 * numbers</c> entries of the index buffer
/// hold one pair per number (tape position, input offset).
/// </param>
internal readonly struct TapeCounts(int tapeLength, int numbers)
{
    /// <summary>Number of tape words written.</summary>
    public int TapeLength { get; } = tapeLength;

    /// <summary>Number of numbers recorded for <see cref="NumberBatch"/>.</summary>
    public int Numbers { get; } = numbers;
}

/// <summary>
/// Whether the type words of numbers keep the input offset of their text (see <see cref="TapeType"/>): only typed reads
/// (<see cref="SimdJsonParser.Deserialize{T}"/>) need it, for exact <c>decimal</c> and <c>float</c>. A type argument
/// rather than a flag, so that plain parsing runs the code it ran before (measured: 1% to 2% on small documents).
/// </summary>
internal interface INumberOffsets
{
    static abstract bool Keep { get; }
}

/// <summary>Numbers without their input offset: plain parsing.</summary>
internal struct NoNumberOffsets : INumberOffsets
{
    public static bool Keep => false;
}

/// <summary>Numbers with their input offset: typed reads.</summary>
internal struct KeepNumberOffsets : INumberOffsets
{
    public static bool Keep => true;
}

/// <summary>
/// Stage 2: walks the structural indices and builds the tape (iterative state machine, simdjson's tape_builder).
/// </summary>
/// <remarks>
/// <para>
/// The open container is described by a 64-bit frame kept in a register:
/// bits 0-30 = element count, bit 31 = is array, bits 32-63 = tape index of the opening word (the count in the low
/// bits: one increment per value).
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
internal static partial class TapeBuilder
{
    private const ulong ArrayBit = 1UL << 31;
    private const ulong CountOne = 1;

    /// <summary>Where the nesting depth lives in <see cref="Build"/> (see its remarks): true when number batches exist.</summary>
    private static bool DepthInTape => NumberBatchAvx2.IsSupported;

    /// <summary>
    /// The tape words after which <see cref="BuildNext{TOffsets}"/> starts no other document: a few small documents per
    /// call (three records of D. Lemire's compressed-JSON demo, of 23 words each).
    /// </summary>
    /// <remarks>
    /// More documents per call save few more instructions, and cost mispredictions: the branches of a reader that tests
    /// the values of a document (a boolean, the length of an array) are predicted from the global history, which still
    /// holds the branches of the document's build when a few documents separate them, and no longer does past that.
    /// On the demo's records, 2 documents per call cost 0.03 more mispredictions per record, 3 documents 0.1, 4
    /// documents 0.33, 22 documents (512 words) 0.66, which undoes the gain.
    /// </remarks>
    internal const int BatchWords = 64;

    /// <summary>
    /// The structural after the documents that <see cref="BuildNext{TOffsets}"/> built before the invalid one that ended
    /// its call with an error; <paramref name="root"/> when it built none. Each document's root is followed by the next
    /// one's, and the root of the invalid document still holds the parent frame of a root, 0 (see
    /// <see cref="Build{TOffsets}"/>).
    /// </summary>
    internal static int BuiltBefore(ulong[] tape, int root, int bound)
    {
        int built = root;
        if (root >= bound)
        {
            return built; // the call failed before it wrote the first document's root
        }
        int i = 1;
        while ((uint)i < (uint)tape.Length && (tape[i] >> 56) is TapeType.StartObject or TapeType.StartArray)
        {
            int end = (int)(uint)tape[i]; // the closing root word
            if ((uint)end >= (uint)tape.Length)
            {
                break;
            }
            built = (int)(uint)tape[end];
            i = end + 1;
        }
        return built;
    }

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
    /// <para>
    /// The nesting depth is only needed to enforce <paramref name="maxDepth"/>. Where number batches exist (AVX2 and
    /// FMA) it lives in <c>tape[0]</c> (the root word, written last) rather than in a register, and the end of the
    /// document is found from the frame (the root's parent frame is 0): one loop-carried value less, +1% to +2% on
    /// twitter and update-center. Without them this method also parses the numbers of number-heavy documents, and there
    /// the memory round trip costs mesh 6%: the depth stays a local.
    /// </para>
    /// </remarks>
    public static SimdJsonError Build<TOffsets>(ReadOnlySpan<byte> buf, uint[] idx, int n, ulong[] tape, byte[] strings, int maxDepth, out int tapeLength)
        where TOffsets : struct, INumberOffsets
    {
        int tp = 1; // tape[0] is the root word, written last; until then it holds the depth (DepthInTape)
        int sp = 0;
        int depth = 0; // without DepthInTape
        ulong frame = 0;
        int pos = 1; // next structural
        int at; // input offset of the current structural
        byte c;
        ReadOnlySpan<uint> pair;

        tapeLength = 0;
        tape[0] = 0;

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
            return c == (byte)'[' ? SimdJsonError.IncompleteArrayOrObject : SimdJsonError.InvalidStructure;
        }
        goto ArrayBegin;

    ObjectBegin:
        if (DepthInTape)
        {
            if (tape[0] >= (uint)maxDepth)
            {
                return SimdJsonError.DepthExceeded;
            }
            tape[0]++;
        }
        else
        {
            if (depth >= maxDepth)
            {
                return SimdJsonError.DepthExceeded;
            }
            depth++;
        }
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
        return SimdJsonError.InvalidStructure;

    ObjectKey:
        {
            int end = StringParser.Parse(buf, at + 1, strings, sp);
            if (end < 0)
            {
                return SimdJsonError.InvalidEscape;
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
            return SimdJsonError.InvalidStructure;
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
                return SimdJsonError.InvalidEscape;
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
                return SimdJsonError.InvalidStructure;
            }
            goto ObjectKey;
        }
        pos++;
        if (c != (byte)'}')
        {
            return SimdJsonError.InvalidStructure;
        }
        goto ObjectEnd;

    Value:
        if (c == (byte)'"')
        {
            int end = StringParser.Parse(buf, at + 1, strings, sp);
            if (end < 0)
            {
                return SimdJsonError.InvalidEscape;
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
            if (NumberParser.HasRuns && (frame & ArrayBit) != 0)
            {
                // The numbers of an array, with the ones that follow, in one call.
                int run = NumberParser.ParseRun<TOffsets>(buf, idx, pos - 1, tape, tp);
                if (run < 0)
                {
                    return SimdJsonError.InvalidNumber;
                }
                tp += 2 * run;
                pos += 2 * (run - 1);
                frame += CountOne * (ulong)(run - 1);
                goto Continue;
            }
            // Inlined at this single site: number-heavy documents gain up to 25% over a call.
            SimdJsonError error = NumberParser.Parse(buf, at, out ulong typeWord, out ulong value);
            if (error != SimdJsonError.None)
            {
                return error;
            }
            Span<ulong> two = tape.AsSpan(tp, 2);
            if (TOffsets.Keep)
            {
                typeWord |= (uint)at;
            }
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
            return SimdJsonError.InvalidStructure;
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
            if (tape[0] >= (uint)maxDepth)
            {
                return SimdJsonError.DepthExceeded;
            }
            tape[0]++;
        }
        else
        {
            if (depth >= maxDepth)
            {
                return SimdJsonError.DepthExceeded;
            }
            depth++;
        }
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
    /// <see cref="Build"/> for the documents of a stream (<see cref="SimdJsonParser.ParseMany"/>): the first one starts
    /// at structural <paramref name="root"/> and ends where its root closes; with <see cref="NoNumberOffsets"/>, the
    /// documents that follow it are built in the same call, one after the other on the tape, up to
    /// <see cref="BatchWords"/> tape words.
    /// </summary>
    /// <param name="buf">The input.</param>
    /// <param name="idx">The structural indices.</param>
    /// <param name="chars">The structural characters: <c>chars[k] == buf[idx[k]]</c>.</param>
    /// <param name="root">The structural that opens the first document: <c>{</c> or <c>[</c>.</param>
    /// <param name="bound">
    /// The structurals the documents may read: the last one, <c>idx[bound - 1]</c>, is a closing bracket (the last one
    /// of the input), which keeps the reads of the next structural in range as in <see cref="Build"/>.
    /// </param>
    /// <param name="tape">
    /// The tape; at least <c>min(buf.Length + 3, 2 * bound + 2)</c> words plus 8, and <see cref="BatchWords"/> more with
    /// <see cref="NoNumberOffsets"/>.
    /// </param>
    /// <param name="strings">The string buffer; at least <c>buf.Length + 128</c> bytes.</param>
    /// <param name="maxDepth">Maximum nesting depth.</param>
    /// <returns>
    /// On success, the structural after the last document built (at least 1); 0 when the first document is not an
    /// array or an object (left to <see cref="BuildScalarDocument"/>); otherwise the error, negated, of the document
    /// that ends the call: the documents before it are built (see <see cref="BuiltBefore"/>).
    /// </returns>
    /// <remarks>
    /// <para>
    /// A copy of <see cref="Build{TOffsets}"/> rather than parameters added to it: the register allocator is sensitive to
    /// any change of the method (a start structural and an end position as parameters cost twitter 1% to 3%). Numbers
    /// are parsed in place, without <see cref="NumberBatch"/>: the documents of a stream are mostly small, and their
    /// structurals are not counted before their tape is built.
    /// </para>
    /// <para>
    /// The documents of one call lie on the tape one after the other, each one as the document of <see cref="Build"/>
    /// without its first root word: the root's opening word, which points at its closing root word, the values, the
    /// closing root word, which holds the structural after the document (0 after the document of
    /// <see cref="KeepNumberOffsets"/>, as after the document of <see cref="Build"/>). The next document's root follows.
    /// <c>tape[0]</c> is the first document's root word, written last. The call stops before a document that is not an
    /// array or an object, and an invalid document ends it with its error: the next call starts there. Building the
    /// documents of small records in one call saves the call, its prologue and its checks for each of them.
    /// </para>
    /// </remarks>
    public static int BuildNext<TOffsets>(ReadOnlySpan<byte> buf, uint[] idx, byte[] chars, ulong[] tape, byte[] strings, int root, int bound, int maxDepth)
        where TOffsets : struct, INumberOffsets
    {
        int tp = 1; // tape[0] is the root word, written last; until then it holds the depth (DepthInTape)
        int sp = 0;
        int depth = 0; // without DepthInTape
        ulong frame = 0;
        int pos = root + 1; // next structural
        int at; // input offset of the current structural
        byte c;

        tape[0] = 0;

        c = buf[(int)idx[root]];
        if (c == (byte)'{')
        {
            if (root >= bound)
            {
                return -(int)SimdJsonError.IncompleteArrayOrObject; // no closing bracket after it
            }
            goto ObjectBegin;
        }
        if (c != (byte)'[')
        {
            return 0; // a scalar document
        }
        if (root >= bound)
        {
            return -(int)SimdJsonError.IncompleteArrayOrObject;
        }
        goto ArrayBegin;

    ObjectBegin:
        if (DepthInTape)
        {
            if (tape[0] >= (uint)maxDepth)
            {
                return -(int)SimdJsonError.DepthExceeded;
            }
            tape[0]++;
        }
        else
        {
            if (depth >= maxDepth)
            {
                return -(int)SimdJsonError.DepthExceeded;
            }
            depth++;
        }
    ObjectOpen:
        tape[tp] = frame; // parent frame, restored when this object closes
        frame = (ulong)(uint)tp << 32;
        tp++;
        c = chars[pos];
        at = (int)idx[pos++];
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
        {
            ulong word;
            if (StringParser.HasShortPath)
            {
                int length = StringParser.TryShort(buf, at + 1, strings, sp);
                if (length >= 0)
                {
                    word = TapeType.Make(TapeType.Key, ((ulong)(uint)length << TapeType.StringLengthShift) | (uint)sp);
                    sp += length;
                }
                else
                {
                    Cursors moved = StringParser.ParseKeyToTape(buf, strings, tape, (uint)(at + 1) | ((ulong)(uint)sp << 32), (uint)tp | ((ulong)(uint)pos << 32));
                    if (moved.End < 0)
                    {
                        return -(int)SimdJsonError.InvalidEscape;
                    }
                    sp = (int)moved.End;
                    tp = (int)(uint)moved.TapeAndPos;
                    pos = (int)(moved.TapeAndPos >> 32);
                    goto AfterKey;
                }
            }
            else
            {
                int end = StringParser.Parse(buf, at + 1, strings, sp);
                if (end < 0)
                {
                    return -(int)SimdJsonError.InvalidEscape;
                }
                int length = end - sp;
                if ((uint)length < TapeType.LongString)
                {
                    word = TapeType.Make(TapeType.Key, ((ulong)(uint)length << TapeType.StringLengthShift) | (uint)sp);
                    sp = end;
                }
                else
                {
                    word = LongStringWord(TapeType.Key, strings, sp, length);
                    sp = end + 4;
                }
            }
            tape[tp++] = word;
        }
    AfterKey:
        // The colon and the value's first byte, from the structural characters of stage 1.
        if (chars[pos] != (byte)':')
        {
            return -(int)SimdJsonError.InvalidStructure;
        }
        c = chars[pos + 1];
        at = (int)idx[pos + 1];
        pos += 2;
        if (c != (byte)'"')
        {
            goto Value;
        }

        // String values of objects have their own site, which continues in the object without testing the frame.
        {
            ulong word;
            if (StringParser.HasShortPath)
            {
                int length = StringParser.TryShort(buf, at + 1, strings, sp);
                if (length >= 0)
                {
                    word = TapeType.Make(TapeType.String, ((ulong)(uint)length << TapeType.StringLengthShift) | (uint)sp);
                    sp += length;
                }
                else
                {
                    Cursors moved = StringParser.ParseStringToTape(buf, strings, tape, (uint)(at + 1) | ((ulong)(uint)sp << 32), (uint)tp | ((ulong)(uint)pos << 32));
                    if (moved.End < 0)
                    {
                        return -(int)SimdJsonError.InvalidEscape;
                    }
                    sp = (int)moved.End;
                    tp = (int)(uint)moved.TapeAndPos;
                    pos = (int)(moved.TapeAndPos >> 32);
                    goto ObjectContinue;
                }
            }
            else
            {
                int end = StringParser.Parse(buf, at + 1, strings, sp);
                if (end < 0)
                {
                    return -(int)SimdJsonError.InvalidEscape;
                }
                int length = end - sp;
                if ((uint)length < TapeType.LongString)
                {
                    word = TapeType.Make(TapeType.String, ((ulong)(uint)length << TapeType.StringLengthShift) | (uint)sp);
                    sp = end;
                }
                else
                {
                    word = LongStringWord(TapeType.String, strings, sp, length);
                    sp = end + 4;
                }
            }
            tape[tp++] = word;
        }

    ObjectContinue:
        // The next structural is never the last one here, so the one after it exists (the index buffer has slack
        // past the last structural in any case): read both indices with one range check.
        frame += CountOne;
        c = chars[pos];
        if (c == (byte)',')
        {
            if (chars[pos + 1] != (byte)'"')
            {
                return -(int)SimdJsonError.InvalidStructure;
            }
            at = (int)idx[pos + 1];
            pos += 2;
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
            ulong word;
            if (StringParser.HasShortPath)
            {
                int length = StringParser.TryShort(buf, at + 1, strings, sp);
                if (length >= 0)
                {
                    word = TapeType.Make(TapeType.String, ((ulong)(uint)length << TapeType.StringLengthShift) | (uint)sp);
                    sp += length;
                }
                else
                {
                    Cursors moved = StringParser.ParseStringToTape(buf, strings, tape, (uint)(at + 1) | ((ulong)(uint)sp << 32), (uint)tp | ((ulong)(uint)pos << 32));
                    if (moved.End < 0)
                    {
                        return -(int)SimdJsonError.InvalidEscape;
                    }
                    sp = (int)moved.End;
                    tp = (int)(uint)moved.TapeAndPos;
                    pos = (int)(moved.TapeAndPos >> 32);
                    goto Continue;
                }
            }
            else
            {
                int end = StringParser.Parse(buf, at + 1, strings, sp);
                if (end < 0)
                {
                    return -(int)SimdJsonError.InvalidEscape;
                }
                int length = end - sp;
                if ((uint)length < TapeType.LongString)
                {
                    word = TapeType.Make(TapeType.String, ((ulong)(uint)length << TapeType.StringLengthShift) | (uint)sp);
                    sp = end;
                }
                else
                {
                    word = LongStringWord(TapeType.String, strings, sp, length);
                    sp = end + 4;
                }
            }
            tape[tp++] = word;
        }
        else if (c == (byte)'{')
        {
            goto ObjectBegin;
        }
        else if (c == (byte)'[')
        {
            goto ArrayBegin;
        }
        else if (c < (byte)'a')
        {
            // A number, or no value: the literals are the values from 'a' on, and the number parsers reject any other
            // byte, which is tested only then (the error is the one of a wrong structure, as for any other byte).
            if ((frame & ArrayBit) != 0)
            {
                if (!IsNumberStart(c))
                {
                    return -(int)SimdJsonError.InvalidStructure;
                }
                // The numbers of an array, with the ones that follow, in one call.
                int count = NumberParser.ParseRun<TOffsets>(buf, idx, pos - 1, tape, tp);
                if (count < 0)
                {
                    return -(int)SimdJsonError.InvalidNumber;
                }
                tp += 2 * count;
                pos += 2 * (count - 1);
                frame += CountOne * (ulong)(count - 1);
            }
            else
            {
                // Inlined at this single site: number-heavy documents gain up to 25% over a call.
                if (!NumberParser.TryParseShort(buf, at, (int)idx[pos], out ulong typeWord, out ulong value))
                {
                    if (!IsNumberStart(c))
                    {
                        return -(int)SimdJsonError.InvalidStructure;
                    }
                    SimdJsonError error = NumberParser.Parse(buf, at, out typeWord, out value);
                    if (error != SimdJsonError.None)
                    {
                        return -(int)error;
                    }
                }
                Span<ulong> two = tape.AsSpan(tp, 2);
                if (TOffsets.Keep)
                {
                    typeWord |= (uint)at;
                }
                two[0] = typeWord;
                two[1] = value;
                tp += 2;
            }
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
        c = chars[pos];
        if (c == (byte)',')
        {
            c = chars[pos + 1];
            at = (int)idx[pos + 1];
            pos += 2;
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
            if (tape[0] >= (uint)maxDepth)
            {
                return -(int)SimdJsonError.DepthExceeded;
            }
            tape[0]++;
        }
        else
        {
            if (depth >= maxDepth)
            {
                return -(int)SimdJsonError.DepthExceeded;
            }
            depth++;
        }
    ArrayOpen:
        tape[tp] = frame; // parent frame, restored when this array closes
        frame = ((ulong)(uint)tp << 32) | ArrayBit;
        tp++;
        c = chars[pos];
        at = (int)idx[pos++];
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
        if (pos >= bound)
        {
            return -(int)SimdJsonError.IncompleteArrayOrObject;
        }
        goto Continue;

    DocumentEnd:
        if (TOffsets.Keep)
        {
            // One document: the typed reads of a stream read it at tape index 1.
            tape[0] = TapeType.Make(TapeType.Root, (uint)(tp + 1));
            tape[tp] = TapeType.Make(TapeType.Root, 0);
            return pos;
        }
        // The closing root word holds the structural after the document. The next document, an array or an object,
        // follows it on the tape while the call has written fewer than BatchWords words (the tape of streams has them
        // in addition to the words of any one document); it enters past the test of the depth, which is 1 again.
        tape[tp++] = TapeType.Make(TapeType.Root, (uint)pos);
        if (pos < bound && tp < BatchWords)
        {
            c = chars[pos];
            if (c == (byte)'{')
            {
                pos++;
                if (!DepthInTape)
                {
                    depth = 1;
                }
                goto ObjectOpen;
            }
            if (c == (byte)'[')
            {
                pos++;
                if (!DepthInTape)
                {
                    depth = 1;
                }
                goto ArrayOpen;
            }
        }
        tape[0] = TapeType.Make(TapeType.Root, (uint)tape[1] + 1);
        return pos;
    }

    /// <summary>
    /// <see cref="Build"/> with numbers left for <see cref="NumberBatch"/>: each one is recorded in the index buffer (its
    /// tape position and its input offset) instead of being parsed, and its two tape words are left for the batch.
    /// </summary>
    /// <param name="buf">The input.</param>
    /// <param name="idx">
    /// The structural indices (the first <paramref name="n"/> entries are valid). On success, the first
    /// <c>2 * </c><see cref="TapeCounts.Numbers"/> entries are overwritten with one pair per number (tape position, input
    /// offset), in document order.
    /// </param>
    /// <param name="n">The number of structurals found by stage 1.</param>
    /// <param name="tape">The tape; at least <c>min(buf.Length + 3, 2 * n + 2)</c> words plus 8.</param>
    /// <param name="strings">The string buffer; at least <c>buf.Length + 128</c> bytes.</param>
    /// <param name="maxDepth">Maximum nesting depth.</param>
    /// <param name="counts">The tape length and the count of numbers recorded (on success only).</param>
    /// <remarks>
    /// <para>
    /// The same state machine as <see cref="Build"/>, written out a second time: the register allocator is sensitive to
    /// any code added to the method, even code the JIT removes (one method for both modes, chosen with a type
    /// parameter, costs the inline mode up to 9% on number-heavy documents).
    /// </para>
    /// <para>
    /// Numbers that follow a number in an array are recorded in a loop of their own, placed at the end of the method: in
    /// the whole state machine the allocator spills around every element (tape 1.5x faster on mesh, 1.2x on
    /// marine_ik). The count of index entries written lives in <c>tape[0]</c> (the root word, written last): a counter
    /// carried in a register through the whole state machine costs the string-heavy documents 2% to 4%.
    /// </para>
    /// </remarks>
    public static SimdJsonError BuildDeferred(ReadOnlySpan<byte> buf, uint[] idx, int n, ulong[] tape, byte[] strings, int maxDepth, out TapeCounts counts)
    {
        int tp = 1; // tape[0] is the root word, written last
        int sp = 0;
        int depth = 0;
        ulong frame = 0;
        int pos = 1; // next structural
        int at; // input offset of the current structural
        byte c;
        ReadOnlySpan<uint> pair;

        counts = default;
        tape[0] = 0; // index entries written for the numbers, until the end (out of the registers: see DeferredNumber)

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
            return c == (byte)'[' ? SimdJsonError.IncompleteArrayOrObject : SimdJsonError.InvalidStructure;
        }
        goto ArrayBegin;

    ObjectBegin:
        if (depth >= maxDepth)
        {
            return SimdJsonError.DepthExceeded;
        }
        depth++;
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
        return SimdJsonError.InvalidStructure;

    ObjectKey:
        {
            int end = StringParser.Parse(buf, at + 1, strings, sp);
            if (end < 0)
            {
                return SimdJsonError.InvalidEscape;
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
            return SimdJsonError.InvalidStructure;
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
                return SimdJsonError.InvalidEscape;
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
                return SimdJsonError.InvalidStructure;
            }
            goto ObjectKey;
        }
        pos++;
        if (c != (byte)'}')
        {
            return SimdJsonError.InvalidStructure;
        }
        goto ObjectEnd;

    Value:
        if (c == (byte)'"')
        {
            int end = StringParser.Parse(buf, at + 1, strings, sp);
            if (end < 0)
            {
                return SimdJsonError.InvalidEscape;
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
            goto DeferredNumber;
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
            return SimdJsonError.InvalidStructure;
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
        if (depth >= maxDepth)
        {
            return SimdJsonError.DepthExceeded;
        }
        depth++;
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
        counts = new TapeCounts(tp + 1, (int)tape[0] / 2);
        tape[0] = TapeType.Make(TapeType.Root, (uint)(tp + 1));
        tape[tp] = TapeType.Make(TapeType.Root, 0);
        return SimdJsonError.None;

    DeferredNumber:
        // Last in the method, out of the way of the rest of the state machine.
        // Parsed afterwards, eight at a time (NumberBatch). The pair (tape position, input offset) goes into the part of
        // the index buffer already read: when the k-th number (from 0) is recorded, the root bracket, the k numbers
        // before it, the structural that follows each of them and the number itself have been read, 2k + 2 entries.
        // The count of entries written lives in tape[0] (see the remarks).
        {
            int slot = (int)tape[0];
            Span<uint> record = idx.AsSpan(slot, 2);
            record[0] = (uint)tp;
            record[1] = (uint)at;
            slot += 2;
            tp += 2;
            if ((frame & ArrayBit) == 0)
            {
                tape[0] = (uint)slot;
                goto ObjectContinue;
            }
            // Arrays of numbers (the bulk of number-heavy documents): the next elements in a tight loop, which
            // the register allocator handles far better than the whole state machine.
            while (true)
            {
                frame += CountOne;
                pair = new ReadOnlySpan<uint>(idx, pos, 2);
                c = buf[(int)pair[0]];
                if (c != (byte)',')
                {
                    pos++;
                    if (c != (byte)']')
                    {
                        return SimdJsonError.InvalidStructure;
                    }
                    tape[0] = (uint)slot;
                    goto ArrayEnd;
                }
                at = (int)pair[1];
                pos += 2;
                c = buf[at];
                if ((uint)(c - '0') > 9 && c != (byte)'-')
                {
                    tape[0] = (uint)slot;
                    goto Value;
                }
                record = idx.AsSpan(slot, 2);
                record[0] = (uint)tp;
                record[1] = (uint)at;
                slot += 2;
                tp += 2;
            }
        }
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
                return SimdJsonError.InvalidEscape;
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
            // A number keeps the input offset of its text (see TapeType), not the offset in the scratch copy.
            tape[1] = words == 2 ? word0 | idx[0] : word0;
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
    internal static ulong LongStringWord(byte type, byte[] strings, int offset, int length)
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

    /// <summary>Whether <paramref name="c"/> can start a number: a digit or a minus.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsNumberStart(byte c) => (uint)(c - '0') <= 9 || c == (byte)'-';

    /// <summary>true / false / null. If the literal matches, the byte after it is before the next structural.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SimdJsonError ParseLiteral(byte c, ReadOnlySpan<byte> buf, int p, out ulong word)
    {
        // One range test per literal, in the form of the slice's own: the reads in the slice test nothing more.
        switch (c)
        {
            case (byte)'t':
                word = TapeType.Make(TapeType.True, 0);
                if ((ulong)(uint)p + 5 <= (ulong)(uint)buf.Length)
                {
                    ReadOnlySpan<byte> text = buf.Slice(p, 5);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(text) == TrueLiteral && CharTables.IsStructuralOrWhitespace(text[4]))
                    {
                        return SimdJsonError.None;
                    }
                }
                return SimdJsonError.InvalidLiteral;
            case (byte)'f':
                word = TapeType.Make(TapeType.False, 0);
                if ((ulong)(uint)p + 6 <= (ulong)(uint)buf.Length)
                {
                    ReadOnlySpan<byte> text = buf.Slice(p, 6);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(text.Slice(1)) == AlseLiteral && CharTables.IsStructuralOrWhitespace(text[5]))
                    {
                        return SimdJsonError.None;
                    }
                }
                return SimdJsonError.InvalidLiteral;
            case (byte)'n':
                word = TapeType.Make(TapeType.Null, 0);
                if ((ulong)(uint)p + 5 <= (ulong)(uint)buf.Length)
                {
                    ReadOnlySpan<byte> text = buf.Slice(p, 5);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(text) == NullLiteral && CharTables.IsStructuralOrWhitespace(text[4]))
                    {
                        return SimdJsonError.None;
                    }
                }
                return SimdJsonError.InvalidLiteral;
            default:
                word = 0;
                return SimdJsonError.InvalidStructure;
        }
    }
}
