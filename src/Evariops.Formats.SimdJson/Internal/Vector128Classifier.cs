using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// 128-bit kernel: four vectors per 64-byte block. Uses AdvSimd (NEON) on ARM64 and SSSE3 on x86/x64.
/// Characters are classified with two nibble lookups (the simdjson ARM64 approach), which works with any
/// 16-entry table lookup semantics.
/// </summary>
internal struct Vector128Classifier : IBlockClassifier<Vector128Classifier>
{
    private Vector128<byte> _error;
    private Vector128<byte> _prevBlock;
    private Vector128<byte> _prevIncomplete;

    public static Vector128Classifier Create(ReadOnlySpan<byte> input) => default;

    public static bool UsesCompressFlatten => false;

    public static bool IsSupported => AdvSimd.Arm64.IsSupported || Ssse3.IsSupported;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Classify(ReadOnlySpan<byte> block, out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control)
    {
        Vector128<byte> v0 = Vector128.Create(block);
        Vector128<byte> v1 = Vector128.Create(block.Slice(16));
        Vector128<byte> v2 = Vector128.Create(block.Slice(32));
        Vector128<byte> v3 = Vector128.Create(block.Slice(48));

        if (AdvSimd.Arm64.IsSupported)
        {
            ClassifyArm(v0, v1, v2, v3, out backslash, out quote, out whitespace, out op, out control);
        }
        else
        {
            ClassifySsse3(v0, v1, v2, v3, out backslash, out quote, out whitespace, out op, out control);
        }

        Vector128<byte> any = (v0 | v1) | (v2 | v3);
        if ((any & Vector128.Create((byte)0x80)) == Vector128<byte>.Zero)
        {
            _error |= _prevIncomplete;
        }
        else
        {
            CheckUtf8(v0, _prevBlock);
            CheckUtf8(v1, v0);
            CheckUtf8(v2, v1);
            CheckUtf8(v3, v2);
            _prevIncomplete = SubtractSaturate(v3, Vector128.Create(
                (byte)0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xF0 - 1, 0xE0 - 1, 0xC0 - 1));
            _prevBlock = v3;
        }
    }

