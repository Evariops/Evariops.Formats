using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// Classifies one 64-byte block into bitmasks (bit i = byte i) and validates UTF-8 incrementally.
/// Implemented by one struct per SIMD width; the JIT specializes <see cref="Stage1.Run{T}(ReadOnlySpan{byte}, uint[], out int)"/> for each.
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
/// How stage 1 makes one of its per-block choices: with a branch (<see cref="Branching"/>) or with branch-free code
/// that does the work of both outcomes (<see cref="BranchFree"/>). The branch costs nothing where most blocks take
/// the same way, and a misprediction in every few blocks where they mix, as in records that each have an escaped
/// string.
/// </summary>
internal interface IBlockChoice
{
    static abstract bool IsBranchFree { get; }
}

/// <summary>A branch per block: the default.</summary>
internal struct Branching : IBlockChoice
{
    public static bool IsBranchFree => false;
}

/// <summary>Branch-free code: for blocks that mix the outcomes of the branch.</summary>
internal struct BranchFree : IBlockChoice
{
    public static bool IsBranchFree => true;
}

/// <summary>
/// What stage 1 writes besides the structural indices: a type rather than a test of the buffers in each block.
/// </summary>
internal interface IStage1Output
{
    /// <summary>The structural characters, for streams.</summary>
    static abstract bool WritesChars { get; }

    /// <summary>
    /// A copy of the input, and the backslashes of each block, for the strings that <see cref="TapeBuilder.BuildInPlace"/>
    /// leaves where they are.
    /// </summary>
    static abstract bool CopiesInput { get; }
}

/// <summary>Stage 1 writes the structural indices only.</summary>
internal struct IndicesOnly : IStage1Output
{
    public static bool WritesChars => false;

    public static bool CopiesInput => false;
}

/// <summary>Stage 1 writes the structural characters too.</summary>
internal struct WithChars : IStage1Output
{
    public static bool WritesChars => true;

    public static bool CopiesInput => false;
}

/// <summary>Stage 1 copies the input too.</summary>
internal struct WithCopy : IStage1Output
{
    public static bool WritesChars => false;

    public static bool CopiesInput => true;
}

/// <summary>
/// What stage 1 saw of the blocks, for the choice of <see cref="IBlockChoice"/> on the next input; counted where the
/// choice is <see cref="Branching"/> only.
/// </summary>
internal struct BlockCounts
{
    /// <summary>The 64-byte blocks, the last partial one included.</summary>
    public int Blocks;

    /// <summary>Blocks with a backslash.</summary>
    public int Escapes;

    /// <summary>Blocks of more than 16 structurals (AVX-512 VBMI2 flattening only).</summary>
    public int Dense;
}

/// <summary>
/// Scalar part of stage 1, shared by all kernels: escape detection, string mask (prefix XOR),
/// scalar-start detection. Works on 64-bit masks and carries state from block to block.
/// </summary>
internal struct StructuralScanner
{
    private const ulong EvenBits = 0x5555555555555555UL;
    private const ulong OddBits = 0xAAAAAAAAAAAAAAAAUL;

    private ulong _prevEscaped;   // 1 if the first byte of the next block is escaped
    private ulong _prevInString;  // all ones if the next block starts inside a string
    private ulong _prevScalar;    // 1 if the last byte of the previous block was a non-quote scalar byte
    public ulong UnescapedError;  // control characters found inside strings

    public readonly bool EndsInsideString => _prevInString != 0;

