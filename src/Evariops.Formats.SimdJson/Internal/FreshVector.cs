using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>Vectors made from two general-purpose registers. From one, <c>CreateScalar</c> does it.</summary>
/// <remarks>
/// On ARM64, the JIT makes <c>Vector128.Create(a, b)</c>, <c>Vector64.Create(a, b)</c> and <c>CreateScalarUnsafe(a)</c> of <c>INS</c> alone,
/// which keeps the other lanes of the register, and so waits for whatever was last computed there. In a loop, that is often the
/// result of the turn before: the turns then run one after the other, where the CPU would run several at once. An array of doubles was
/// written 10 to 15 % slower for that (Apple M4 Pro). <c>CreateScalar</c> clears the register first, which costs next to nothing.
/// </remarks>
internal static class FreshVector
{
    /// <summary>Two words.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> Create(ulong first, ulong second)
        => AdvSimd.IsSupported ? Vector128.CreateScalar(first).WithElement(1, second) : Vector128.Create(first, second);

    /// <summary>Two halves of a word. Put together in a general-purpose register first, they would take longer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector64<uint> Create(uint first, uint second)
        => AdvSimd.IsSupported ? Vector64.CreateScalar(first).WithElement(1, second) : Vector64.Create(first, second);
}
