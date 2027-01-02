namespace Evariops.Formats.Parquet.Tests;

/// <summary>Varints: every other integer of the format is read through them, and their malformed forms are what a hostile file tries first.</summary>
public sealed class VarintTests
{
    private readonly struct Errors : IVarintErrors
    {
        public static ulong Truncated(int position) => throw new EndOfStreamException($"{position}");

        public static ulong Malformed(int position, byte value) => throw new InvalidDataException($"{position}: {value:X2}");
    }

    public static TheoryData<ulong, int> Boundaries
    {
        get
        {
            TheoryData<ulong, int> data = new() { { 0, 1 }, { ulong.MaxValue, 10 } };
            for (int length = 1; length < 10; length++)
            {
                data.Add((1UL << (7 * length)) - 1, length);
                data.Add(1UL << (7 * length), length + 1);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Boundaries))]
    public void RoundTripsAtEveryWidthBoundary(ulong value, int length)
    {
        byte[] bytes = new byte[length];
        Assert.Equal(length, Varint.Size(value));
        Assert.Equal(length, Varint.Write(bytes, value));
        int position = 0;
        Assert.Equal(value, Varint.Read64<Errors>(bytes, ref position));
        Assert.Equal(length, position);
        for (int cut = 0; cut < length; cut++)
        {
            Assert.Throws<EndOfStreamException>(() => Read64(bytes[..cut]));
        }

        if (length > 1)
        {
            Assert.Throws<ArgumentException>(() => Varint.Write(new byte[length - 1], value));
        }
    }

    /// <summary>A tenth byte holds one bit: another value bit, or a continuation, is no 64-bit value.</summary>
    [Theory]
    [InlineData(0x02)]
    [InlineData(0x7F)]
    [InlineData(0x80)]
    [InlineData(0x81)]
    public void ATenthByteOfMoreThanItsBitIsMalformed(byte last) =>
        Assert.Throws<InvalidDataException>(() => Read64([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, last]));

    [Fact]
    public void AValuePast32BitsIsNoUInt32()
    {
        int position = 0;
        Assert.Equal(uint.MaxValue, Varint.Read32<Errors>([0xFF, 0xFF, 0xFF, 0xFF, 0x0F], ref position));
        Assert.Throws<InvalidDataException>(() =>
        {
            int at = 0;
            Varint.Read32<Errors>([0x80, 0x80, 0x80, 0x80, 0x10], ref at);
        });
    }

    [Theory]
    [InlineData(0L, 0UL)]
    [InlineData(-1L, 1UL)]
    [InlineData(1L, 2UL)]
    [InlineData(long.MaxValue, ulong.MaxValue - 1)]
    [InlineData(long.MinValue, ulong.MaxValue)]
    public void ZigZagInterleavesTheSigns(long value, ulong encoded)
    {
        Assert.Equal(encoded, Varint.ZigZagEncode64(value));
        Assert.Equal(value, Varint.ZigZagDecode64(encoded));
        int narrow = unchecked((int)value);
        Assert.Equal(narrow, Varint.ZigZagDecode32(Varint.ZigZagEncode32(narrow)));
    }

    private static ulong Read64(byte[] bytes)
    {
        int position = 0;
        return Varint.Read64<Errors>(bytes, ref position);
    }
}
