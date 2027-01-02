using System;

namespace Evariops.Formats.Parquet.Thrift;

/// <summary>A range of a structure's bytes: where a struct, a binary or a list lies in it, left there until it is asked for.</summary>
public readonly record struct ByteRange(int Start, int Length)
{
    /// <summary>The range of an absent field.</summary>
    public static readonly ByteRange None = new(-1, 0);

    /// <summary>Whether there is a field here at all.</summary>
    public bool IsPresent => Start >= 0;

    /// <summary>The bytes of the range in <paramref name="bytes"/>, those the range was read from; none when the field is absent.</summary>
    public ReadOnlySpan<byte> Of(ReadOnlySpan<byte> bytes) => IsPresent ? bytes.Slice(Start, Length) : default;
}
