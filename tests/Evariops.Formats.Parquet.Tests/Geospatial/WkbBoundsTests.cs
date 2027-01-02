using System.Buffers;
using System.Buffers.Binary;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>
/// The boxes and types gathered from ISO WKB: NaN coordinates skipped, both byte orders alike, Z and M apart, a GEOGRAPHY's box
/// given only where no value has an edge, and nothing where a value is not ISO WKB.
/// </summary>
public sealed class WkbBoundsTests
{
    [Fact]
    public void ABoxIsOfEveryVertexAndTheTypesOfTheValues()
    {
        byte[][] values = [Point(30, 10), Point(-170, 60, bigEndian: true), Point(double.NaN, double.NaN), LineString((10, 20), (40, -5))];
        GeospatialStatistics geometry = Gather(geography: false, values)!;
        Assert.Equal([1, 2], geometry.Types!);
        Assert.Equal((true, -170.0, 40.0, -5.0, 60.0), (geometry.HasBox, geometry.XMin, geometry.XMax, geometry.YMin, geometry.YMax));
        Assert.False(geometry.HasZ || geometry.HasM);

        // A geodesic leaves its vertices' box.
        Assert.False(Gather(geography: true, values)!.HasBox);
        Assert.True(Gather(geography: true, values[..3])!.HasBox);
    }

    [Fact]
    public void ALineOfManyPointsIsBoundedAsItsPointsAre()
    {
        Random random = new(3);
        for (int count = 1; count < 40; count++)
        {
            (double X, double Y)[] points = [.. Enumerable.Range(0, count).Select(i => (i % 7 == 3 ? double.NaN : (random.NextDouble() * 360) - 180, (random.NextDouble() * 180) - 90))];
            GeospatialStatistics line = Gather(geography: false, LineString(points))!;
            Assert.Equal((points.Min(p => double.IsNaN(p.X) ? double.PositiveInfinity : p.X), points.Max(p => double.IsNaN(p.X) ? double.NegativeInfinity : p.X)), (line.XMin, line.XMax));
            Assert.Equal((points.Min(p => p.Y), points.Max(p => p.Y)), (line.YMin, line.YMax));
        }
    }

