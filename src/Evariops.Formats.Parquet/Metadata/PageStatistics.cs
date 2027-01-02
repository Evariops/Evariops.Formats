using System;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>
/// A page's statistics, as the page index holds them: its bounds empty when it holds no value, both in the chunk's one
/// array of its pages' bounds, its least from <paramref name="MinAt"/> then its greatest, rather than two arrays a page
/// kept until the page index is written.
/// </summary>
public readonly record struct PageStatistics(bool NullPage, long Nulls, byte[] Bounds, int MinAt, int MinLength, int MaxLength)
{
    /// <summary>The page's least value, as the page index holds it.</summary>
    public ReadOnlySpan<byte> Min => Bounds.AsSpan(MinAt, MinLength);

    /// <summary>The page's greatest value, as the page index holds it.</summary>
    public ReadOnlySpan<byte> Max => Bounds.AsSpan(MinAt + MinLength, MaxLength);
}
