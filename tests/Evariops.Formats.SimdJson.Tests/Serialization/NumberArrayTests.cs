using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>Arrays of numbers, which are written several at a time: the text is the one of System.Text.Json.</summary>
public partial class NumberArrayTests
{
    [SimdJsonSerializable]
    public sealed partial class Arrays
    {
        public double[]? Doubles { get; set; }
        public List<double>? DoubleList { get; set; }
        public IReadOnlyList<double>? DoubleInterface { get; set; }
        public IEnumerable<double>? DoubleSequence { get; set; }
        public float[]? Floats { get; set; }
        public List<float>? FloatList { get; set; }
        public long[]? Longs { get; set; }
        public List<long>? LongList { get; set; }
        public ulong[]? ULongs { get; set; }
        public int[]? Ints { get; set; }
        public decimal[]? Decimals { get; set; }
        public double[]?[]? Points { get; set; }
        public List<double[]?>? PointList { get; set; }
        public List<List<double>?>? PointLists { get; set; }
        public IReadOnlyList<double[]>? PointInterface { get; set; }
        public double[][][]? Polygons { get; set; }
    }

    [Fact]
    public void Arrays_of_every_length()
    {
        var random = new Random(2030);
        for (int length = 0; length <= 150; length++)
        {
            for (int usual = 0; usual < 6; usual++)
            {
                double[] doubles = [.. Enumerable.Range(0, length).Select(_ => Double(random, usual))];
                float[] floats = [.. doubles.Select(d => float.IsFinite((float)d) ? (float)d : 0)];
                long[] longs = [.. Enumerable.Range(0, length).Select(_ => Long(random, usual))];
                Check(new Arrays
                {
                    Doubles = doubles,
                    DoubleList = [.. doubles],
                    DoubleInterface = usual % 2 == 0 ? doubles : new List<double>(doubles),
                    DoubleSequence = usual % 2 == 0 ? new Queue<double>(doubles) : doubles,
                    Floats = floats,
                    FloatList = [.. floats],
                    Longs = longs,
                    LongList = [.. longs],
                    ULongs = [.. longs.Select(l => (ulong)l)],
                    Ints = [.. longs.Select(l => (int)l)],
                    Decimals = [.. longs.Select(l => (decimal)l / 100)],
                });
            }
        }
    }

    [Fact]
    public void Integers_of_every_number_of_digits()
    {
        var edges = new List<long> { 0, long.MinValue, long.MaxValue, int.MinValue, int.MaxValue, uint.MaxValue };
        for (long power = 1; power > 0 && power <= 1_000_000_000_000_000_000; power *= 10)
        {
            edges.AddRange([power - 1, power, power + 1, 1 - power, -power, -power - 1, 5 * power, power + (power / 2)]);
            if (power == 1_000_000_000_000_000_000)
            {
                break;
            }
        }
        var random = new Random(2031);
        for (int i = 0; i < 2000; i++)
        {
            // Among eight, all the numbers have 16 digits at most, or not.
            long limit = i % 3 == 0 ? long.MaxValue : 9_999_999_999_999_999;
            long[] some = [.. Enumerable.Range(0, 8 + (i % 9)).Select(_ => edges[random.Next(edges.Count)]).Select(l => l == long.MinValue || Math.Abs(l) > limit ? l % 1000 : l)];
            if (i % 3 == 0)
            {
                some[random.Next(some.Length)] = edges[random.Next(edges.Count)];
            }
            Check(new Arrays { Longs = some, ULongs = [.. some.Select(l => (ulong)l)] });
        }
    }

