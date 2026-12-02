using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;

namespace SimdJson.Internal;

/// <summary>
/// Classifies one 64-byte block into bitmasks (bit i = byte i) and validates UTF-8 incrementally.
/// Implemented by one struct per SIMD width; the JIT specializes <see cref="Stage1.Run{T}"/> for each.
/// </summary>
internal unsafe interface IBlockClassifier
{
    void Classify(byte* block, out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control);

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

internal static unsafe class Stage1
{
    /// <summary>
    /// Finds the structural characters of <paramref name="buf"/> and writes their offsets to <paramref name="indices"/>
    /// (capacity: len + 80 entries). Validates UTF-8, unescaped control characters and string termination.
    /// </summary>
    public static SimdJsonError Run<T>(T classifier, byte* buf, int len, uint* indices, out int count)
        where T : struct, IBlockClassifier
    {
        StructuralScanner scanner = default;
        uint* tail = indices;
        int fullEnd = len & ~63;
        int idx = 0;

        for (; idx < fullEnd; idx += 64)
        {
            classifier.Classify(buf + idx, out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control);
            ulong structurals = scanner.Next(backslash, quote, whitespace, op, control);
            tail = Flatten(tail, (uint)idx, structurals);
        }

        if (idx < len)
        {
            // Last partial block: copy it to a buffer padded with spaces so we never read past the input.
            byte* block = stackalloc byte[64];
            Unsafe.InitBlockUnaligned(block, (byte)' ', 64);
            Unsafe.CopyBlockUnaligned(block, buf + idx, (uint)(len - idx));
            classifier.Classify(block, out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control);
            ulong structurals = scanner.Next(backslash, quote, whitespace, op, control);
            tail = Flatten(tail, (uint)idx, structurals);
        }

        count = (int)(tail - indices);

        if (classifier.HasUtf8Error())
        {
            return SimdJsonError.Utf8Error;
        }
        if (scanner.UnescapedError != 0)
        {
            return SimdJsonError.UnescapedChars;
        }
        if (scanner.EndsInsideString)
        {
            return SimdJsonError.UnclosedString;
        }
        return count == 0 ? SimdJsonError.Empty : SimdJsonError.None;
    }

    /// <summary>
    /// Writes <c>idx + position</c> for every set bit. Writes speculatively in groups of 8
    /// (up to 16 entries past the real end), which is why the index buffer has slack.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint* Flatten(uint* tail, uint idx, ulong bits)
    {
        if (bits == 0)
        {
            return tail;
        }

        int cnt = BitOperations.PopCount(bits);

        tail[0] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        tail[1] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        tail[2] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        tail[3] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        tail[4] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        tail[5] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        tail[6] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
        tail[7] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;

        if (cnt > 8)
        {
            tail[8] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            tail[9] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            tail[10] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            tail[11] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            tail[12] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            tail[13] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            tail[14] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;
            tail[15] = idx + (uint)BitOperations.TrailingZeroCount(bits); bits &= bits - 1;

            if (cnt > 16)
            {
                int i = 16;
                do
                {
                    tail[i] = idx + (uint)BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    i++;
                }
                while (i < cnt);
            }
        }

        return tail + cnt;
    }
}
