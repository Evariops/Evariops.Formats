using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Evariops.Formats.SimdJson.Internal;

internal static partial class Stage1
{
    /// <summary>
    /// The block loop of ARM64: the same work as the one of the other kernels, with everything that goes from a block to the
    /// next in a local variable.
    /// </summary>
    /// <remarks>
    /// <para>
    /// In the shared loop, the JIT keeps the fields of the scanner and of the classifier in memory. Each block then reads
    /// what the block before has just written, four times over for the UTF-8 errors of a block that is not ASCII. Here they
    /// stay in registers. On an Apple M4 Pro, with the copy: twitter 8% less time, citm_catalog 5%, canada 25%.
    /// </para>
    /// <para>
    /// As in the shared loop, the positions of a block are written while the next one is classified. The escapes are always
    /// <see cref="Branching"/>: the other choice keeps the shared loop.
    /// </para>
    /// </remarks>
    private static SimdJsonError RunNeon<TOutput>(ReadOnlySpan<byte> input, Span<uint> indices, Span<byte> chars, Span<byte> copy, Span<ulong> escapes, out int count, out BlockCounts counts)
        where TOutput : struct, IStage1Output
    {
        int tail = 0;
        int escapeBlocks = 0;
        ulong prevEscaped = 0;  // 1 if the first byte of the next block is escaped
        ulong prevInString = 0; // all ones if the next block starts inside a string
        ulong prevScalar = 0;   // 1 if the last byte of the previous block was a non-quote scalar byte
        ulong controls = 0;     // control characters found inside strings
        ulong pending = 0;      // the structurals of the previous block, not written yet
        Vector128<byte> error = default, incomplete = default, prevBlock = default;
        Vector128<byte> maxLast = Vector128.Create((byte)0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xF0 - 1, 0xE0 - 1, 0xC0 - 1);
        // The top bit, made so that the JIT does not know its value: it would load the constant again for each structural.
        ulong top = (ulong)(input.Length | 1) << 63;

        // (This stackalloc also keeps the method out of on-stack replacement: it is fully optimized at once.)
        Span<byte> padded = stackalloc byte[64];
        ReadOnlySpan<byte> block = padded, previous = padded;
        for (int at = 0; at < input.Length; at += 64)
        {
            if (at + 64 <= input.Length)
            {
                block = input.Slice(at, 64);
            }
            else
            {
                // Last partial block: padded with spaces so that the kernel always sees 64 bytes.
                if (input.Length < ShortText)
                {
                    LoadEndNeon(input, at, padded);
                }
                else
                {
                    padded.Fill((byte)' ');
                    input.Slice(at).CopyTo(padded);
                }
                block = padded;
            }
            Vector128<byte> v0 = Vector128.Create(block);
            Vector128<byte> v1 = Vector128.Create(block.Slice(16));
            Vector128<byte> v2 = Vector128.Create(block.Slice(32));
            Vector128<byte> v3 = Vector128.Create(block.Slice(48));
            if (TOutput.CopiesInput)
            {
                Span<byte> to = copy.Slice(at, 64);
                v0.CopyTo(to);
                v1.CopyTo(to.Slice(16));
                v2.CopyTo(to.Slice(32));
                v3.CopyTo(to.Slice(48));
            }
            Vector128Classifier.ClassifyArm(v0, v1, v2, v3, out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control);

            if ((((v0 | v1) | (v2 | v3)) & Vector128.Create((byte)0x80)) == Vector128<byte>.Zero)
            {
                error |= incomplete;
            }
            else
            {
                error |= Vector128Classifier.Utf8Errors(v0, prevBlock) | Vector128Classifier.Utf8Errors(v1, v0)
                    | Vector128Classifier.Utf8Errors(v2, v1) | Vector128Classifier.Utf8Errors(v3, v2);
                incomplete = AdvSimd.SubtractSaturate(v3, maxLast);
                prevBlock = v3;
            }

            // The steps of StructuralScanner.Next, which says why.
            if (TOutput.CopiesInput)
            {
                escapes[at >> 6] = backslash;
            }
            ulong escaped = prevEscaped;
            prevEscaped = 0;
            if (backslash != 0)
            {
                escapeBlocks++;
                escaped = Escaped(backslash, escaped, out prevEscaped);
            }
            ulong realQuote = quote & ~escaped;
            ulong inString = StructuralScanner.PrefixXor(realQuote) ^ prevInString;
            prevInString = (ulong)((long)inString >> 63);
            controls |= control & inString;
            ulong scalar = ~(op | whitespace);
            ulong nonQuoteScalar = scalar & ~realQuote;
            ulong scalarStart = scalar & ~((nonQuoteScalar << 1) | prevScalar);
            prevScalar = nonQuoteScalar >> 63;
            ulong structurals = (op | scalarStart) & ~(inString ^ realQuote);

            tail = FlattenNeon<TOutput>(indices, chars, previous, tail, (uint)at - 64, pending, top);
            pending = structurals;
            previous = block;
        }
        tail = FlattenNeon<TOutput>(indices, chars, previous, tail, (uint)((input.Length - 1) & ~63), pending, top);

        count = tail;
        counts = new BlockCounts { Blocks = (input.Length + 63) >> 6, Escapes = escapeBlocks };
        if ((error | incomplete) != Vector128<byte>.Zero)
        {
            return SimdJsonError.InvalidUtf8;
        }
        if (controls != 0)
        {
            return SimdJsonError.UnescapedControlCharacter;
        }
        if (prevInString != 0)
        {
            return SimdJsonError.UnclosedString;
        }
        return count == 0 ? SimdJsonError.Empty : SimdJsonError.None;
    }