    [Theory]
    [InlineData(1_001u, true, false)]
    [InlineData(2_001u, false, true)]
    [InlineData(3_001u, true, true)]
    public void ZAndMAreBoundedWhereThePointsHaveThem(uint type, bool z, bool m)
    {
        byte[] point = new byte[5 + (8 * (2 + (z ? 1 : 0) + (m ? 1 : 0)))];
        point[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(point.AsSpan(1), type);
        for (int i = 0; 5 + (8 * i) < point.Length; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(point.AsSpan(5 + (8 * i)), i + 1);
        }

        GeospatialStatistics statistics = Gather(geography: false, point)!;
        Assert.Equal([(int)type], statistics.Types!);
        Assert.Equal((z, m), (statistics.HasZ, statistics.HasM));
        Assert.Equal((z ? 3.0 : double.PositiveInfinity, m ? (z ? 4.0 : 3.0) : double.PositiveInfinity), (statistics.ZMin, statistics.MMin));
    }

    /// <summary>The coordinates a box that wraps past the antimeridian leaves out, strictly between its ends, and the statistics beside them as without a gap.</summary>
    [Fact]
    public void CoordinatesInAGapAreCounted()
    {
        WkbBounds bounds = new();
        bounds.Gap(-10, 10);
        bounds.Add(LineString((-10, 1), (-9, 2), (0, 3), (10, 4), (170, 5)));
        bounds.Add(Point(5, -6));
        Assert.Equal(3, bounds.InGap);
        GeospatialStatistics found = bounds.Close(geography: false)!;
        Assert.Equal([1, 2], found.Types!);
        Assert.Equal((-10.0, 170.0, -6.0, 5.0), (found.XMin, found.XMax, found.YMin, found.YMax));
        Assert.Equal((double.PositiveInfinity, double.NegativeInfinity, double.PositiveInfinity, double.NegativeInfinity), (found.ZMin, found.ZMax, found.MMin, found.MMax));
    }

    /// <summary>A box that missed a value would prune its row.</summary>
    [Theory]
    [InlineData(new byte[] { 1, 1, 0, 0, 0x20, 0xE6, 0x10, 0, 0 })]
    [InlineData(new byte[] { 1, 1, 0, 0, 0 })]
    [InlineData(new byte[] { 2, 1, 0, 0, 0 })]
    [InlineData(new byte[] { 1, 8, 0, 0, 0 })]
    [InlineData(new byte[] { 1, 2, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0x0F })]
    [InlineData(new byte[0])]
    public void AValueThatIsNotIsoWkbLeavesNothing(byte[] value)
    {
        Assert.Null(Gather(geography: false, Point(1, 2), value));
        WkbBounds bounds = new();
        bounds.Add(value);

        // The gathering starts over once closed.
        Assert.Null(bounds.Close(geography: false));
        bounds.Add(Point(1, 2));
        Assert.True(bounds.Close(geography: false)!.HasBox);
    }

    /// <summary>Collections nested past the most are not read, however deep a hostile value goes.</summary>
    [Fact]
    public void ACollectionNestedTooDeepIsUnknown()
    {
        Assert.NotNull(Gather(geography: false, Nested(WkbBounds.MaxDepth)));
        Assert.Null(Gather(geography: false, Nested(WkbBounds.MaxDepth + 1)));
        Assert.Null(Gather(geography: false, Nested(100_000)));

        static byte[] Nested(int depth)
        {
            List<byte> bytes = [];
            for (int i = 0; i < depth; i++)
            {
                bytes.AddRange([1, 7, 0, 0, 0, 1, 0, 0, 0]);
            }

            bytes.AddRange(Point(1, 2));
            return [.. bytes];
        }
    }

    [Fact]
    public void StatisticsReadBackAsWritten()
    {
        GeospatialStatistics written = Gather(geography: false, Point(3, 4), LineString((1, 2), (5, 6)))!;
        ArrayBufferWriter<byte> output = new();
        ThriftCompactWriter writer = new(output);
        short saved = writer.BeginStruct();
        written.Write(ref writer, 17);
        writer.EndStruct(saved);
        writer.Flush();

        ThriftCompactReader reader = new(output.WrittenSpan);
        reader.EnterStruct();
        Assert.True(reader.ReadFieldHeader(out ThriftType type, out short id));
        Assert.Equal((ThriftType.Struct, (short)17), (type, id));
        GeospatialStatistics read = GeospatialStatistics.Read(output.WrittenSpan[reader.Position..]);
        Assert.Equal(written.Types!, read.Types!);
        Assert.Equal((written.XMin, written.XMax, written.YMin, written.YMax), (read.XMin, read.XMax, read.YMin, read.YMax));
        Assert.Equal((written.HasBox, written.HasZ, written.HasM), (read.HasBox, read.HasZ, read.HasM));
    }

    private static GeospatialStatistics? Gather(bool geography, params byte[][] values)
    {
        WkbBounds bounds = new();
        foreach (byte[] value in values)
        {
            bounds.Add(value);
        }

        WkbBounds plain = new();
        plain.AddPlain(HandBuiltFile.Binaries(values), values.Length);
        GeospatialStatistics? statistics = bounds.Close(geography);
        GeospatialStatistics? page = plain.Close(geography);
        Assert.Equal((statistics?.HasBox, statistics?.XMin, statistics?.YMax), (page?.HasBox, page?.XMin, page?.YMax));
        return statistics;
    }

    private static byte[] Point(double x, double y, bool bigEndian = false)
    {
        byte[] bytes = new byte[21];
        bytes[0] = bigEndian ? (byte)0 : (byte)1;
        if (bigEndian)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(1), 1);
            BinaryPrimitives.WriteDoubleBigEndian(bytes.AsSpan(5), x);
            BinaryPrimitives.WriteDoubleBigEndian(bytes.AsSpan(13), y);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1), 1);
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(5), x);
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(13), y);
        }

        return bytes;
    }

    private static byte[] LineString(params (double X, double Y)[] points)
    {
        byte[] bytes = new byte[9 + (16 * points.Length)];
        bytes[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(5), (uint)points.Length);
        for (int i = 0; i < points.Length; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(9 + (16 * i)), points[i].X);
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(17 + (16 * i)), points[i].Y);
        }

        return bytes;
    }
}
