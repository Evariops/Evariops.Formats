using System.Buffers.Binary;
using System.Numerics;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>
/// ALP as the standard makes it normative: its own worked example, the reference file bit for bit against the same values
/// stored PLAIN, pages written here read back with their exceptions, a NaN's payload kept, every malformed page refused, and
/// the powers of ten held to their exactly rounded values.
/// </summary>
public sealed class AlpTests
{
    /// <summary>The standard's worked example: four doubles, a NaN among them, in 31 bytes of vector.</summary>
    [Fact]
    public void DecodesTheStandardsWorkedExample()
    {
        const long Nan = 0x7FF8_0000_0000_0001;
        byte[] page = Example(Nan);
        Assert.Equal(Alp.HeaderBytes + 4 + 31, page.Length);

        double[] decoded = new double[4];
        Alp.Decode(page, decoded, new ulong[Alp.VectorSize(page)]);
        Assert.Equal(1500.0, decoded[0]);
        Assert.Equal(Nan, BitConverter.DoubleToInt64Bits(decoded[1]));
        Assert.Equal(2500.0, decoded[2]);
        Assert.Equal(333.5, decoded[3]);
    }

    [Fact]
    public void RefusesAPageItsLayoutDoesNotHold()
    {
        double[] four = new double[4];
        ulong[] scratch = new ulong[1024];
        Malformed(page => BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(3), 5));
        Malformed(page => page[2] = 2);
        Malformed(page => page[2] = 16);
        Malformed(page => BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(Alp.HeaderBytes), 8));
        Malformed(page => page[Alp.HeaderBytes + 4] = 19);
        Malformed(page => page[Alp.HeaderBytes + 5] = 5);
        Malformed(page => page[Alp.HeaderBytes + 4 + 12] = 65);
        Malformed(page => BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(Alp.HeaderBytes + 4 + 2), 5));
        Malformed(page => BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(Alp.HeaderBytes + 4 + 13 + 8), 4));
        Assert.Throws<ParquetFormatException>(() => Alp.Decode([.. Example(0), 0], four, scratch));
        Assert.Throws<ParquetFormatException>(() => Alp.Decode(Example(0)[..^1], four, scratch));
        Assert.Throws<ParquetFormatException>(() => Alp.Decode(Example(0)[..5], four, scratch));
        Assert.Throws<ParquetFormatException>(() => Alp.Decode(Example(0), new double[3], scratch));

        byte[] mode = Example(0);
        mode[0] = 1;
        Assert.Throws<ParquetUnsupportedException>(() => Alp.Decode(mode, four, scratch));

        void Malformed(Action<byte[]> change)
        {
            byte[] page = Example(0);
            change(page);
            Assert.Throws<ParquetFormatException>(() => Alp.Decode(page, four, scratch));
        }
    }

    /// <summary>
    /// The reference file: every ALP column, at vectors of 32, 1 024 and 4 096 values, the very bits of the same values stored
    /// PLAIN, nulls in the same rows.
    /// </summary>
    [Theory]
    [InlineData("float_plain", "float_alp_1024")]
    [InlineData("float_plain", "float_alp_4096")]
    [InlineData("float_plain", "float_alp_32")]
    [InlineData("double_plain", "double_alp_1024")]
    [InlineData("double_plain", "double_alp_4096")]
    [InlineData("double_plain", "double_alp_32")]
    public void ReadsTheReferenceFileBitForBit(string plain, string alp)
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read("data/alp_extended.zstd.parquet"));
        int column = file.Ordinal(alp);
        Assert.Contains(file.Pages(0, column), page => page.Header.Encoding == ParquetEncoding.Alp);
        ColumnEntries expected = file.Column(file.Ordinal(plain));
        Assert.Equal(9_032, expected.Values.Count);
        Assert.Equal(expected.Values, file.Column(column).Values);
    }

    /// <summary>
    /// Pages written a vector at a time from integers and exceptions, read back to the very bits: whole vectors and a last one
    /// cut short, widths from none to the type's own, a NaN's payload and both infinities among the exceptions.
    /// </summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(1_024, 100)]
    [InlineData(1_025, 1_000_000)]
    [InlineData(5_000, int.MaxValue)]
    public void AWrittenPageReadsBack(int count, int spread)
    {
        Random random = new(count);
        double[] values = new double[count];
        byte[] page = new byte[Alp.MaxSize(count, sizeof(double))];
        int vectors = Alp.WriteHeader(page, count);
        Span<byte> body = page.AsSpan(Alp.HeaderBytes);
        int at = vectors * sizeof(uint);
        double[] specials = [double.NaN, BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_00AB), double.PositiveInfinity, double.NegativeInfinity, -0.0, double.Epsilon];
        for (int v = 0; v < vectors; v++)
        {
            int length = Math.Min(Alp.WrittenVector, count - (v * Alp.WrittenVector));
            long[] encoded = [.. Enumerable.Range(0, length).Select(_ => (long)random.Next(spread) - (spread / 2))];
            List<int> positions = [];
            List<double> exceptions = [];
            for (int i = 0; i < length; i++)
            {
                // Two decimals: the integer, times 10^2, times 10^-4.
                double value = encoded[i] * 100.0 * 0.0001;
                if (i % 97 == 5)
                {
                    value = specials[i % specials.Length];
                    positions.Add(i);
                    exceptions.Add(value);
                }

                values[(v * Alp.WrittenVector) + i] = value;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(body[(v * sizeof(uint))..], (uint)at);
            at += Alp.WriteVector(encoded, encoded.Min(), encoded.Max(), 4, 2, [.. positions], [.. exceptions], body[at..]);
        }

        double[] read = new double[count];
        Alp.Decode(page.AsSpan(0, Alp.HeaderBytes + at), read, new ulong[Alp.VectorSize(page)]);
        Assert.Equal(values.Select(BitConverter.DoubleToInt64Bits), read.Select(BitConverter.DoubleToInt64Bits));
    }

    /// <summary>The same of FLOAT.</summary>
    [Theory]
    [InlineData(7, 3)]
    [InlineData(2_048, 90_000)]
    [InlineData(3_001, int.MaxValue)]
    public void AWrittenPageOfFloatsReadsBack(int count, int spread)
    {
        Random random = new(count);
        float[] values = new float[count];
        byte[] page = new byte[Alp.MaxSize(count, sizeof(float))];
        int vectors = Alp.WriteHeader(page, count);
        Span<byte> body = page.AsSpan(Alp.HeaderBytes);
        int at = vectors * sizeof(uint);
        for (int v = 0; v < vectors; v++)
        {
            int length = Math.Min(Alp.WrittenVector, count - (v * Alp.WrittenVector));
            int[] encoded = [.. Enumerable.Range(0, length).Select(_ => random.Next(spread) - (spread / 2))];
            for (int i = 0; i < length; i++)
            {
                values[(v * Alp.WrittenVector) + i] = (float)encoded[i] * 10f * 0.001f;
            }

            values[v * Alp.WrittenVector] = BitConverter.Int32BitsToSingle(0x7FC0_00AB);
            BinaryPrimitives.WriteUInt32LittleEndian(body[(v * sizeof(uint))..], (uint)at);
            at += Alp.WriteVector(encoded, encoded.Min(), encoded.Max(), 3, 1, [0], [values[v * Alp.WrittenVector]], body[at..]);
        }

        float[] read = new float[count];
        Alp.Decode(page.AsSpan(0, Alp.HeaderBytes + at), read, new uint[Alp.VectorSize(page)]);
        Assert.Equal(values.Select(BitConverter.SingleToInt32Bits), read.Select(BitConverter.SingleToInt32Bits));
    }

    /// <summary>
    /// Every power of ten and its reciprocal ALP multiplies by is the value IEEE 754's conversion of
    /// the decimal literal gives, correctly rounded: held to the exact rationals, never trusted to a
    /// compiler's parsing of a literal.
    /// </summary>
    [Fact]
    public void ThePowersOfTenAreCorrectlyRounded()
    {
        for (int k = 0; k < AlpTables.F10Double.Length; k++)
        {
            Assert.True(Rounds(AlpTables.F10Double[k], BigInteger.Pow(10, k), BigInteger.One), $"1e{k} as a double");
            Assert.True(Rounds(AlpTables.If10Double[k], BigInteger.One, BigInteger.Pow(10, k)), $"1e-{k} as a double");
        }

        for (int k = 0; k < AlpTables.F10Single.Length; k++)
        {
            Assert.True(Rounds(AlpTables.F10Single[k], BigInteger.Pow(10, k), BigInteger.One), $"1e{k} as a float");
            Assert.True(Rounds(AlpTables.If10Single[k], BigInteger.One, BigInteger.Pow(10, k)), $"1e-{k} as a float");
        }

        // The ranges the standard gives readers are within the tables.
        Assert.True(AlpTables.F10Single.Length > 10 && AlpTables.If10Single.Length > 10);
        Assert.True(AlpTables.F10Double.Length > 18 && AlpTables.If10Double.Length > 18);
    }

    /// <summary>Whether <paramref name="value"/> is the double nearest <paramref name="numerator"/> / <paramref name="denominator"/>, ties to even.</summary>
    private static bool Rounds(double value, BigInteger numerator, BigInteger denominator) =>
        Within(Exact(value), Exact(Math.BitDecrement(value)), Exact(Math.BitIncrement(value)), numerator, denominator, (BitConverter.DoubleToInt64Bits(value) & 1) == 0);

    /// <summary>Whether <paramref name="value"/> is the float nearest <paramref name="numerator"/> / <paramref name="denominator"/>, ties to even.</summary>
    private static bool Rounds(float value, BigInteger numerator, BigInteger denominator) =>
        Within(Exact(value), Exact(MathF.BitDecrement(value)), Exact(MathF.BitIncrement(value)), numerator, denominator, (BitConverter.SingleToInt32Bits(value) & 1) == 0);

    /// <summary>
    /// Whether the exact <paramref name="numerator"/> / <paramref name="denominator"/> rounds to
    /// <paramref name="value"/>: it lies between the midpoints of the value and its neighbours, and on
    /// one of them only when the value is the even of the two, as 10^23, whose 5^23 takes 54 bits, lies.
    /// </summary>
    private static bool Within(
        (BigInteger N, BigInteger D) value, (BigInteger N, BigInteger D) below, (BigInteger N, BigInteger D) above, BigInteger numerator, BigInteger denominator, bool even)
    {
        (BigInteger N, BigInteger D) low = Midpoint(below, value);
        (BigInteger N, BigInteger D) high = Midpoint(value, above);
        int fromLow = BigInteger.Compare(low.N * denominator, numerator * low.D);
        int toHigh = BigInteger.Compare(numerator * high.D, high.N * denominator);
        return (fromLow < 0 || (fromLow == 0 && even)) && (toHigh < 0 || (toHigh == 0 && even));

        static (BigInteger N, BigInteger D) Midpoint((BigInteger N, BigInteger D) a, (BigInteger N, BigInteger D) b) =>
            ((a.N * b.D) + (b.N * a.D), 2 * a.D * b.D);
    }

    /// <summary>A positive finite double as an exact fraction.</summary>
    private static (BigInteger N, BigInteger D) Exact(double value)
    {
        long bits = BitConverter.DoubleToInt64Bits(value);
        int exponent = (int)((bits >> 52) & 0x7FF);
        long mantissa = bits & 0xF_FFFF_FFFF_FFFF;
        if (exponent == 0)
        {
            exponent = 1;
        }
        else
        {
            mantissa |= 1L << 52;
        }

        exponent -= 1075;
        return exponent >= 0 ? (new BigInteger(mantissa) << exponent, BigInteger.One) : (new BigInteger(mantissa), BigInteger.One << -exponent);
    }

    /// <summary>A positive finite float as an exact fraction: a float converts to a double exactly.</summary>
    private static (BigInteger N, BigInteger D) Exact(float value) => Exact((double)value);

    /// <summary>The standard's worked example, its NaN of <paramref name="nan"/>'s bits: a page of four doubles in one vector of 1 024.</summary>
    private static byte[] Example(long nan)
    {
        List<byte> page = [0, 0, 10];
        page.AddRange(BitConverter.GetBytes(4));
        page.AddRange(BitConverter.GetBytes(4u));

        // AlpInfo: exponent 4, factor 3, one exception; ForInfo: 3335, 15 bits.
        page.AddRange([4, 3, 1, 0]);
        page.AddRange(BitConverter.GetBytes(3335L));
        page.Add(15);
        byte[] packed = new byte[8];
        BitPacking.Pack64([11665, 11665, 21665, 0], 15, packed);
        page.AddRange(packed);
        page.AddRange(BitConverter.GetBytes((ushort)1));
        page.AddRange(BitConverter.GetBytes(nan));
        return [.. page];
    }
}
