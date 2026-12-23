using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// The library's one use of MemoryMarshal: vectors neither load from a span of char nor store to one. The span keeps its
/// length and its bounds checks, and any 2 bytes make a valid ushort, or a valid char.
/// </summary>
internal static class CodeUnits
{
#pragma warning disable RS0030
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<ushort> Of(ReadOnlySpan<char> text) => MemoryMarshal.Cast<char, ushort>(text);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Span<ushort> Of(Span<char> text) => MemoryMarshal.Cast<char, ushort>(text);
#pragma warning restore RS0030
}
