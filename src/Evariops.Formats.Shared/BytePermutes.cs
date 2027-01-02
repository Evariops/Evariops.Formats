using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.Shared;

/// <summary>
/// Whether to permute the bytes of a 512-bit vector: the processor has the instructions (AVX-512 VBMI), and the runtime takes
/// vectors of that width, which it does not where they slow the processor's clock, nor where its user asked for narrower ones.
/// A kernel that tests the instructions alone uses them there too.
/// </summary>
internal static class BytePermutes
{
    /// <summary>Whether both hold. The JIT settles it, so that a kernel keeps one path.</summary>
    internal static bool IsSupported => Vector512.IsHardwareAccelerated && Avx512Vbmi.IsSupported;
}