    /// <summary>The structurals of the next block; <paramref name="escapeBlocks"/> counts the blocks with a backslash
    /// (with <see cref="Branching"/> only).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong Next<TEscapes>(ulong backslash, ulong quote, ulong whitespace, ulong op, ulong control, ref int escapeBlocks)
        where TEscapes : struct, IBlockChoice
    {
        // 1. Escaped characters: the character after an odd-length run of backslashes.
        ulong escaped;
        if (TEscapes.IsBranchFree)
        {
            // simdjson's json_escape_scanner: in a run of backslashes, the subtraction carries from its start, and the
            // odd bits tell the escapes from the escaped bytes; code has both.
            ulong potentialEscape = backslash & ~_prevEscaped;
            ulong code = (((potentialEscape << 1) | OddBits) - potentialEscape) ^ OddBits;
            escaped = code ^ (backslash | _prevEscaped);
            _prevEscaped = (code & backslash) >> 63;
        }
        else if (backslash == 0)
        {
            escaped = _prevEscaped;
            _prevEscaped = 0;
        }
        else
        {
            escapeBlocks++;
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
        // A branch rather than an accumulated mask: a control character in a string is an error, rare, and the loop of
        // stage 1 then carries one register less (it spilled three of its values at each block).
        if ((control & inString) != 0)
        {
            UnescapedError = 1;
        }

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

internal static partial class Stage1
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
    public static SimdJsonError Run<T>(ReadOnlySpan<byte> input, uint[] indices, out int count)
        where T : struct, IBlockClassifier<T>
        => Run<T, Branching, Branching, IndicesOnly>(T.Create(input), input, indices, default, default, default, out count, out _);

    /// <summary>
    /// Same as <see cref="Run{T}(ReadOnlySpan{byte}, uint[], out int)"/>, and writes the structural characters to
    /// <paramref name="chars"/> (<c>chars[k] == input[indices[k]]</c>; length at least <c>input.Length + IndexSlack</c>),
    /// which the tape builder of streams reads instead of the input.
    /// </summary>
    public static SimdJsonError Run<T>(ReadOnlySpan<byte> input, uint[] indices, byte[] chars, out int count)
        where T : struct, IBlockClassifier<T>
        => Run<T, Branching, Branching, WithChars>(T.Create(input), input, indices, chars, default, default, out count, out _);

    /// <summary>
    /// Same as <see cref="Run{T, TEscapes, TDense}(ReadOnlySpan{byte}, uint[], out int, out BlockCounts)"/>, and writes
    /// the structural characters to <paramref name="chars"/>, as <see cref="Run{T}(ReadOnlySpan{byte}, uint[], byte[], out int)"/>.
    /// </summary>
    public static SimdJsonError Run<T, TEscapes, TDense>(ReadOnlySpan<byte> input, uint[] indices, byte[] chars, out int count, out BlockCounts counts)
        where T : struct, IBlockClassifier<T>
        where TEscapes : struct, IBlockChoice
        where TDense : struct, IBlockChoice
        => Run<T, TEscapes, TDense, WithChars>(T.Create(input), input, indices, chars, default, default, out count, out counts);

    /// <summary>
    /// Same as <see cref="Run{T}(ReadOnlySpan{byte}, uint[], out int)"/>, with a choice of branches: for the escapes
    /// (<typeparamref name="TEscapes"/>) and for blocks of more than 16 structurals (<typeparamref name="TDense"/>,
    /// AVX-512 VBMI2 flattening only). <paramref name="counts"/> tells what the blocks showed, for the branches of
    /// choice <see cref="Branching"/>.
    /// </summary>
    public static SimdJsonError Run<T, TEscapes, TDense>(ReadOnlySpan<byte> input, uint[] indices, out int count, out BlockCounts counts)
        where T : struct, IBlockClassifier<T>
        where TEscapes : struct, IBlockChoice
        where TDense : struct, IBlockChoice
        => Run<T, TEscapes, TDense, IndicesOnly>(T.Create(input), input, indices, default, default, default, out count, out counts);

    /// <summary>
    /// Same as <see cref="Run{T}(ReadOnlySpan{byte}, uint[], out int)"/>, and copies the input to <paramref name="copy"/>
    /// (length at least <c>input.Length + 64</c>) and the backslashes of each block of 64 bytes, one bit per byte, to
    /// <paramref name="escapes"/> (one entry per block): what <see cref="TapeBuilder.BuildInPlace"/> needs.
    /// </summary>
    public static SimdJsonError RunWithCopy<T>(ReadOnlySpan<byte> input, uint[] indices, byte[] copy, ulong[] escapes, out int count, out BlockCounts counts)
        where T : struct, IBlockClassifier<T>
        => Run<T, Branching, Branching, WithCopy>(T.Create(input), input, indices, default, copy, escapes, out count, out counts);

    /// <summary>Same as <see cref="Run{T}(ReadOnlySpan{byte}, uint[], out int)"/> with a given kernel state (tests).</summary>
    public static SimdJsonError Run<T>(T classifier, ReadOnlySpan<byte> input, uint[] indices, out int count)
        where T : struct, IBlockClassifier<T>
        => Run<T, Branching, Branching, IndicesOnly>(classifier, input, indices, default, default, default, out count, out _);

    /// <summary>
    /// Same as <see cref="Run{T, TEscapes, TDense}(ReadOnlySpan{byte}, uint[], out int, out BlockCounts)"/> with a
    /// given kernel state (tests).
    /// </summary>
    public static SimdJsonError Run<T, TEscapes, TDense>(T classifier, ReadOnlySpan<byte> input, uint[] indices, out int count, out BlockCounts counts)
        where T : struct, IBlockClassifier<T>
        where TEscapes : struct, IBlockChoice
        where TDense : struct, IBlockChoice
        => Run<T, TEscapes, TDense, IndicesOnly>(classifier, input, indices, default, default, default, out count, out counts);

    /// <summary>The stage 1 of all the others: the structural characters go to <paramref name="chars"/> with <see cref="WithChars"/>.</summary>
    /// <remarks>
    /// Each block is flattened at the next turn of the loop, as simdjson does (<c>indexer.write(idx - 64, prev_structurals)</c>):
    /// the flattening then waits for nothing, and its long chain (mask, compression, stores) runs while the next block is
    /// classified. On the demo's records, stage 1 went from 35 to 28 cycles per block.
    /// </remarks>
    /// <remarks>
    /// The buffers come as spans: the JIT tests them for null once, here, rather than at each block.
    /// </remarks>
    private static SimdJsonError Run<T, TEscapes, TDense, TOutput>(T classifier, ReadOnlySpan<byte> input, Span<uint> indices, Span<byte> chars, Span<byte> copy, Span<ulong> escapes, out int count, out BlockCounts counts)
        where T : struct, IBlockClassifier<T>
        where TEscapes : struct, IBlockChoice
        where TDense : struct, IBlockChoice
        where TOutput : struct, IStage1Output
    {
        if (AdvSimd.Arm64.IsSupported && typeof(T) == typeof(Vector128Classifier) && typeof(TEscapes) == typeof(Branching))
        {
            return RunNeon<TOutput>(input, indices, chars, copy, escapes, out count, out counts);
        }

        StructuralScanner scanner = default;
        int tail = 0;
        int len = input.Length;
        int idx = 0;
        int escapeBlocks = 0;
        int denseBlocks = 0;

        // The constants of the flattening, loaded once: the JIT does not hoist them out of the loop.
        Vector512<byte> shifts = default, lanes = default;
        if (T.UsesCompressFlatten)
        {
            shifts = (Vector512<byte>.Indices + Vector512.Create((byte)57)) & Vector512.Create((byte)63);
            lanes = Vector512<byte>.Indices;
        }
        // The rest of the input rather than an offset into it: the JIT then drops the range checks of the blocks.
        ReadOnlySpan<byte> rest = input;
        if (rest.Length >= 64)
        {
            // With the compression, the block whose characters are written next stays in a register: loaded here, the
            // classifier's load of the same bytes reuses it.
            Vector512<byte> previousBytes = T.UsesCompressFlatten && TOutput.WritesChars ? Vector512.Create(rest) : default;
            classifier.Classify(rest.Slice(0, 64), out ulong backslash0, out ulong quote0, out ulong whitespace0, out ulong op0, out ulong control0);
            if (TOutput.CopiesInput)
            {
                rest.Slice(0, 64).CopyTo(copy);
                escapes[0] = backslash0;
            }
            ulong pending = scanner.Next<TEscapes>(backslash0, quote0, whitespace0, op0, control0, ref escapeBlocks);
            ReadOnlySpan<byte> previous = rest.Slice(0, 64);
            rest = rest.Slice(64);
            while (rest.Length >= 64)
            {
                Vector512<byte> bytes = T.UsesCompressFlatten && TOutput.WritesChars ? Vector512.Create(rest) : default;
                classifier.Classify(rest.Slice(0, 64), out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control);
                if (TOutput.CopiesInput)
                {
                    rest.Slice(0, 64).CopyTo(copy.Slice(idx + 64, 64));
                    escapes[(idx >> 6) + 1] = backslash;
                }
                ulong structurals = scanner.Next<TEscapes>(backslash, quote, whitespace, op, control, ref escapeBlocks);
                tail = T.UsesCompressFlatten
                    ? FlattenCompress<TDense, TOutput>(indices, chars, previousBytes, tail, (uint)idx, pending, ref denseBlocks, shifts, lanes)
                    : Flatten<TOutput>(indices, chars, previous, tail, (uint)idx, pending);
                pending = structurals;
                previousBytes = bytes;
                previous = rest.Slice(0, 64);
                rest = rest.Slice(64);
                idx += 64;
            }
            tail = T.UsesCompressFlatten
                ? FlattenCompress<TDense, TOutput>(indices, chars, previousBytes, tail, (uint)idx, pending, ref denseBlocks, shifts, lanes)
                : Flatten<TOutput>(indices, chars, previous, tail, (uint)idx, pending);
            idx += 64;
        }

        if (!rest.IsEmpty)
        {
            // Last partial block. (This stackalloc also keeps the method out of on-stack replacement: it is fully optimized at once.)
            Span<byte> block = stackalloc byte[64];
            ulong backslash, quote, whitespace, op, control;
            if (!TOutput.WritesChars && Vector256.IsHardwareAccelerated && TryLoadEnd(input, rest.Length, block, out int head, out int shift))
            {
                // The bits of each byte are moved to its place, then those past the end say spaces.
                classifier.Classify(block, out backslash, out quote, out whitespace, out op, out control);
                backslash = Place(backslash, head, shift);
                quote = Place(quote, head, shift);
                op = Place(op, head, shift);
                control = Place(control, head, shift);
                whitespace = Place(whitespace, head, shift) | (ulong.MaxValue << rest.Length);
            }
            else
            {
                // Copied to a buffer padded with spaces so that the kernels always see 64 bytes.
                block.Fill((byte)' ');
                rest.CopyTo(block);
                classifier.Classify(block, out backslash, out quote, out whitespace, out op, out control);
            }
            if (TOutput.CopiesInput)
            {
                rest.CopyTo(copy.Slice(idx));
                escapes[idx >> 6] = backslash;
            }
            ulong structurals = scanner.Next<TEscapes>(backslash, quote, whitespace, op, control, ref escapeBlocks);
            tail = T.UsesCompressFlatten
                ? FlattenCompress<TDense, TOutput>(indices, chars, TOutput.WritesChars ? Vector512.Create((ReadOnlySpan<byte>)block) : default, tail, (uint)idx, structurals, ref denseBlocks, shifts, lanes)
                : Flatten<TOutput>(indices, chars, block, tail, (uint)idx, structurals);
        }

        count = tail;
        counts = new BlockCounts { Blocks = (len + 63) >> 6, Escapes = escapeBlocks, Dense = denseBlocks };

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
    /// Loads the last <paramref name="count"/> bytes of the input, less than a block, without copying them one after the
    /// other: a vector read from several stores waits for all of them to reach the cache, which costs a short document more
    /// than its classification.
    /// </summary>
    /// <param name="input">The input.</param>
    /// <param name="count">The bytes after the last whole block, one at least.</param>
    /// <param name="block">
    /// The last 64 bytes of the input; or, when it has less, its first half and its second one, which overlap.
    /// </param>
    /// <param name="head">The bytes at the start of the block that are at their place, 0 when there are none.</param>
    /// <param name="shift">How far the others are after theirs.</param>
    /// <returns>false when there are bytes beyond ASCII, whose check needs the order of the input, or less than 8 bytes.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]   // the loop of stage 1 keeps its registers
    private static bool TryLoadEnd(ReadOnlySpan<byte> input, int count, Span<byte> block, out int head, out int shift)
    {
        int length = input.Length;
        Vector256<byte> low, high;
        if (length >= 64)
        {
            low = Vector256.Create(input.Slice(length - 64));
            high = Vector256.Create(input.Slice(length - 32));
            head = 0;
            shift = 64 - count;
        }
        else if (length >= 32)
        {
            low = Vector256.Create(input);
            high = Vector256.Create(input.Slice(length - 32));
            head = 32;
            shift = 64 - length;
        }
        else if (length >= 16)
        {
            low = Vector256.Create(Vector128.Create(input), Vector128.Create(input.Slice(length - 16)));
            high = Vector256.Create((byte)' ');
            head = 16;
            shift = 32 - length;
        }
        else if (length >= 8)
        {
            low = Vector256.Create(Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(input), BinaryPrimitives.ReadUInt64LittleEndian(input.Slice(length - 8))).AsByte(), Vector128.Create((byte)' '));
            high = Vector256.Create((byte)' ');
            head = 8;
            shift = 16 - length;
        }
        else
        {
            head = shift = 0;
            return false;
        }
        // Stored as the kernel loads it.
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512.Create(low, high).CopyTo(block);
        }
        else
        {
            low.CopyTo(block);
            high.CopyTo(block.Slice(32));
        }
        return (low | high).ExtractMostSignificantBits() == 0;
    }

    /// <summary>The bits of a block of <see cref="TryLoadEnd"/>, each at the place of its byte in the input.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Place(ulong bits, int head, int shift)
    {
        ulong first = (1UL << head) - 1;
        return (bits & first) | ((bits & ~first) >> shift);
    }

    /// <summary>
    /// Writes <c>idx + position</c> for every set bit. Writes speculatively in groups of 8 (up to 16 entries
    /// past the real end, within <see cref="IndexSlack"/>), which keeps the common case free of data-dependent branches.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Flatten<TOutput>(Span<uint> indices, Span<byte> chars, ReadOnlySpan<byte> block, int tail, uint idx, ulong bits)
        where TOutput : struct, IStage1Output
    {
        if (bits == 0)
        {
            return tail;
        }
        if (TOutput.WritesChars)
        {
            ulong rest = bits;
            for (int i = tail; rest != 0; i++)
            {
                chars[i] = block[BitOperations.TrailingZeroCount(rest)];
                rest &= rest - 1;
            }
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
    /// and stores 16 entries at a time. Blocks with up to 16 structurals take a single branch-free path; with
    /// <see cref="BranchFree"/>, blocks with up to 32, the first 32 entries being always written. With
    /// <see cref="Branching"/>, <paramref name="denseBlocks"/> counts the blocks of more than 16 structurals. The
    /// structural characters of <paramref name="block"/> go to <paramref name="chars"/> (<c>vpermb</c>) with <see cref="WithChars"/>. <paramref name="shifts"/>
    /// and <paramref name="lanes"/> are constants that the caller loads once.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FlattenCompress<TDense, TOutput>(Span<uint> indices, Span<byte> chars, Vector512<byte> block, int tail, uint idx, ulong bits, ref int denseBlocks, Vector512<byte> shifts, Vector512<byte> lanes)
        where TDense : struct, IBlockChoice
        where TOutput : struct, IStage1Output
    {
        if (bits == 0)
        {
            return tail;
        }

        int cnt = BitOperations.PopCount(bits);

        // There is no public API to turn an integer into a vector mask: vpmultishiftqb brings bit k of the mask to the
        // top bit of byte k (shifts holds 8k - 7, modulo 64, in byte k), which is what the compression tests.
        Vector512<byte> mask = Avx512Vbmi.MultiShift(shifts, Vector512.Create(bits));
        Vector512<byte> positions = Avx512Vbmi2.Compress(Vector512<byte>.Zero, mask, lanes);
        if (TOutput.WritesChars)
        {
            Avx512Vbmi.PermuteVar64x8(block, positions).CopyTo(chars.Slice(tail, 64));
        }

        Span<uint> dst = indices.Slice(tail, 64);
        Vector512<uint> start = Vector512.Create(idx);
        (Avx512F.ConvertToVector512UInt32(positions.GetLower().GetLower()) + start).CopyTo(dst);
        if (TDense.IsBranchFree)
        {
            (Avx512F.ConvertToVector512UInt32(positions.GetLower().GetUpper()) + start).CopyTo(dst.Slice(16));
            if (cnt > 32)
            {
                (Avx512F.ConvertToVector512UInt32(positions.GetUpper().GetLower()) + start).CopyTo(dst.Slice(32));
                (Avx512F.ConvertToVector512UInt32(positions.GetUpper().GetUpper()) + start).CopyTo(dst.Slice(48));
            }
        }
        else if (cnt > 16)
        {
            denseBlocks++;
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
