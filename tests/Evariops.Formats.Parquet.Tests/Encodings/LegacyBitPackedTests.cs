namespace Evariops.Formats.Parquet.Tests;

/// <summary>The deprecated packing of levels, from each byte's most significant bit, against a bit at a time.</summary>
public sealed class LegacyBitPackedTests
{
    [Fact]
    public void EveryWidthReadsFromTheTopBit()
    {
        Random random = new(8);
        for (int width = 0; width <= 8; width++)
        {
            for (int count = 0; count < 70; count++)
            {
                byte[] levels = [.. Enumerable.Range(0, count).Select(_ => (byte)random.Next(1 << width))];
                byte[] packed = Pack(levels, width);
                Assert.Equal(packed.Length, BitPacking.PackedBytes(count, width));
                byte[] read = new byte[count];
                LegacyBitPacked.ReadLevels(packed, width, read);
                Assert.Equal(levels, read);
                if (packed.Length > 0)
                {
                    Assert.Throws<ParquetFormatException>(() => LegacyBitPacked.ReadLevels(packed.AsSpan(1), width, read));
                }
            }
        }

        Assert.Throws<ParquetFormatException>(() => LegacyBitPacked.ReadLevels(new byte[100], 9, new byte[1]));
    }

    [Fact]
    public void LevelsOfOneBitReadAsABitmap()
    {
        Random random = new(1);
        for (int count = 0; count < 100; count++)
        {
            byte[] levels = [.. Enumerable.Range(0, count).Select(_ => (byte)random.Next(2))];

            // The padding of the last byte set: it is no level.
            byte[] packed = Pack(levels, 1);
            if ((count & 7) != 0)
            {
                packed[^1] |= (byte)((1 << (8 - (count & 7))) - 1);
            }

            byte[] bits = new byte[packed.Length];
            Assert.Equal(levels.Count(level => level == 1), LegacyBitPacked.ReadBits(packed, count, bits));
            Assert.Equal(levels, Enumerable.Range(0, count).Select(i => (byte)((bits[i >> 3] >> (i & 7)) & 1)));
            Assert.Equal(0, count % 8 == 0 ? 0 : bits[^1] >> (count & 7));
        }

        Assert.Throws<ParquetFormatException>(() => LegacyBitPacked.ReadBits(new byte[1], 9, new byte[2]));
    }

    private static byte[] Pack(byte[] levels, int width)
    {
        byte[] packed = new byte[((levels.Length * width) + 7) / 8];
        int bit = 0;
        foreach (byte level in levels)
        {
            for (int b = width - 1; b >= 0; b--, bit++)
            {
                packed[bit >> 3] |= (byte)(((level >> b) & 1) << (7 - (bit & 7)));
            }
        }

        return packed;
    }
}
