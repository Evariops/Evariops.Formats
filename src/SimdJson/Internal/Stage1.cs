using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;

namespace SimdJson.Internal;

/// <summary>
/// Classifies one 64-byte block into bitmasks (bit i = byte i) and validates UTF-8 incrementally.
/// Implemented by one struct per SIMD width; the JIT specializes <see cref="Stage1.Run{T}(ReadOnlySpan{byte}, Span{uint}, out int)"/> for each.
/// </summary>
internal interface IBlockClassifier<TSelf>
    where TSelf : struct, IBlockClassifier<TSelf>
{
    /// <summary>Creates the kernel state for one input (the scalar kernel validates UTF-8 up front).</summary>
    static abstract TSelf Create(ReadOnlySpan<byte> input);

    /// <summary>Whether the structural indices of this kernel are extracted with AVX-512 VBMI2 compress.</summary>
    static abstract bool UsesCompressFlatten { get; }

    /// <summary>Classifies <paramref name="block"/> (exactly 64 bytes): one bit per byte in each output mask.</summary>
    void Classify(ReadOnlySpan<byte> block, out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control);

    /// <summary>Call once after the last block. Returns true if the input was not valid UTF-8.</summary>
    bool HasUtf8Error();
}

/// <summary>
/// Scalar part of stage 1, shared by all kernels: escape detection, string mask (prefix XOR),
/// scalar-start detection. Works on 64-bit masks and carries state from block to block.
/// </summary>
internal struct StructuralScanner
{
    private const ulong EvenBits = 0x5555555555555555UL;

    private ulong _prevEscaped;   // 1 if the first byte of the next block is escaped
    private ulong _prevInString;  // all ones if the next block starts inside a string
    private ulong _prevScalar;    // 1 if the last byte of the previous block was a non-quote scalar byte
    public ulong UnescapedError;  // control characters found inside strings

    public readonly bool EndsInsideString => _prevInString != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong Next(ulong backslash, ulong quote, ulong whitespace, ulong op, ulong control)
    {
        // 1. Escaped characters: the character after an odd-length run of backslashes.
        ulong escaped;
        if (backslash == 0)
        {
            escaped = _prevEscaped;
            _prevEscaped = 0;
        }
        else
        {
            backslash &= ~_prevEscaped;
            ulong followsEscape = (backslash << 1) | _prevEscaped;
            ulong oddSequenceStarts = backslash & ~EvenBits & ~followsEscape;
            ulong sequencesStartingOnEvenBits = oddSequenceStarts + backslash;
            _prevEscaped = sequencesStartingOnEvenBits < oddSequenceStarts ? 1UL : 0UL; // carry out
            ulong invertMask = sequencesStartingOnEvenBits << 1;
            escaped = (EvenBits ^ invertMask) & followsEscape;
        }

        // 2. String mask: bits between an opening quote (included) and a closing quote (excluded).
        ulong realQuote = quote & ~escaped;
        ulong inString = PrefixXor(realQuote) ^ _prevInString;
        _prevInString = (ulong)((long)inString >> 63);
        UnescapedError |= control & inString;

        // 3. Structural characters: operators plus the first byte of every scalar (strings included).
        ulong scalar = ~(op | whitespace);
        ulong nonQuoteScalar = scalar & ~realQuote;
        ulong followsNonQuoteScalar = (nonQuoteScalar << 1) | _prevScalar;
        _prevScalar = nonQuoteScalar >> 63;
        ulong potentialScalarStart = scalar & ~followsNonQuoteScalar;
        ulong stringTail = inString ^ realQuote; // inside strings, closing quote included, opening quote excluded
        return (op | potentialScalarStart) & ~stringTail;
    }

    /// <summary>Bit i of the result is the XOR of bits 0..i of <paramref name="x"/> (carry-less multiply by all ones).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong PrefixXor(ulong x)
    {
        if (Pclmulqdq.IsSupported)
        {
            return Pclmulqdq.CarrylessMultiply(Vector128.CreateScalar(x), Vector128<ulong>.AllBitsSet, 0).ToScalar();
        }

        if (ArmAes.IsSupported)
        {
            return ArmAes.PolynomialMultiplyWideningLower(Vector64.CreateScalar(x), Vector64<ulong>.AllBitsSet).ToScalar();
        }

        x ^= x << 1;
        x ^= x << 2;
        x ^= x << 4;
        x ^= x << 8;
        x ^= x << 16;
        x ^= x << 32;
        return x;
    }
}

internal static class Stage1
{
    /// <summary>
    /// Entries needed in the index buffer past the last structural: the flattening step writes whole
    /// groups of 16 (scalar) or 64 (compress) entries starting at the current tail.
    /// </summary>
    public const int IndexSlack = 80;

    /// <summary>
    /// Finds the structural characters of <paramref name="input"/> and writes their offsets to <paramref name="indices"/>
    /// (length at least <c>input.Length + IndexSlack</c>). Validates UTF-8, unescaped control characters and string termination.
    /// </summary>
    /// <remarks>The kernel state is created here rather than by the caller: the caller then has no large struct
    /// local to zero on every parse (the AVX-512 state alone is 192 bytes).</remarks>
    public static SimdJsonError Run<T>(ReadOnlySpan<byte> input, Span<uint> indices, out int count)
        where T : struct, IBlockClassifier<T>
        => Run(T.Create(input), input, indices, out count);