    /// <summary>From this length on, the last bytes of a text are copied over spaces.</summary>
    private const int ShortText = 128;

    /// <summary>
    /// The last bytes of the input, less than 64, then spaces. They are put in place in registers and stored as they are loaded next, for
    /// the reason that <see cref="TryLoadEnd"/> gives: after a copy of them over spaces, the vectors would wait for several stores. With
    /// two whole blocks before, the CPU has enough to do meanwhile, and the copy is the faster one (see <see cref="ShortText"/>).
    /// </summary>
    /// <param name="input">The input.</param>
    /// <param name="at">The offset of the last block, a multiple of 64.</param>
    /// <param name="block">Where to write its 64 bytes.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]   // the loop of stage 1 keeps its registers
    private static void LoadEndNeon(ReadOnlySpan<byte> input, int at, Span<byte> block)
    {
        Vector128<byte> spaces = Vector128.Create((byte)' ');
        int last = input.Length - 16;
        if (last >= 0)
        {
            LoadOrSpaces(input, at, last, spaces).CopyTo(block);
            LoadOrSpaces(input, at + 16, last, spaces).CopyTo(block.Slice(16));
            LoadOrSpaces(input, at + 32, last, spaces).CopyTo(block.Slice(32));
            LoadOrSpaces(input, at + 48, last, spaces).CopyTo(block.Slice(48));
            return;
        }
        Vector128<byte> isText = Vector128.LessThan(Vector128<byte>.Indices, Vector128.Create((byte)input.Length));
        Vector128.ConditionalSelect(isText, Utf8StringWriter.LoadLast(input, input.Length), spaces).CopyTo(block);
        spaces.CopyTo(block.Slice(16));
        spaces.CopyTo(block.Slice(32));
        spaces.CopyTo(block.Slice(48));
    }

    /// <summary>The 16 bytes at <paramref name="at"/>, those past the end of the input being spaces. Without a branch on how many they are.</summary>
    /// <param name="input">The input.</param>
    /// <param name="at">The offset of the first byte, less than 64 after the end.</param>
    /// <param name="last">The offset of the last 16 bytes of the input.</param>
    /// <param name="spaces">Spaces.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LoadOrSpaces(ReadOnlySpan<byte> input, int at, int last, Vector128<byte> spaces)
    {
        int from = Math.Min(at, last);
        // A lookup beyond the register keeps the space that is there.
        return AdvSimd.Arm64.VectorTableLookupExtension(spaces, Vector128.Create(input.Slice(from, 16)), Vector128<byte>.Indices + Vector128.Create((byte)(at - from)));
    }

    /// <summary>The characters that the backslashes of a block escape; <paramref name="carry"/> is 1 when the last one escapes the next block's first byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Escaped(ulong backslash, ulong prevEscaped, out ulong carry)
    {
        const ulong EvenBits = 0x5555555555555555UL;
        backslash &= ~prevEscaped;
        ulong followsEscape = (backslash << 1) | prevEscaped;
        ulong oddSequenceStarts = backslash & ~EvenBits & ~followsEscape;
        ulong sequencesStartingOnEvenBits = oddSequenceStarts + backslash;
        carry = sequencesStartingOnEvenBits < oddSequenceStarts ? 1UL : 0UL;
        return (EvenBits ^ (sequencesStartingOnEvenBits << 1)) & followsEscape;
    }

    /// <summary>
    /// <see cref="Flatten{TOutput}"/> on the reversed bits: ARM64 counts leading zeros only, and would reverse the mask again for
    /// each structural. <paramref name="top"/> is the top bit.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FlattenNeon<TOutput>(Span<uint> indices, Span<byte> chars, ReadOnlySpan<byte> block, int tail, uint idx, ulong bits, ulong top)
        where TOutput : struct, IStage1Output
    {
        if (bits == 0)
        {
            return tail;
        }
        int cnt = BitOperations.PopCount(bits);
        ulong left = ArmBase.Arm64.ReverseElementBits(bits);
        Span<uint> dst = indices.Slice(tail, 8);
        Span<byte> to = TOutput.WritesChars ? chars.Slice(tail, 8) : default;
        Write<TOutput>(dst, to, 0, idx, block, ref left, top);
        Write<TOutput>(dst, to, 1, idx, block, ref left, top);
        Write<TOutput>(dst, to, 2, idx, block, ref left, top);
        Write<TOutput>(dst, to, 3, idx, block, ref left, top);
        Write<TOutput>(dst, to, 4, idx, block, ref left, top);
        Write<TOutput>(dst, to, 5, idx, block, ref left, top);
        Write<TOutput>(dst, to, 6, idx, block, ref left, top);
        Write<TOutput>(dst, to, 7, idx, block, ref left, top);
        if (cnt > 8)
        {
            dst = indices.Slice(tail + 8, cnt - 8);
            to = TOutput.WritesChars ? chars.Slice(tail + 8, cnt - 8) : default;
            for (int i = 0; i < dst.Length; i++)
            {
                Write<TOutput>(dst, to, i, idx, block, ref left, top);
            }
        }
        return tail + cnt;
    }

    /// <summary>Writes the position of the first bit of reversed <paramref name="bits"/>, which is cleared; 64 when there is none.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write<TOutput>(Span<uint> indices, Span<byte> chars, int i, uint idx, ReadOnlySpan<byte> block, ref ulong bits, ulong top)
        where TOutput : struct, IStage1Output
    {
        int position = BitOperations.LeadingZeroCount(bits);
        bits &= ~(top >> position); // when there is no bit left, clears one of none
        indices[i] = idx + (uint)position;
        if (TOutput.WritesChars)
        {
            chars[i] = block[position & 63]; // past the last one, any character
        }
    }
}
