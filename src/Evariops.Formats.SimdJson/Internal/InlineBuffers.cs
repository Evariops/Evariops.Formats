using System.Runtime.CompilerServices;

namespace Evariops.Formats.SimdJson.Internal;

// Buffers for what .NET only takes or gives as a span. Not a stackalloc: a method that has one copies its span parameters
// in memory first, in two halves, and the CPU waits for both to read the copy whole. It was 43% of the time of a Guid.

[InlineArray(16)]
internal struct SixteenBytes
{
    private byte _first;
}

[InlineArray(64)]
internal struct SixtyFourBytes
{
    private byte _first;
}

[InlineArray(4)]
internal struct FourInts
{
    private int _first;
}