    /// <summary>Same as <see cref="Run{T}(ReadOnlySpan{byte}, Span{uint}, out int)"/> with a given kernel state (tests).</summary>
    public static SimdJsonError Run<T>(T classifier, ReadOnlySpan<byte> input, Span<uint> indices, out int count)
        where T : struct, IBlockClassifier<T>
    {
        StructuralScanner scanner = default;
        int tail = 0;
        int len = input.Length;
        int idx = 0;

        for (; idx <= len - 64; idx += 64)
        {
            classifier.Classify(input.Slice(idx, 64), out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control);
            ulong structurals = scanner.Next(backslash, quote, whitespace, op, control);
            tail = T.UsesCompressFlatten
                ? FlattenCompress(indices, tail, (uint)idx, structurals)
                : Flatten(indices, tail, (uint)idx, structurals);
        }

        if (idx < len)
        {
            // Last partial block: copied to a buffer padded with spaces so that the kernels always see 64 bytes.
            // (This stackalloc also keeps the method out of on-stack replacement: it is fully optimized at once.)
            Span<byte> block = stackalloc byte[64];
            block.Fill((byte)' ');
            input.Slice(idx).CopyTo(block);
            classifier.Classify(block, out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control);
            ulong structurals = scanner.Next(backslash, quote, whitespace, op, control);
            tail = T.UsesCompressFlatten
                ? FlattenCompress(indices, tail, (uint)idx, structurals)
                : Flatten(indices, tail, (uint)idx, structurals);
        }

        count = tail;

        if (classifier.HasUtf8Error())
        {
            return SimdJsonError.InvalidUtf8;
        }
        if (scanner.UnescapedError != 0)
        {
            return SimdJsonError.UnescapedControlCharacter;
        }
        if (scanner.EndsInsideString)
        {
            return SimdJsonError.UnclosedString;
        }
        return count == 0 ? SimdJsonError.Empty : SimdJsonError.None;
    }

    /// <summary>
    /// Writes <c>idx + position</c> for every set bit. Writes speculatively in groups of 8 (up to 16 entries
    /// past the real end, within <see cref="IndexSlack"/>), which keeps the common case free of data-dependent branches.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Flatten(Span<uint> indices, int tail, uint idx, ulong bits)
    {
        if (bits == 0)
        {
            return tail;
        }

        int cnt = BitOperations.PopCount(bits);
        Span<uint> dst = indices.Slice(tail, 16);

        dst[0] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        dst[1] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        dst[2] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        dst[3] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        dst[4] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        dst[5] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        dst[6] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        dst[7] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;

        if (cnt > 8)
        {
            dst[8] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            dst[9] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            dst[10] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            dst[11] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            dst[12] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            dst[13] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            dst[14] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            dst[15] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;

            if (cnt > 16)
            {
                Span<uint> rest = indices.Slice(tail + 16, cnt - 16);
                for (int i = 0; i < rest.Length; i++)
                {
                    rest[i] = idx + (uint)BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                }
            }
        }

        return tail + cnt;
    }

    /// <summary>
    /// AVX-512 VBMI2 version: packs the positions of the set bits with <c>vpcompressb</c>, widens them to 32 bits
    /// and stores 16 entries at a time. Blocks with up to 16 structurals take a single branch-free path.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FlattenCompress(Span<uint> indices, int tail, uint idx, ulong bits)
    {
        if (bits == 0)
        {
            return tail;
        }

        int cnt = BitOperations.PopCount(bits);

        // There is no public API to turn an integer into a vector mask: spread byte k of the mask over lanes
        // 8k..8k+7, then keep the lanes whose own bit is set.
        Vector512<byte> spread = Avx512BW.Shuffle(Vector512.Create(bits).AsByte(), Vector512.Create(
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1,
            2, 2, 2, 2, 2, 2, 2, 2, 3, 3, 3, 3, 3, 3, 3, 3,
            4, 4, 4, 4, 4, 4, 4, 4, 5, 5, 5, 5, 5, 5, 5, 5,
            6, 6, 6, 6, 6, 6, 6, 6, 7, 7, 7, 7, 7, 7, 7, 7));
        Vector512<byte> select = Vector512.Create(0x8040201008040201UL).AsByte();
        Vector512<byte> mask = Vector512.Equals(spread & select, select);
        Vector512<byte> positions = Avx512Vbmi2.Compress(Vector512<byte>.Zero, mask, Vector512<byte>.Indices);

        Span<uint> dst = indices.Slice(tail, 64);
        Vector512<uint> start = Vector512.Create(idx);
        (Avx512F.ConvertToVector512UInt32(positions.GetLower().GetLower()) + start).CopyTo(dst);
        if (cnt > 16)
        {
            (Avx512F.ConvertToVector512UInt32(positions.GetLower().GetUpper()) + start).CopyTo(dst.Slice(16));
            if (cnt > 32)
            {
                (Avx512F.ConvertToVector512UInt32(positions.GetUpper().GetLower()) + start).CopyTo(dst.Slice(32));
                (Avx512F.ConvertToVector512UInt32(positions.GetUpper().GetUpper()) + start).CopyTo(dst.Slice(48));
            }
        }

        return tail + cnt;
    }
}
