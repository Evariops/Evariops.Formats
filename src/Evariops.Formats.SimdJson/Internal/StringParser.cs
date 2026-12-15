using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// Unescapes a JSON string into the string buffer. Copies a vector at a time and looks for the first backslash
/// and quote in the copied block (simdjson's approach). Near the end of the input, where a full vector would
/// not fit, falls back to a byte loop.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Parse"/> is inlined into the tape builder, so it only handles the common case (the string ends before
/// any backslash) and leaves escapes and the end of the input to out-of-line methods; with AVX-512 it also leaves
/// strings longer than its first block. This keeps the tape builder small and its loop state in registers.
/// </para>
/// <para>
/// The first block is 256 bits even when AVX-512 is available: most JSON strings are short, and measured on Zen 4
/// 512-bit blocks are 30-50% slower per string on twitter/citm_catalog. The rest of a long string goes in 512-bit
/// blocks (gsoc-2018: 8% less time per string).
/// </para>
/// <para>
/// Runs of <c>\uXXXX</c> escapes of three UTF-8 bytes (escaped CJK text) are decoded four at a time with SSSE3
/// shuffles and multiply-adds: twitterescaped parses 43% faster than with one escape at a time.
/// </para>
/// <para>
/// With AVX-512 VBMI and VBMI2, the short escapes (<c>\n</c>, <c>\"</c>...) of a 64-byte block are decoded together
/// (<see cref="ParseEscapes512"/>) rather than one at a time.
/// </para>
/// </remarks>
internal static class StringParser
{
    /// <summary>
    /// Parses the string whose first character (after the opening quote) is at <c>buf[src]</c> and writes the
    /// unescaped bytes to <c>dst[d..]</c>. The destination needs 64 bytes of slack after the unescaped content.
    /// </summary>
    /// <returns>The offset in <paramref name="dst"/> one past the last unescaped byte, or -1 if the string is invalid.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Parse(ReadOnlySpan<byte> buf, int src, byte[] dst, int d)
    {
        // The string ends in a block without escapes when its first quote comes before its first backslash (the
        // masks alone tell, without reading the input again); a backslash first hands over to the general loop.
        // Plain offsets rather than cursor spans, and the array overload of CopyTo (no null test): this keeps the
        // fewest values live in the tape builder, where this method is inlined three times.
        if (Vector512.IsHardwareAccelerated)
        {
            // One block only: longer strings continue out of line in 512-bit blocks (ParseLong). The smaller inlined
            // code gains 1% to 4% on most documents (github_events, with many URLs of 33 to 64 bytes, loses 1% to
            // 2.5%); without AVX-512 the call costs more than it saves (github_events -8%, update-center -5% with
            // AVX2), hence the loop below.
            if ((ulong)(uint)src + 32 <= (ulong)(uint)buf.Length)
            {
                Vector256<byte> v = Vector256.Create(buf.Slice(src, 32));
                v.CopyTo(dst, d);
                uint quote = Vector256.Equals(v, Vector256.Create((byte)'"')).ExtractMostSignificantBits();
                uint backslash = Vector256.Equals(v, Vector256.Create((byte)'\\')).ExtractMostSignificantBits();
                if (((backslash - 1) & quote) != 0)
                {
                    return d + BitOperations.TrailingZeroCount(quote);
                }
                if (backslash == 0)
                {
                    return ParseLong(buf, src + 32, dst, d + 32);
                }
            }
            return UsesEscapeBlocks ? ParseEscapes512(buf, src, dst, d) : ParseGeneral256(buf, src, dst, d);
        }

        if (Vector256.IsHardwareAccelerated)
        {
            while ((ulong)(uint)src + 32 <= (ulong)(uint)buf.Length)
            {
                Vector256<byte> v = Vector256.Create(buf.Slice(src, 32));
                v.CopyTo(dst, d);
                uint quote = Vector256.Equals(v, Vector256.Create((byte)'"')).ExtractMostSignificantBits();
                uint backslash = Vector256.Equals(v, Vector256.Create((byte)'\\')).ExtractMostSignificantBits();
                if (((backslash - 1) & quote) != 0)
                {
                    return d + BitOperations.TrailingZeroCount(quote);
                }
                if (backslash != 0)
                {
                    break;
                }
                src += 32;
                d += 32;
            }
            return ParseGeneral256(buf, src, dst, d);
        }

        while ((ulong)(uint)src + 16 <= (ulong)(uint)buf.Length)
        {
            Vector128<byte> v = Vector128.Create(buf.Slice(src, 16));
            v.CopyTo(dst, d);
            uint quote = Vector128.Equals(v, Vector128.Create((byte)'"')).ExtractMostSignificantBits();
            uint backslash = Vector128.Equals(v, Vector128.Create((byte)'\\')).ExtractMostSignificantBits();
            if (((backslash - 1) & quote) != 0)
            {
                return d + BitOperations.TrailingZeroCount(quote);
            }
            if (backslash != 0)
            {
                break;
            }
            src += 16;
            d += 16;
        }
        return ParseGeneral128(buf, src, dst, d);
    }

