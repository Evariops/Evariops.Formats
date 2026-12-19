using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>AVX-512 (F + BW) kernel: one 512-bit vector per 64-byte block.</summary>
internal struct Avx512Classifier : IBlockClassifier<Avx512Classifier>
{
    private Vector512<byte> _error;
    private Vector512<byte> _prevBlock;
    private Vector512<byte> _prevIncomplete;

    public static Avx512Classifier Create(ReadOnlySpan<byte> input) => default;

    // VBMI2 for the compression, VBMI for the mask (vpmultishiftqb) and the structural characters (vpermb).
    public static bool UsesCompressFlatten => Avx512Vbmi2.IsSupported && Avx512Vbmi.IsSupported;

    public static bool IsSupported =>
        Avx512F.IsSupported && Avx512BW.IsSupported && Vector512.IsHardwareAccelerated;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Classify(ReadOnlySpan<byte> block, out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control)
    {
        Vector512<byte> input = Vector512.Create(block);

        // Whitespace: pshufb on the low nibble, then compare with the input (bytes >= 0x80 give 0 and never match).
        Vector512<byte> wsTable = Vector512.Create(
            (byte)' ', 100, 100, 100, 17, 100, 113, 2, 100, (byte)'\t', (byte)'\n', 112, 100, (byte)'\r', 100, 100,
            (byte)' ', 100, 100, 100, 17, 100, 113, 2, 100, (byte)'\t', (byte)'\n', 112, 100, (byte)'\r', 100, 100,
            (byte)' ', 100, 100, 100, 17, 100, 113, 2, 100, (byte)'\t', (byte)'\n', 112, 100, (byte)'\r', 100, 100,
            (byte)' ', 100, 100, 100, 17, 100, 113, 2, 100, (byte)'\t', (byte)'\n', 112, 100, (byte)'\r', 100, 100);

        // Operators ,:[]{} : with | 0x20, [ and ] become { and }, and each operator has a distinct low nibble.
        Vector512<byte> opTable = Vector512.Create(
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)':', (byte)'{', (byte)',', (byte)'}', 0, 0,
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)':', (byte)'{', (byte)',', (byte)'}', 0, 0,
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)':', (byte)'{', (byte)',', (byte)'}', 0, 0,
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)':', (byte)'{', (byte)',', (byte)'}', 0, 0);

        whitespace = Vector512.Equals(input, Avx512BW.Shuffle(wsTable, input)).ExtractMostSignificantBits();
        op = Vector512.Equals(input | Vector512.Create((byte)0x20), Avx512BW.Shuffle(opTable, input)).ExtractMostSignificantBits();
        backslash = Vector512.Equals(input, Vector512.Create((byte)'\\')).ExtractMostSignificantBits();
        quote = Vector512.Equals(input, Vector512.Create((byte)'"')).ExtractMostSignificantBits();
        control = Vector512.LessThan(input, Vector512.Create((byte)0x20)).ExtractMostSignificantBits();

        if (input.ExtractMostSignificantBits() == 0)
        {
            // ASCII block: only an incomplete sequence at the end of the previous block can be an error.
            _error |= _prevIncomplete;
        }
        else
        {
            CheckUtf8(input, _prevBlock);
            _prevIncomplete = Avx512BW.SubtractSaturate(input, Vector512.Create(
                (byte)0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
                0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
                0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
                0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xF0 - 1, 0xE0 - 1, 0xC0 - 1));
            _prevBlock = input;
        }
    }

    public readonly bool HasUtf8Error() => (_error | _prevIncomplete) != Vector512<byte>.Zero;

    /// <summary>Keiser-Lemire UTF-8 validation ("lookup4" algorithm used by simdjson).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CheckUtf8(Vector512<byte> input, Vector512<byte> prevInput)
    {
        // shifted = previous 16 bytes of the stream for every 128-bit lane: [prev.lane3, input.lane0, input.lane1, input.lane2]
        Vector512<byte> shifted = Avx512F.PermuteVar8x64x2(
            prevInput.AsUInt64(), Vector512.Create(6UL, 7, 8, 9, 10, 11, 12, 13), input.AsUInt64()).AsByte();
        Vector512<byte> prev1 = Avx512BW.AlignRight(input, shifted, 15);
        Vector512<byte> prev2 = Avx512BW.AlignRight(input, shifted, 14);
        Vector512<byte> prev3 = Avx512BW.AlignRight(input, shifted, 13);

        Vector512<byte> lowNibble = Vector512.Create((byte)0x0F);
        Vector512<byte> byte1High = Avx512BW.Shuffle(Vector512.Create(
            (byte)2, 2, 2, 2, 2, 2, 2, 2, 128, 128, 128, 128, 33, 1, 21, 73,
            (byte)2, 2, 2, 2, 2, 2, 2, 2, 128, 128, 128, 128, 33, 1, 21, 73,
            (byte)2, 2, 2, 2, 2, 2, 2, 2, 128, 128, 128, 128, 33, 1, 21, 73,
            (byte)2, 2, 2, 2, 2, 2, 2, 2, 128, 128, 128, 128, 33, 1, 21, 73),
            Avx512BW.ShiftRightLogical(prev1.AsUInt16(), 4).AsByte() & lowNibble);
        Vector512<byte> byte1Low = Avx512BW.Shuffle(Vector512.Create(
            (byte)231, 163, 131, 131, 139, 203, 203, 203, 203, 203, 203, 203, 203, 219, 203, 203,
            (byte)231, 163, 131, 131, 139, 203, 203, 203, 203, 203, 203, 203, 203, 219, 203, 203,
            (byte)231, 163, 131, 131, 139, 203, 203, 203, 203, 203, 203, 203, 203, 219, 203, 203,
            (byte)231, 163, 131, 131, 139, 203, 203, 203, 203, 203, 203, 203, 203, 219, 203, 203),
            prev1 & lowNibble);
        Vector512<byte> byte2High = Avx512BW.Shuffle(Vector512.Create(
            (byte)1, 1, 1, 1, 1, 1, 1, 1, 230, 174, 186, 186, 1, 1, 1, 1,
            (byte)1, 1, 1, 1, 1, 1, 1, 1, 230, 174, 186, 186, 1, 1, 1, 1,
            (byte)1, 1, 1, 1, 1, 1, 1, 1, 230, 174, 186, 186, 1, 1, 1, 1,
            (byte)1, 1, 1, 1, 1, 1, 1, 1, 230, 174, 186, 186, 1, 1, 1, 1),
            Avx512BW.ShiftRightLogical(input.AsUInt16(), 4).AsByte() & lowNibble);
        Vector512<byte> specialCases = byte1High & byte1Low & byte2High;

        // Bytes that must be the 2nd/3rd continuation of a 3- or 4-byte sequence.
        Vector512<byte> isThirdByte = Avx512BW.SubtractSaturate(prev2, Vector512.Create((byte)(0xE0 - 0x80)));
        Vector512<byte> isFourthByte = Avx512BW.SubtractSaturate(prev3, Vector512.Create((byte)(0xF0 - 0x80)));
        Vector512<byte> must23As80 = (isThirdByte | isFourthByte) & Vector512.Create((byte)0x80);
        _error |= must23As80 ^ specialCases;
    }
}
