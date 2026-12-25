using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>UTF-16 text in vectors.</summary>
internal static class CodeUnits
{
    // The library's one use of MemoryMarshal: vectors neither load from a span of char nor store to one. The span keeps its
    // length and its bounds checks, and any 2 bytes make a valid ushort, or a valid char.
#pragma warning disable RS0030
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<ushort> Of(ReadOnlySpan<char> text) => MemoryMarshal.Cast<char, ushort>(text);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Span<ushort> Of(Span<char> text) => MemoryMarshal.Cast<char, ushort>(text);
#pragma warning restore RS0030

    // ASCII as bytes. Saturation changes nothing below 0x80, and lets one instruction narrow two vectors, where Narrow has to
    // drop the high bytes first.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> ToBytes(Vector128<ushort> first, Vector128<ushort> second)
        => Vector128.NarrowWithSaturation(first.AsInt16(), second.AsInt16()).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> ToBytes(Vector256<ushort> ascii) => ToBytes(ascii.GetLower(), ascii.GetUpper());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> ToBytes(Vector512<ushort> ascii)
        => Avx512BW.IsSupported ? Avx512BW.ConvertToVector256Byte(ascii) : Vector512.Narrow(ascii, ascii).GetLower();
}