    /// <summary>
    /// Whether the tape builders take <see cref="TryShort"/> inline and leave every other string to
    /// <see cref="ParseToWord"/> (AVX2 and AVX-512); otherwise <see cref="Parse"/> is inlined whole.
    /// </summary>
    internal static bool HasShortPath => Vector256.IsHardwareAccelerated;

    /// <summary>
    /// The common case of <see cref="Parse"/>, for the tape builders: a string that ends in its first 32 bytes, before
    /// any backslash. Copies those bytes to <c>dst[d..]</c> and returns the length of the string (0 to 31); returns -1
    /// for any other string (longer, escaped, or too close to the end of the input), which <see cref="ParseToWord"/>
    /// then parses. Needs <see cref="HasShortPath"/>.
    /// </summary>
    /// <remarks>
    /// The length is below 32 by construction: the tape builder writes the tape word without the tests of the general
    /// path (an error, a long string), and keeps fewer values live where this method is inlined.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int TryShort(ReadOnlySpan<byte> buf, int src, byte[] dst, int d)
    {
        if ((ulong)(uint)src + 32 <= (ulong)(uint)buf.Length)
        {
            Vector256<byte> v = Vector256.Create(buf.Slice(src, 32));
            v.CopyTo(dst, d);
            uint quote = Vector256.Equals(v, Vector256.Create((byte)'"')).ExtractMostSignificantBits();
            uint backslash = Vector256.Equals(v, Vector256.Create((byte)'\\')).ExtractMostSignificantBits();
            if (((backslash - 1) & quote) != 0)
            {
                return BitOperations.TrailingZeroCount(quote);
            }
        }
        return -1;
    }

    /// <summary>
    /// For the tape builder of streams: parses a string value as <see cref="ParseToWord"/> does and writes its word to
    /// the tape itself. <paramref name="srcAndD"/> packs the input offset (low half) and the string buffer offset;
    /// <paramref name="tapeAndPos"/> packs the tape index (low half) and the next structural, which this method only
    /// passes through. Out of line: the strings that <see cref="TryShort"/> leaves.
    /// </summary>
    /// <returns>The cursors after the string: the tape index moved by one; <see cref="Cursors.End"/> negative if the string is invalid.</returns>
    /// <remarks>
    /// The cursors go through the call, in and out, rather than staying live across it in the caller's frame: around
    /// a call, the register allocator of the whole state machine saves and restores every one of them, in each record.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Cursors ParseStringToTape(ReadOnlySpan<byte> buf, byte[] dst, ulong[] tape, ulong srcAndD, ulong tapeAndPos)
        => ParseToTape(TapeType.String, buf, dst, tape, srcAndD, tapeAndPos);