    /// <summary>
    /// The masks with NEON, which has no <c>pmovmskb</c>: packing five comparisons one by one takes most of the time of a block.
    /// Each byte is rather classified once into eight bits, one per class, and the 64 bytes of 8 bits are transposed into 8
    /// masks of 64 bits, all together.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ClassifyArm(Vector128<byte> v0, Vector128<byte> v1, Vector128<byte> v2, Vector128<byte> v3,
        out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control)
    {
        // Byte j of wi is byte 4j + i of the block: the bits of four neighbours meet in one byte below.
        Vector128<byte> even0 = AdvSimd.Arm64.UnzipEven(v0, v1), odd0 = AdvSimd.Arm64.UnzipOdd(v0, v1);
        Vector128<byte> even1 = AdvSimd.Arm64.UnzipEven(v2, v3), odd1 = AdvSimd.Arm64.UnzipOdd(v2, v3);
        Vector128<byte> w0 = AdvSimd.Arm64.UnzipEven(even0, even1), w2 = AdvSimd.Arm64.UnzipOdd(even0, even1);
        Vector128<byte> w1 = AdvSimd.Arm64.UnzipEven(odd0, odd1), w3 = AdvSimd.Arm64.UnzipOdd(odd0, odd1);

        // table1[low nibble] & table2[high nibble]. Bit 0: comma; 1: brackets and braces; 2: space; 3: backslash; 4: colon;
        // 5: below 0x20; 6: tab, line feed, carriage return; 7: quote.
        Vector128<byte> t1 = Vector128.Create((byte)36, 32, 160, 32, 32, 32, 32, 32, 32, 96, 112, 34, 41, 98, 32, 32);
        Vector128<byte> t2 = Vector128.Create((byte)96, 32, 133, 16, 0, 10, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0);
        Vector128<byte> c0 = Classes(w0, t1, t2);
        Vector128<byte> c1 = Classes(w1, t1, t2);
        Vector128<byte> c2 = Classes(w2, t1, t2);
        Vector128<byte> c3 = Classes(w3, t1, t2);

        // The transposition: even and odd classes apart, with the bits of two bytes; then every other pair of these, with
        // the bits of four; then nibbles.
        Vector128<byte> ones = Vector128.Create((byte)0x55);
        Vector128<byte> classes0246Low = Vector128.ConditionalSelect(ones, c0, c1 << 1);
        Vector128<byte> classes1357Low = Vector128.ConditionalSelect(ones, c0 >>> 1, c1);
        Vector128<byte> classes0246High = Vector128.ConditionalSelect(ones, c2, c3 << 1);
        Vector128<byte> classes1357High = Vector128.ConditionalSelect(ones, c2 >>> 1, c3);
        Vector128<byte> twos = Vector128.Create((byte)0x33);
        Vector128<byte> classes04 = Vector128.ConditionalSelect(twos, classes0246Low, classes0246High << 2);
        Vector128<byte> classes26 = Vector128.ConditionalSelect(twos, classes0246Low >>> 2, classes0246High);
        Vector128<byte> classes15 = Vector128.ConditionalSelect(twos, classes1357Low, classes1357High << 2);
        Vector128<byte> classes37 = Vector128.ConditionalSelect(twos, classes1357Low >>> 2, classes1357High);
        Vector128<byte> evenBytes = AdvSimd.Arm64.UnzipEven(classes04, classes26), oddBytes = AdvSimd.Arm64.UnzipOdd(classes04, classes26);
        Vector128<ulong> masks02 = AdvSimd.ShiftLeftAndInsert(evenBytes, oddBytes, 4).AsUInt64();
        Vector128<ulong> masks46 = AdvSimd.ShiftRightAndInsert(oddBytes, evenBytes, 4).AsUInt64();
        evenBytes = AdvSimd.Arm64.UnzipEven(classes15, classes37);
        oddBytes = AdvSimd.Arm64.UnzipOdd(classes15, classes37);
        Vector128<ulong> masks13 = AdvSimd.ShiftLeftAndInsert(evenBytes, oddBytes, 4).AsUInt64();
        Vector128<ulong> masks57 = AdvSimd.ShiftRightAndInsert(oddBytes, evenBytes, 4).AsUInt64();

        Vector128<ulong> commaColonAndWhitespace = masks02 | masks46;
        op = commaColonAndWhitespace.ToScalar() | masks13.ToScalar();
        whitespace = commaColonAndWhitespace.GetElement(1);
        backslash = masks13.GetElement(1);
        control = masks57.ToScalar();
        quote = masks57.GetElement(1);
    }

    /// <summary>The masks with SSSE3: one <c>pmovmskb</c> for each class.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClassifySsse3(Vector128<byte> v0, Vector128<byte> v1, Vector128<byte> v2, Vector128<byte> v3,
        out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control)
    {
        // table1[low nibble] & table2[high nibble]: bits 0-2 = operator, bits 3-4 = whitespace.
        Vector128<byte> t1 = Vector128.Create((byte)16, 0, 0, 0, 0, 0, 0, 0, 0, 8, 12, 1, 2, 9, 0, 0);
        Vector128<byte> t2 = Vector128.Create((byte)8, 0, 18, 4, 0, 1, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0);
        Vector128<byte> c0 = Classes(v0, t1, t2);
        Vector128<byte> c1 = Classes(v1, t1, t2);
        Vector128<byte> c2 = Classes(v2, t1, t2);
        Vector128<byte> c3 = Classes(v3, t1, t2);

        Vector128<byte> opBits = Vector128.Create((byte)0x07);
        Vector128<byte> wsBits = Vector128.Create((byte)0x18);
        Vector128<byte> zero = Vector128<byte>.Zero;
        op = ~ToMask(
            Vector128.Equals(c0 & opBits, zero), Vector128.Equals(c1 & opBits, zero),
            Vector128.Equals(c2 & opBits, zero), Vector128.Equals(c3 & opBits, zero));
        whitespace = ~ToMask(
            Vector128.Equals(c0 & wsBits, zero), Vector128.Equals(c1 & wsBits, zero),
            Vector128.Equals(c2 & wsBits, zero), Vector128.Equals(c3 & wsBits, zero));

        Vector128<byte> bs = Vector128.Create((byte)'\\');
        backslash = ToMask(Vector128.Equals(v0, bs), Vector128.Equals(v1, bs), Vector128.Equals(v2, bs), Vector128.Equals(v3, bs));
        Vector128<byte> dq = Vector128.Create((byte)'"');
        quote = ToMask(Vector128.Equals(v0, dq), Vector128.Equals(v1, dq), Vector128.Equals(v2, dq), Vector128.Equals(v3, dq));
        Vector128<byte> x20 = Vector128.Create((byte)0x20);
        control = ToMask(
            Vector128.LessThan(v0, x20), Vector128.LessThan(v1, x20),
            Vector128.LessThan(v2, x20), Vector128.LessThan(v3, x20));
    }

    public readonly bool HasUtf8Error() => (_error | _prevIncomplete) != Vector128<byte>.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Classes(Vector128<byte> v, Vector128<byte> t1, Vector128<byte> t2)
        => Lookup16(t1, v & Vector128.Create((byte)0x0F)) & Lookup16(t2, Vector128.ShiftRightLogical(v, 4));

    /// <summary>table[index] for indices in [0, 15].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Lookup16(Vector128<byte> table, Vector128<byte> index)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.VectorTableLookup(table, index);
        }
        // The kernel is chosen only where one of the two exists (IsSupported).
        return Ssse3.Shuffle(table, index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> SubtractSaturate(Vector128<byte> left, Vector128<byte> right)
    {
        if (AdvSimd.IsSupported)
        {
            return AdvSimd.SubtractSaturate(left, right);
        }
        return Sse2.SubtractSaturate(left, right);
    }

    // Bytes of the stream shifted by 1, 2 or 3 positions (the previous bytes come from prev).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Prev1(Vector128<byte> input, Vector128<byte> prev)
        => AdvSimd.IsSupported ? AdvSimd.ExtractVector128(prev, input, 15) : Ssse3.AlignRight(input, prev, 15);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Prev2(Vector128<byte> input, Vector128<byte> prev)
        => AdvSimd.IsSupported ? AdvSimd.ExtractVector128(prev, input, 14) : Ssse3.AlignRight(input, prev, 14);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Prev3(Vector128<byte> input, Vector128<byte> prev)
        => AdvSimd.IsSupported ? AdvSimd.ExtractVector128(prev, input, 13) : Ssse3.AlignRight(input, prev, 13);

    /// <summary>Packs the most significant bit of 4 x 16 bytes into a 64-bit mask.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ToMask(Vector128<byte> m0, Vector128<byte> m1, Vector128<byte> m2, Vector128<byte> m3)
    {
        return m0.ExtractMostSignificantBits()
            | ((ulong)m1.ExtractMostSignificantBits() << 16)
            | ((ulong)m2.ExtractMostSignificantBits() << 32)
            | ((ulong)m3.ExtractMostSignificantBits() << 48);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CheckUtf8(Vector128<byte> input, Vector128<byte> prevInput) => _error |= Utf8Errors(input, prevInput);

    /// <summary>
    /// The UTF-8 errors of 16 bytes that follow <paramref name="prevInput"/>, zero without one. A character that the last
    /// bytes begin is checked with the next ones.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<byte> Utf8Errors(Vector128<byte> input, Vector128<byte> prevInput)
    {
        Vector128<byte> prev1 = Prev1(input, prevInput);
        Vector128<byte> prev2 = Prev2(input, prevInput);
        Vector128<byte> prev3 = Prev3(input, prevInput);

        Vector128<byte> byte1High = Lookup16(
            Vector128.Create((byte)2, 2, 2, 2, 2, 2, 2, 2, 128, 128, 128, 128, 33, 1, 21, 73),
            Vector128.ShiftRightLogical(prev1, 4));
        Vector128<byte> byte1Low = Lookup16(
            Vector128.Create((byte)231, 163, 131, 131, 139, 203, 203, 203, 203, 203, 203, 203, 203, 219, 203, 203),
            prev1 & Vector128.Create((byte)0x0F));
        Vector128<byte> byte2High = Lookup16(
            Vector128.Create((byte)1, 1, 1, 1, 1, 1, 1, 1, 230, 174, 186, 186, 1, 1, 1, 1),
            Vector128.ShiftRightLogical(input, 4));
        Vector128<byte> specialCases = byte1High & byte1Low & byte2High;

        Vector128<byte> isThirdByte = SubtractSaturate(prev2, Vector128.Create((byte)(0xE0 - 0x80)));
        Vector128<byte> isFourthByte = SubtractSaturate(prev3, Vector128.Create((byte)(0xF0 - 0x80)));
        Vector128<byte> must23As80 = (isThirdByte | isFourthByte) & Vector128.Create((byte)0x80);
        return must23As80 ^ specialCases;
    }
}
