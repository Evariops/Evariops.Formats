using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>AVX2 kernel: two 256-bit vectors per 64-byte block.</summary>
internal struct Avx2Classifier : IBlockClassifier<Avx2Classifier>
{
    private Vector256<byte> _error;
    private Vector256<byte> _prevBlock;
    private Vector256<byte> _prevIncomplete;

    public static Avx2Classifier Create(ReadOnlySpan<byte> input) => default;

    public static bool UsesCompressFlatten => false;

    public static bool IsSupported => Avx2.IsSupported;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Classify(ReadOnlySpan<byte> block, out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control)
    {
        Vector256<byte> lo = Vector256.Create(block);
        Vector256<byte> hi = Vector256.Create(block.Slice(32));

        Vector256<byte> wsTable = Vector256.Create(
            (byte)' ', 100, 100, 100, 17, 100, 113, 2, 100, (byte)'\t', (byte)'\n', 112, 100, (byte)'\r', 100, 100,
            (byte)' ', 100, 100, 100, 17, 100, 113, 2, 100, (byte)'\t', (byte)'\n', 112, 100, (byte)'\r', 100, 100);
        Vector256<byte> opTable = Vector256.Create(
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)':', (byte)'{', (byte)',', (byte)'}', 0, 0,
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)':', (byte)'{', (byte)',', (byte)'}', 0, 0);
        Vector256<byte> x20 = Vector256.Create((byte)0x20);
        Vector256<byte> x1F = Vector256.Create((byte)0x1F);
        Vector256<byte> bs = Vector256.Create((byte)'\\');
        Vector256<byte> dq = Vector256.Create((byte)'"');

        whitespace = Combine(
            Vector256.Equals(lo, Avx2.Shuffle(wsTable, lo)),
            Vector256.Equals(hi, Avx2.Shuffle(wsTable, hi)));
        op = Combine(
            Vector256.Equals(lo | x20, Avx2.Shuffle(opTable, lo)),
            Vector256.Equals(hi | x20, Avx2.Shuffle(opTable, hi)));
        backslash = Combine(Vector256.Equals(lo, bs), Vector256.Equals(hi, bs));
        quote = Combine(Vector256.Equals(lo, dq), Vector256.Equals(hi, dq));
        // unsigned v < 0x20  <=>  min(v, 0x1F) == v
        control = Combine(Vector256.Equals(Vector256.Min(lo, x1F), lo), Vector256.Equals(Vector256.Min(hi, x1F), hi));

        if ((lo | hi).ExtractMostSignificantBits() == 0)
        {
            _error |= _prevIncomplete;
        }
        else
        {
            CheckUtf8(lo, _prevBlock);
            CheckUtf8(hi, lo);
            _prevIncomplete = Avx2.SubtractSaturate(hi, Vector256.Create(
                (byte)0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
                0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xF0 - 1, 0xE0 - 1, 0xC0 - 1));
            _prevBlock = hi;
        }
    }

    public readonly bool HasUtf8Error() => (_error | _prevIncomplete) != Vector256<byte>.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Combine(Vector256<byte> lo, Vector256<byte> hi)
        => lo.ExtractMostSignificantBits() | ((ulong)hi.ExtractMostSignificantBits() << 32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CheckUtf8(Vector256<byte> input, Vector256<byte> prevInput)
    {
        Vector256<byte> shifted = Avx2.Permute2x128(prevInput, input, 0x21); // [prev.hi, input.lo]
        Vector256<byte> prev1 = Avx2.AlignRight(input, shifted, 15);
        Vector256<byte> prev2 = Avx2.AlignRight(input, shifted, 14);
        Vector256<byte> prev3 = Avx2.AlignRight(input, shifted, 13);

        Vector256<byte> lowNibble = Vector256.Create((byte)0x0F);
        Vector256<byte> byte1High = Avx2.Shuffle(Vector256.Create(
            (byte)2, 2, 2, 2, 2, 2, 2, 2, 128, 128, 128, 128, 33, 1, 21, 73,
            (byte)2, 2, 2, 2, 2, 2, 2, 2, 128, 128, 128, 128, 33, 1, 21, 73),
            Avx2.ShiftRightLogical(prev1.AsUInt16(), 4).AsByte() & lowNibble);
        Vector256<byte> byte1Low = Avx2.Shuffle(Vector256.Create(
            (byte)231, 163, 131, 131, 139, 203, 203, 203, 203, 203, 203, 203, 203, 219, 203, 203,
            (byte)231, 163, 131, 131, 139, 203, 203, 203, 203, 203, 203, 203, 203, 219, 203, 203),
            prev1 & lowNibble);
        Vector256<byte> byte2High = Avx2.Shuffle(Vector256.Create(
            (byte)1, 1, 1, 1, 1, 1, 1, 1, 230, 174, 186, 186, 1, 1, 1, 1,
            (byte)1, 1, 1, 1, 1, 1, 1, 1, 230, 174, 186, 186, 1, 1, 1, 1),
            Avx2.ShiftRightLogical(input.AsUInt16(), 4).AsByte() & lowNibble);
        Vector256<byte> specialCases = byte1High & byte1Low & byte2High;

        Vector256<byte> isThirdByte = Avx2.SubtractSaturate(prev2, Vector256.Create((byte)(0xE0 - 0x80)));
        Vector256<byte> isFourthByte = Avx2.SubtractSaturate(prev3, Vector256.Create((byte)(0xF0 - 0x80)));
        Vector256<byte> must23As80 = (isThirdByte | isFourthByte) & Vector256.Create((byte)0x80);
        _error |= must23As80 ^ specialCases;
    }
}