    /// <summary><see cref="ParseStringToTape"/> for a name.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Cursors ParseKeyToTape(ReadOnlySpan<byte> buf, byte[] dst, ulong[] tape, ulong srcAndD, ulong tapeAndPos)
        => ParseToTape(TapeType.Key, buf, dst, tape, srcAndD, tapeAndPos);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Cursors ParseToTape(byte type, ReadOnlySpan<byte> buf, byte[] dst, ulong[] tape, ulong srcAndD, ulong tapeAndPos)
    {
        int src = (int)(uint)srcAndD;
        int d = (int)(srcAndD >> 32);
        int end = UsesEscapeBlocks ? EscapeBlocks(buf, src, dst, d) : Parse(buf, src, dst, d);
        if (end < 0)
        {
            return new Cursors(0, -1);
        }
        int length = end - d;
        ulong word;
        if ((uint)length < TapeType.LongString)
        {
            word = TapeType.Make(type, ((ulong)(uint)length << TapeType.StringLengthShift) | (uint)d);
        }
        else
        {
            word = TapeBuilder.LongStringWord(type, dst, d, length);
            end += 4;
        }
        tape[(int)(uint)tapeAndPos] = word;
        return new Cursors(tapeAndPos + 1, end);
    }

    /// <summary>
    /// Parses a string as <see cref="Parse"/> does and returns its tape word, of type <paramref name="type"/>, with the
    /// offset in <paramref name="dst"/> one past what it wrote; a word of 0 if the string is invalid. Out of line: the
    /// strings that <see cref="TryShort"/> leaves.
    /// </summary>
    /// <remarks>
    /// With AVX-512 VBMI and VBMI2, the escape blocks run here, inlined, from the first byte of the string: one call
    /// rather than two (this method, then <see cref="ParseEscapes512"/>), and the first 32 bytes, which
    /// <see cref="TryShort"/> has just looked at, are not looked at again. A string with escapes in each record (the
    /// compressed-JSON demo's) costs 10 cycles less.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static StringWord ParseToWord(byte type, ReadOnlySpan<byte> buf, int src, byte[] dst, int d)
    {
        int end = UsesEscapeBlocks ? EscapeBlocks(buf, src, dst, d) : Parse(buf, src, dst, d);
        if (end < 0)
        {
            return default;
        }
        int length = end - d;
        if ((uint)length < TapeType.LongString)
        {
            return new StringWord(TapeType.Make(type, ((ulong)(uint)length << TapeType.StringLengthShift) | (uint)d), end);
        }
        return new StringWord(TapeBuilder.LongStringWord(type, dst, d, length), end + 4);
    }

    /// <summary>
    /// The rest of a string longer than the first block of <see cref="Parse"/> (AVX-512 only), without escapes so
    /// far: 512-bit blocks up to the end or the first escape.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int ParseLong(ReadOnlySpan<byte> buf, int src, byte[] dst, int d)
    {
        while ((ulong)(uint)src + 64 <= (ulong)(uint)buf.Length)
        {
            Vector512<byte> v = Vector512.Create(buf.Slice(src, 64));
            v.CopyTo(dst, d);
            ulong quote = Vector512.Equals(v, Vector512.Create((byte)'"')).ExtractMostSignificantBits();
            ulong backslash = Vector512.Equals(v, Vector512.Create((byte)'\\')).ExtractMostSignificantBits();
            if (((backslash - 1) & quote) != 0)
            {
                return d + BitOperations.TrailingZeroCount(quote);
            }
            if (backslash != 0)
            {
                break;
            }
            src += 64;
            d += 64;
        }
        return UsesEscapeBlocks ? ParseEscapes512(buf, src, dst, d) : ParseGeneral512(buf, src, dst, d);
    }

    /// <summary>
    /// Whether <see cref="ParseEscapes512"/> can run: AVX-512 VBMI (a byte lookup in two tables) and VBMI2 (a byte
    /// compress).
    /// </summary>
    internal static bool UsesEscapeBlocks => Avx512Vbmi.IsSupported && Avx512Vbmi2.IsSupported;