    [Fact]
    public void Integers_alone_of_every_number_of_digits()
    {
        // As a value and in a document, on an output with room to spare and on one without.
        var random = new Random(2035);
        for (int digits = 1; digits <= 20; digits++)
        {
            UInt128 power = UInt128.Parse("1" + new string('0', digits - 1), CultureInfo.InvariantCulture);
            UInt128[] values = [power, power + 1, (power * 10) - 1, .. Enumerable.Range(0, 100).Select(_ => power + ((UInt128)random.NextInt64(long.MaxValue) * (uint)random.Next() % (power * 9)))];
            foreach (ulong value in values.Where(v => v <= ulong.MaxValue).Select(v => (ulong)v))
            {
                Same(value.ToString(CultureInfo.InvariantCulture), (ref SimdJsonWriter writer) => writer.WriteNumber(value));
                foreach (long signed in value <= long.MaxValue ? [(long)value, -(long)value] : (ReadOnlySpan<long>)[long.MinValue])
                {
                    Same(signed.ToString(CultureInfo.InvariantCulture), (ref SimdJsonWriter writer) => writer.WriteNumber(signed));
                }
            }
        }

        static void Same(string expected, Write write)
        {
            foreach (IBufferWriter<byte> output in (IBufferWriter<byte>[])[new ArrayBufferWriter<byte>(64), new ExactBufferWriter()])
            {
                var writer = new SimdJsonWriter(output);
                write(ref writer);
                writer.Flush();
                ReadOnlySpan<byte> written = output is ArrayBufferWriter<byte> array ? array.WrittenSpan : ((ExactBufferWriter)output).Written;
                Assert.Equal(expected, Encoding.UTF8.GetString(written));
            }
            Assert.Equal($"[{expected}]", new SimdJsonParser().Parse(Encoding.UTF8.GetBytes($"[{expected}]")).ToJsonString());
        }
    }

    private delegate void Write(ref SimdJsonWriter writer);

    [Fact]
    public void Arrays_of_pairs_and_of_other_lengths()
    {
        var random = new Random(2032);
        for (int length = 0; length <= 40; length++)
        {
            for (int usual = 0; usual < 12; usual++)
            {
                // Pairs only, then one array of another length in 20, then in 3.
                int others = (usual % 3) switch { 0 => int.MaxValue, 1 => 20, _ => 3 };
                double[]?[] points = [.. Enumerable.Range(0, length).Select(_ => random.Next(others) != 0 ? 2 : random.Next(-1, 12))
                    .Select(count => count < 0 ? null : Enumerable.Range(0, count).Select(_ => Double(random, usual % 6)).ToArray())];
                Check(new Arrays
                {
                    Points = points,
                    PointList = [.. points],
                    PointLists = [.. points.Select(p => p?.ToList())],
                    PointInterface = [.. points.OfType<double[]>()],
                    Polygons = [[.. points.OfType<double[]>()], [], [.. points.OfType<double[]>().Reverse()]],
                });
            }
        }
        Check(new Arrays());
    }

    [Fact]
    public void Outputs_without_more_room_than_asked()
    {
        // The room of each number is asked as they come: what was written before stays.
        var random = new Random(2033);
        for (int length = 0; length <= 60; length++)
        {
            double[] doubles = [.. Enumerable.Range(0, length).Select(_ => Double(random, length % 6))];
            long[] longs = [.. Enumerable.Range(0, length).Select(_ => Long(random, length % 6))];
            double[][] points = [.. doubles.Chunk(2)];
            string expected = JsonSerializer.Serialize(doubles) + JsonSerializer.Serialize(longs) + JsonSerializer.Serialize(points);
            var output = new ExactBufferWriter();
            var writer = new SimdJsonWriter(output);
            writer.WriteNumbers<double>(doubles);
            writer.WriteNumbers(longs.ToList());
            writer.WriteNumberArrays(points);
            writer.Flush();
            Assert.Equal(expected, Encoding.UTF8.GetString(output.Written));
        }
    }

