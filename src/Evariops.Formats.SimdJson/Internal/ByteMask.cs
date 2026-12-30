using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// Where the bytes of a 128-bit comparison are set, in a general-purpose register: one bit per byte on x86, four on ARM64.
/// </summary>
/// <remarks>
/// NEON has no <c>pmovmskb</c>: the JIT makes <c>ExtractMostSignificantBits</c> of nine instructions, while a narrowing
/// shift (<c>SHRN</c>) gives four bits per byte in one. Tests such as <c>(a - 1) &amp; b</c> read the same either way; only
/// positions differ, by <see cref="PerByte"/>.
/// </remarks>
internal static class ByteMask
{
    /// <summary>Whether the CPU has SSSE3 or NEON: <see cref="Vector128.ShuffleNative(Vector128{byte}, Vector128{byte})"/> is then one instruction.</summary>
    public static bool HasShuffle => Ssse3.IsSupported || AdvSimd.Arm64.IsSupported;

    /// <summary>The bits of a mask for each byte.</summary>
    public static int PerByte => AdvSimd.IsSupported ? 4 : 1;

    /// <summary>The mask of <paramref name="compared"/>, whose bytes are 0 or 0xFF.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Of(Vector128<byte> compared)
        => AdvSimd.IsSupported
            ? AdvSimd.ShiftRightLogicalNarrowingLower(compared.AsUInt16(), 4).AsUInt64().ToScalar()
            : compared.ExtractMostSignificantBits();

    /// <summary>The first byte set in <paramref name="mask"/>; when none is, 16 on ARM64 and 64 elsewhere.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int First(ulong mask) => BitOperations.TrailingZeroCount(mask) >> (AdvSimd.IsSupported ? 2 : 0);

    /// <summary>The last byte set in <paramref name="mask"/>, which is not empty.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Last(ulong mask) => (63 - BitOperations.LeadingZeroCount(mask)) >> (AdvSimd.IsSupported ? 2 : 0);

    /// <summary>The mask of the first <paramref name="count"/> bytes, from 1 to 16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong FirstBytes(int count) => ulong.MaxValue >> (64 - (count * PerByte));
}