    /// <summary>
    /// Same contract as <see cref="Parse"/>, from any byte of the string outside an escape (Parse: its first backslash):
    /// 512-bit blocks whose short escapes (<c>\" \\ \/ \b \f \n \r \t</c>) are decoded all at once. Needs
    /// <see cref="UsesEscapeBlocks"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The escape masks of simdjson's stage 1 tell which backslashes escape and which bytes they escape; a byte lookup
    /// in two tables decodes the escaped bytes and a byte compress drops the backslashes. A block starts outside an
    /// escape: when the last byte of a block is a backslash that escapes, it goes to the next block. At a <c>\u</c> or
    /// an invalid escape, the string continues in <see cref="ParseGeneral256"/>, one escape at a time.
    /// </para>
    /// <para>
    /// One escape at a time costs about 5 ns on Zen 4: records of 160 bytes with four escapes in one string (the
    /// compressed-JSON demo's) parse 24% slower than without escapes; with escape blocks, 11% to 16% slower, and 7%
    /// once the end of the string costs no branch (the strings' lengths vary). On the usual files, -1% (twitterescaped,
    /// where a string that starts with \u skips the blocks) to +3% (github_events).
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int ParseEscapes512(ReadOnlySpan<byte> buf, int src, byte[] strings, int d) => EscapeBlocks(buf, src, strings, d);

    /// <summary>The body of <see cref="ParseEscapes512"/>, inlined into <see cref="ParseToWord"/> as well.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EscapeBlocks(ReadOnlySpan<byte> buf, int src, byte[] strings, int d)
    {
        // The array rather than a span from the tape builder: a span argument goes through the stack.
        Span<byte> dst = strings;
        // The decoded byte of each short escape, at the index of its escaped byte (0: not a short escape).
        Vector512<byte> lower = Vector512.Create(
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, (byte)'"', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)'/',
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Vector512<byte> upper = Vector512.Create(
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)'\\', 0, 0, 0,
            0, 0, (byte)'\b', 0, 0, 0, (byte)'\f', 0, 0, 0, 0, 0, 0, 0, (byte)'\n', 0,
            0, 0, (byte)'\r', 0, (byte)'\t', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        const ulong OddBits = 0xAAAAAAAAAAAAAAAA;

        // A string that starts with \u (escaped text in another script, mostly) goes straight to the general loop,
        // which decodes runs of \u at once.
        if ((uint)(src + 1) < (uint)buf.Length && buf[src] == (byte)'\\' && buf[src + 1] == (byte)'u')
        {
            return ParseGeneral256(buf, src, dst, d);
        }

        // The length tests in the form of the slices' range checks, which the JIT then drops.
        if ((ulong)(uint)src + 64 <= (ulong)(uint)buf.Length)
        {
            Vector512<byte> v = Vector512.Create(buf.Slice(src, 64));
            ulong backslash = Vector512.Equals(v, Vector512.Create((byte)'\\')).ExtractMostSignificantBits();
            ulong quote = Vector512.Equals(v, Vector512.Create((byte)'"')).ExtractMostSignificantBits();
            while (true)
            {
                if (backslash == 0)
                {
                    v.CopyTo(dst.Slice(d, 64));
                    if (quote != 0)
                    {
                        return d + BitOperations.TrailingZeroCount(quote);
                    }
                }
                else
                {
                    // In a run of backslashes, the first one escapes the second, the third the fourth, and so on: the
                    // subtraction carries through each run from its start, and the odd bits tell the escapes from the
                    // escaped bytes.
                    ulong code = (((backslash << 1) | OddBits) - backslash) ^ OddBits;
                    ulong escaped = code ^ backslash;
                    ulong escape = code & backslash;
                    ulong end = quote & ~escaped;

                    // The same when the first escape of a block is a \u: the bytes before it have no escape.
                    int first = BitOperations.TrailingZeroCount(escape);
                    if (first < 63 && first < BitOperations.TrailingZeroCount(end) && buf[src + first + 1] == (byte)'u')
                    {
                        v.CopyTo(dst.Slice(d, 64));
                        src += first;
                        d += first;
                        break;
                    }

                    // The bytes of the string in this block: those before its end, else all of them (a last
                    // backslash that escapes is not kept: its escape goes to the next block, which starts there).
                    // Without a branch on whether the string ends in this block, which strings of mixed lengths would
                    // mispredict.
                    ulong range = (end - 1) & ~end;
                    // But a branch for where the next block starts (a last escape is rare: predicted), not
                    // arithmetic: the next block is then read without waiting for this one's masks, which long strings
                    // of many escape blocks would otherwise pay at each block (+60% on those of github_events).
                    int consumed = 64;
                    if ((long)escape < 0)
                    {
                        consumed = 63;
                    }

                    Vector512<byte> decoded = Avx512Vbmi.PermuteVar64x8x2(lower, v, upper);
                    // The lookup ignores the high bit of the index: an escaped byte of 0x80 or more is not a short
                    // escape.
                    ulong other = (Vector512.Equals(decoded, Vector512<byte>.Zero) | v).ExtractMostSignificantBits()
                        & escaped & range;
                    int resume = -1;
                    if (other != 0)
                    {
                        // A \u or an invalid escape: the block up to its backslash, then one escape at a time from
                        // there.
                        resume = BitOperations.TrailingZeroCount(other) - 1;
                        range = (1UL << resume) - 1;
                    }
                    Vector512<byte> unescaped = Vector512.ConditionalSelect(MaskFromBits(escaped), decoded, v);
                    ulong keep = range & ~escape;
                    Avx512Vbmi2.Compress(Vector512<byte>.Zero, MaskFromBits(keep), unescaped).CopyTo(dst.Slice(d, 64));
                    d += BitOperations.PopCount(keep);
                    if (resume >= 0)
                    {
                        src += resume;
                        break;
                    }
                    src += consumed;
                    if ((ulong)(uint)src + 64 > (ulong)(uint)buf.Length)
                    {
                        if (end != 0)
                        {
                            return d;
                        }
                        break;
                    }

                    // The string ends in this block, or in the next one before any backslash (most strings shorter than
                    // two blocks): one branch for both, the next block being read and copied in either case (when the
                    // string ends here, the copy goes to the slack after it). A branch on which, as above, would be
                    // mispredicted. Otherwise the next block is the current one of the next turn, or, without a
                    // backslash (nor a quote, then), a block of the string already copied.
                    v = Vector512.Create(buf.Slice(src, 64));
                    backslash = Vector512.Equals(v, Vector512.Create((byte)'\\')).ExtractMostSignificantBits();
                    quote = Vector512.Equals(v, Vector512.Create((byte)'"')).ExtractMostSignificantBits();
                    v.CopyTo(dst.Slice(d, 64));
                    if ((end | ((backslash - 1) & quote)) != 0)
                    {
                        int endsHere = end != 0 ? 1 : 0;
                        return d + (BitOperations.TrailingZeroCount(quote) & (endsHere - 1));
                    }
                    if (backslash != 0)
                    {
                        continue;
                    }
                }

                src += 64;
                d += 64;
                if ((ulong)(uint)src + 64 > (ulong)(uint)buf.Length)
                {
                    break;
                }
                v = Vector512.Create(buf.Slice(src, 64));
                backslash = Vector512.Equals(v, Vector512.Create((byte)'\\')).ExtractMostSignificantBits();
                quote = Vector512.Equals(v, Vector512.Create((byte)'"')).ExtractMostSignificantBits();
            }
        }

        // The only call of the loop, after it: with a call inside, the JIT keeps the block on the stack and reads it
        // there again, and where that slot straddles two cache lines (it depends on the callers' frames) the string
        // costs twice as much (records of the compressed-JSON demo: 11 or 21 ns per string from one process to the
        // next).
        return ParseGeneral256(buf, src, dst, d);
    }