    [Fact]
    public void Every_type_of_number()
    {
        for (int length = 0; length < 20; length++)
        {
            CheckType<byte>(length);
            CheckType<sbyte>(length);
            CheckType<short>(length);
            CheckType<ushort>(length);
            CheckType<int>(length);
            CheckType<uint>(length);
            CheckType<long>(length);
            CheckType<ulong>(length);
            CheckType<float>(length);
            CheckType<double>(length);
            CheckType<decimal>(length);
        }
        Assert.Throws<NotSupportedException>(() => new SimdJsonWriter(new ArrayBufferWriter<byte>()).WriteNumbers<Half>(new Half[9]));
        Assert.Throws<NotSupportedException>(() => new SimdJsonWriter(new ArrayBufferWriter<byte>()).WriteNumbers(new List<Int128> { 1 }));
        Assert.Throws<ArgumentNullException>(() => new SimdJsonWriter(new ArrayBufferWriter<byte>()).WriteNumbers((List<int>)null!));
        Assert.Throws<ArgumentNullException>(() => new SimdJsonWriter(new ArrayBufferWriter<byte>()).WriteNumberArrays((double[][])null!));

        static void CheckType<T>(int length)
            where T : unmanaged, INumber<T>, IMinMaxValue<T>
        {
            T[] numbers = [.. Enumerable.Range(0, length).Select(i => i switch { 1 => T.MaxValue, 2 => T.MinValue, _ => T.CreateTruncating(i * 7) })];
            string expected = "[" + string.Join(",", numbers.Select(n => n.ToString(null, CultureInfo.InvariantCulture))) + "]";
            var output = new ArrayBufferWriter<byte>();
            var writer = new SimdJsonWriter(output);
            writer.WriteNumbers<T>(numbers);
            writer.WriteNumbers(numbers.ToList());
            writer.Flush();
            Assert.Equal(expected + expected, Encoding.UTF8.GetString(output.WrittenSpan));
        }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Numbers_that_are_not_finite(double notFinite)
    {
        for (int length = 1; length <= 18; length++)
        {
            for (int position = 0; position < length; position++)
            {
                double[] doubles = [.. Enumerable.Range(0, length).Select(i => i == position ? notFinite : i / 8.0)];
                float[] floats = [.. doubles.Select(d => (float)d)];
                Assert.Throws<ArgumentException>(() => SimdJsonSerializer.SerializeToUtf8Bytes(new Arrays { Doubles = doubles }));
                Assert.Throws<ArgumentException>(() => SimdJsonSerializer.SerializeToUtf8Bytes(new Arrays { DoubleList = [.. doubles] }));
                Assert.Throws<ArgumentException>(() => SimdJsonSerializer.SerializeToUtf8Bytes(new Arrays { Floats = floats }));
                Assert.Throws<ArgumentException>(() => SimdJsonSerializer.SerializeToUtf8Bytes(new Arrays { Points = [.. doubles.Chunk(2)] }));
            }
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void The_depth_of_pairs_counts(int count)
    {
        // The object, the array and the arrays inside: three levels, whatever writes them.
        double[][] points = [.. Enumerable.Range(0, 8).Select(_ => new double[count])];
        foreach (Arrays value in new[] { new Arrays { Points = points }, new Arrays { PointList = [.. points] }, new Arrays { PointLists = [.. points.Select(p => p.ToList())] } })
        {
            Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(value), new SimdJsonSerializer(maxDepth: 3).Serialize(value).ToArray());
            Assert.Equal(SimdJsonError.DepthExceeded, Assert.Throws<SimdJsonException>(() => new SimdJsonSerializer(maxDepth: 2).Serialize(value).Length).Error);
        }
    }

    /// <summary>Of one kind for the first values of <paramref name="kind"/>, of all kinds for the last one.</summary>
    private static double Double(Random random, int kind) => (kind == 5 ? random.Next(9) : kind) switch
    {
        0 => Math.Round((random.NextDouble() * 200) - 100, random.Next(7)),
        1 => (random.NextDouble() * 360) - 180,
        2 => random.Next(-100_000, 100_000),
        3 => Math.ScaleB(random.NextDouble() - 0.5, random.Next(-20, 60)),
        4 => random.NextDouble() / 100,
        5 => 0,
        6 => -0.0,
        7 => Math.ScaleB(1, random.Next(-30, 60)),
        _ => BitConverter.Int64BitsToDouble(random.NextInt64()) is var d && double.IsFinite(d) ? d : 1e300,
    };

    private static long Long(Random random, int kind) => (kind == 5 ? random.Next(5) : kind) switch
    {
        0 => random.Next(-10, 1000),
        1 => 1_790_000_000_000 + random.Next(),
        2 => random.NextInt64(-9_999_999_999_999_999, 10_000_000_000_000_000),
        3 => random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64),
        _ => random.NextInt64(long.MinValue, long.MaxValue),
    };

    private static void Check(Arrays value)
    {
        byte[] expected = JsonSerializer.SerializeToUtf8Bytes(value);
        Same(expected, SimdJsonSerializer.SerializeToUtf8Bytes(value));
        var output = new ExactBufferWriter();
        new SimdJsonSerializer().Serialize(value, output);
        Same(expected, output.Written);
    }

    private static void Same(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        if (!expected.SequenceEqual(actual))
        {
            Assert.Fail($"Expected {Encoding.UTF8.GetString(expected)}, got {Encoding.UTF8.GetString(actual)}");
        }
    }
}