    /// <summary>A byte mask with lane k set when bit k of <paramref name="bits"/> is (as in Stage1's compress).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> MaskFromBits(ulong bits)
    {
        Vector512<byte> spread = Avx512BW.Shuffle(Vector512.Create(bits).AsByte(), Vector512.Create(
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1,
            2, 2, 2, 2, 2, 2, 2, 2, 3, 3, 3, 3, 3, 3, 3, 3,
            4, 4, 4, 4, 4, 4, 4, 4, 5, 5, 5, 5, 5, 5, 5, 5,
            6, 6, 6, 6, 6, 6, 6, 6, 7, 7, 7, 7, 7, 7, 7, 7));
        Vector512<byte> select = Vector512.Create(0x8040201008040201UL).AsByte();
        return Vector512.Equals(spread & select, select);
    }

    /// <summary>Same contract as <see cref="Parse"/>, for any destination span (not inlined; used for root scalars).</summary>
    public static int ParseGeneral(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
        => Vector256.IsHardwareAccelerated ? ParseGeneral256(buf, src, dst, d) : ParseGeneral128(buf, src, dst, d);

    /// <summary>Full algorithm with 512-bit blocks (escapes included): long strings, after their first escape.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int ParseGeneral512(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
    {
        while (buf.Length - src >= 64)
        {
            Vector512<byte> v = Vector512.Create(buf.Slice(src, 64));
            v.CopyTo(dst.Slice(d, 64));
            ulong bsBits = Vector512.Equals(v, Vector512.Create((byte)'\\')).ExtractMostSignificantBits();
            ulong quoteBits = Vector512.Equals(v, Vector512.Create((byte)'"')).ExtractMostSignificantBits();

            if (((bsBits - 1) & quoteBits) != 0)
            {
                return d + BitOperations.TrailingZeroCount(quoteBits);
            }

            if (((quoteBits - 1) & bsBits) != 0)
            {
                int bsDist = BitOperations.TrailingZeroCount(bsBits);
                src += bsDist;
                d += bsDist;
                do
                {
                    long r = Unescape(buf, src, dst, d);
                    if (r < 0)
                    {
                        return -1;
                    }
                    src += (int)(r >> 32);
                    d += (int)(uint)r;
                }
                while ((uint)src < (uint)buf.Length && buf[src] == (byte)'\\');
            }
            else
            {
                src += 64;
                d += 64;
            }
        }
        return ParseTail(buf, src, dst, d);
    }

    /// <summary>Full algorithm with 256-bit blocks (escapes included).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int ParseGeneral256(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
    {
        while (buf.Length - src >= 32)
        {
            Vector256<byte> v = Vector256.Create(buf.Slice(src, 32));
            v.CopyTo(dst.Slice(d, 32));
            uint bsBits = Vector256.Equals(v, Vector256.Create((byte)'\\')).ExtractMostSignificantBits();
            uint quoteBits = Vector256.Equals(v, Vector256.Create((byte)'"')).ExtractMostSignificantBits();

            if (((bsBits - 1) & quoteBits) != 0)
            {
                return d + BitOperations.TrailingZeroCount(quoteBits);
            }

            if (((quoteBits - 1) & bsBits) != 0)
            {
                int bsDist = BitOperations.TrailingZeroCount(bsBits);
                src += bsDist;
                d += bsDist;
                do
                {
                    // Escapes often come in runs (\uXXXX\uXXXX...): decode them without reloading a block.
                    long r = Unescape(buf, src, dst, d);
                    if (r < 0)
                    {
                        return -1;
                    }
                    src += (int)(r >> 32);
                    d += (int)(uint)r;
                }
                while ((uint)src < (uint)buf.Length && buf[src] == (byte)'\\');
            }
            else
            {
                src += 32;
                d += 32;
            }
        }
        return ParseTail(buf, src, dst, d);
    }

    /// <summary>Full algorithm with 128-bit blocks (escapes included).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int ParseGeneral128(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
    {
        while (buf.Length - src >= 16)
        {
            Vector128<byte> v = Vector128.Create(buf.Slice(src, 16));
            v.CopyTo(dst.Slice(d, 16));
            uint bsBits = Vector128.Equals(v, Vector128.Create((byte)'\\')).ExtractMostSignificantBits();
            uint quoteBits = Vector128.Equals(v, Vector128.Create((byte)'"')).ExtractMostSignificantBits();

            if (((bsBits - 1) & quoteBits) != 0)
            {
                return d + BitOperations.TrailingZeroCount(quoteBits);
            }

            if (((quoteBits - 1) & bsBits) != 0)
            {
                int bsDist = BitOperations.TrailingZeroCount(bsBits);
                src += bsDist;
                d += bsDist;
                do
                {
                    long r = Unescape(buf, src, dst, d);
                    if (r < 0)
                    {
                        return -1;
                    }
                    src += (int)(r >> 32);
                    d += (int)(uint)r;
                }
                while ((uint)src < (uint)buf.Length && buf[src] == (byte)'\\');
            }
            else
            {
                src += 16;
                d += 16;
            }
        }
        return ParseTail(buf, src, dst, d);
    }

    /// <summary>Byte-at-a-time loop for the last bytes of the input.</summary>
    private static int ParseTail(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
    {
        while ((uint)src < (uint)buf.Length)
        {
            byte c = buf[src];
            if (c == (byte)'"')
            {
                return d;
            }
            if (c == (byte)'\\')
            {
                long r = Unescape(buf, src, dst, d);
                if (r < 0)
                {
                    return -1;
                }
                src += (int)(r >> 32);
                d += (int)(uint)r;
            }
            else
            {
                dst[d++] = c;
                src++;
            }
        }
        return -1; // unreachable for inputs accepted by stage 1 (the string is always closed)
    }

    /// <summary>
    /// Decodes four <c>\uXXXX</c> escapes at once when all four are code points of three UTF-8 bytes (U+0800 to
    /// U+FFFF, surrogates excluded): the shape of escaped CJK text, where escapes come in long runs. Writes 16 bytes,
    /// of which the first 12 are the result.
    /// </summary>
    /// <returns>false, with <paramref name="output"/> unchanged, when the 24 input bytes are anything else.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryUnescapeFour(ReadOnlySpan<byte> input, Span<byte> output)
    {
        // a holds bytes 0-15 (escapes 0 and 1, the start of 2), b bytes 8-23 (escapes 2 and 3 at 4 and 10).
        Vector128<byte> a = Vector128.Create(input.Slice(0, 16));
        Vector128<byte> b = Vector128.Create(input.Slice(8, 16));

        Vector128<byte> bad =
            ((a ^ Vector128.Create((byte)'\\', (byte)'u', 0, 0, 0, 0, (byte)'\\', (byte)'u', 0, 0, 0, 0, 0, 0, 0, 0))
                & Vector128.Create(0xFF, 0xFF, 0, 0, 0, 0, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0))
            | ((b ^ Vector128.Create(0, 0, 0, 0, (byte)'\\', (byte)'u', 0, 0, 0, 0, (byte)'\\', (byte)'u', 0, 0, 0, 0))
                & Vector128.Create(0, 0, 0, 0, 0xFF, 0xFF, 0, 0, 0, 0, 0xFF, 0xFF, 0, 0, 0, 0));

        // The 16 hex digits, in order.
        Vector128<byte> hex =
            Ssse3.Shuffle(a, Vector128.Create(2, 3, 4, 5, 8, 9, 10, 11, 14, 15, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80))
            | Ssse3.Shuffle(b, Vector128.Create(0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 8, 9, 12, 13, 14, 15));
        Vector128<byte> digit = hex - Vector128.Create((byte)'0');
        Vector128<byte> letter = (hex | Vector128.Create((byte)0x20)) - Vector128.Create((byte)'a');
        Vector128<byte> isDigit = Vector128.LessThan(digit, Vector128.Create((byte)10));
        Vector128<byte> isLetter = Vector128.LessThan(letter, Vector128.Create((byte)6));
        bad |= ~(isDigit | isLetter);
        Vector128<byte> nibbles = Vector128.ConditionalSelect(isDigit, digit, letter + Vector128.Create((byte)10));

        // Nibble pairs to bytes, byte pairs to code points.
        Vector128<short> bytes = Ssse3.MultiplyAddAdjacent(nibbles, Vector128.Create((sbyte)16, 1, 16, 1, 16, 1, 16, 1, 16, 1, 16, 1, 16, 1, 16, 1));
        Vector128<int> codePoints = Sse2.MultiplyAddAdjacent(bytes, Vector128.Create((short)256, 1, 256, 1, 256, 1, 256, 1));

        // Three UTF-8 bytes: not below U+0800 (top five bits zero) and not a surrogate (top five bits 11011).
        Vector128<int> top = codePoints & Vector128.Create(0xF800);
        bad |= (Vector128.Equals(top, Vector128<int>.Zero) | Vector128.Equals(top, Vector128.Create(0xD800))).AsByte();
        if (bad != Vector128<byte>.Zero)
        {
            return false;
        }

        // 1110xxxx 10xxxxxx 10xxxxxx in the low three bytes of each lane, then the lanes packed to 12 bytes.
        Vector128<int> utf8 = Vector128.ShiftRightLogical(codePoints, 12)
            | (Vector128.ShiftLeft(codePoints, 2) & Vector128.Create(0x3F00))
            | (Vector128.ShiftLeft(codePoints, 16) & Vector128.Create(0x3F0000))
            | Vector128.Create(0x8080E0);
        Ssse3.Shuffle(utf8.AsByte(), Vector128.Create(0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80)).CopyTo(output);
        return true;
    }

    /// <summary>
    /// Decodes the escape sequence at <c>buf[src]</c> (the backslash).
    /// Returns (bytes consumed &lt;&lt; 32) | bytes written, or -1 when invalid.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Unescape(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
    {
        // Stage 1 guarantees that a byte follows every backslash inside a string (the string is closed).
        byte escape = buf[src + 1];
        if (escape != (byte)'u')
        {
            byte value = CharTables.Unescape(escape);
            if (value == 0)
            {
                return -1;
            }
            dst[d] = value;
            return (2L << 32) | 1;
        }
        if (Ssse3.IsSupported && buf.Length - src >= 24 && TryUnescapeFour(buf.Slice(src, 24), dst.Slice(d, 16)))
        {
            return (24L << 32) | 12;
        }
        return UnescapeUnicode(buf, src, dst, d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long UnescapeUnicode(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
    {
        if (buf.Length - src < 6)
        {
            return -1;
        }

        int codePoint = CharTables.HexToInt(buf.Slice(src + 2, 4));
        long consumed = 6;

        if ((uint)(codePoint - 0xD800) < 0x400)
        {
            // High surrogate: must be followed by \u + low surrogate.
            if (buf.Length - src < 12 || buf[src + 6] != (byte)'\\' || buf[src + 7] != (byte)'u')
            {
                return -1;
            }
            int low = CharTables.HexToInt(buf.Slice(src + 8, 4));
            uint lowBits = (uint)(low - 0xDC00);
            if (lowBits >= 0x400)
            {
                return -1;
            }
            codePoint = (((codePoint - 0xD800) << 10) | (int)lowBits) + 0x10000;
            consumed = 12;
        }
        else if ((uint)(codePoint - 0xDC00) < 0x400 || codePoint < 0)
        {
            // Lone low surrogate or invalid hex digit.
            return -1;
        }

        Span<byte> o = dst.Slice(d, 4);
        int written;
        if (codePoint < 0x80)
        {
            o[0] = (byte)codePoint;
            written = 1;
        }
        else if (codePoint < 0x800)
        {
            o[0] = (byte)(0xC0 | (codePoint >> 6));
            o[1] = (byte)(0x80 | (codePoint & 0x3F));
            written = 2;
        }
        else if (codePoint < 0x10000)
        {
            o[0] = (byte)(0xE0 | (codePoint >> 12));
            o[1] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
            o[2] = (byte)(0x80 | (codePoint & 0x3F));
            written = 3;
        }
        else
        {
            o[0] = (byte)(0xF0 | (codePoint >> 18));
            o[1] = (byte)(0x80 | ((codePoint >> 12) & 0x3F));
            o[2] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
            o[3] = (byte)(0x80 | (codePoint & 0x3F));
            written = 4;
        }
        return (consumed << 32) | (uint)written;
    }
}

/// <summary>The cursors of the tape builder after a string (<see cref="StringParser.ParseStringToTape"/>).</summary>
/// <remarks>16 bytes: returned in two registers.</remarks>
internal readonly struct Cursors(ulong tapeAndPos, long end)
{
    /// <summary>The tape index (low half) and the next structural.</summary>
    public readonly ulong TapeAndPos = tapeAndPos;

    /// <summary>The offset in the string buffer one past the string's bytes; negative for an invalid string.</summary>
    public readonly long End = end;
}

/// <summary>A string's tape word and the end of its bytes in the string buffer (<see cref="StringParser.ParseToWord"/>).</summary>
internal readonly struct StringWord(ulong word, int end)
{
    /// <summary>The tape word; 0 for an invalid string.</summary>
    public readonly ulong Word = word;

    /// <summary>The offset in the string buffer one past the string's bytes.</summary>
    public readonly int End = end;
}
