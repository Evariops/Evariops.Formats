using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BenchmarkDotNet.Attributes;
using Evariops.Formats.SimdJson.Tests.Serialization;

namespace Evariops.Formats.SimdJson.Benchmarks;

// Typed reads and writes: SimdJson's generated code against System.Text.Json's source generator, on the same models
// (tests/Evariops.Formats.SimdJson.Tests/Serialization/ReferenceModels.cs). STJ writes with relaxed escaping, the
// closest to ours.

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(TwitterRoot))]
internal sealed partial class SnakeContext : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CitmCatalog))]
[JsonSerializable(typeof(FeatureCollection))]
[JsonSerializable(typeof(DemoRecord))]
[JsonSerializable(typeof(BenchPoint[]))]
internal sealed partial class CamelContext : JsonSerializerContext;

/// <summary>Three doubles: the shape of simdjson's large_random benchmark.</summary>
[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class BenchPoint
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
}

/// <summary>The points as the member of an object: read by generated code that calls <see cref="BenchPoint"/> directly.</summary>
[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class BenchPoints
{
    public List<BenchPoint>? Points { get; set; }
}

internal static class SerializationData
{
    public static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>30,000 points of three 17-digit doubles (2.1 MB).</summary>
    public static byte[] Points()
    {
        var random = new Random(42);
        var json = new StringBuilder("[");
        for (int i = 0; i < 30_000; i++)
        {
            if (i != 0)
            {
                json.Append(',');
            }
            json.Append("{\"x\":").Append(((random.NextDouble() - 0.5) * 2000).ToString("R", CultureInfo.InvariantCulture))
                .Append(",\"y\":").Append(((random.NextDouble() - 0.5) * 2000).ToString("R", CultureInfo.InvariantCulture))
                .Append(",\"z\":").Append(((random.NextDouble() - 0.5) * 2000).ToString("R", CultureInfo.InvariantCulture))
                .Append('}');
        }
        return Encoding.UTF8.GetBytes(json.Append(']').ToString());
    }

    /// <summary>The first <paramref name="count"/> records of D. Lemire's demo (NDJSON), in memory.</summary>
    public static byte[] DemoRecords(int count)
    {
        string path = Path.Combine(Data.Directory, "lemire", "data.ndjson");
        using var reader = new StreamReader(path);
        var lines = new StringBuilder();
        for (int i = 0; i < count && reader.ReadLine() is string line; i++)
        {
            lines.Append(line).Append('\n');
        }
        return Encoding.UTF8.GetBytes(lines.ToString());
    }

    public static JsonSerializerOptions WithRelaxed(JsonSerializerContext context) => new(context.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = context,
    };
}

/// <summary>The <c>deserialize</c> and <c>serialize</c> modes: Stopwatch, one pinned core, best of 15 rounds of 100 ms.</summary>
internal static class SerializationBench
{
    public static int Deserialize(string[] args)
    {
        var parser = new SimdJsonParser();
        Console.WriteLine($"{"Deserialize",-34} {"STJ source-gen",22} {"SimdJson",22} {"Speedup",8}");
        Case<TwitterRoot>("twitter", Data.Load("twitter"), SnakeContext.Default.TwitterRoot, parser);
        Case<CitmCatalog>("citm_catalog", Data.Load("citm_catalog"), CamelContext.Default.CitmCatalog, parser);
        Case<FeatureCollection>("canada", Data.Load("canada"), CamelContext.Default.FeatureCollection, parser);
        byte[] points = SerializationData.Points();
        Compare("points (30,000 x 3 doubles)", points.Length,
            () => JsonSerializer.Deserialize(points, CamelContext.Default.BenchPointArray)!.Length,
            () => parser.DeserializeArray<BenchPoint>(points)!.Length);
        if (args.Contains("--detail"))
        {
            // Where the time of the points goes: the tape alone, and the same array as a member (direct calls).
            byte[] wrapped = [.. "{\"points\":"u8, .. points, .. "}"u8];
            Compare("  points: tape only (plain / offsets)", points.Length,
                () => (long)parser.Parse(points).ValueKind,
                () => (long)parser.TryParseKeepingNumberOffsets(points, out _));
            Compare("  points: root array / member list", points.Length,
                () => parser.DeserializeArray<BenchPoint>(points)!.Length,
                () => parser.Deserialize<BenchPoints>(wrapped)!.Points!.Count);
            Compare("  points: hand-written / generated", points.Length,
                () =>
                {
                    SimdJsonReader r = parser.Parse(points).CreateReader();
                    r.Read();
                    return HandWrittenPoints(ref r).Length;
                },
                () => parser.DeserializeArray<BenchPoint>(points)!.Length);
        }

        if (File.Exists(Path.Combine(Data.Directory, "lemire", "data.ndjson")))
        {
            byte[] records = SerializationData.DemoRecords(100_000);
            Compare("NDJSON records (D. Lemire's demo)", records.Length,
                () =>
                {
                    long sum = 0;
                    ReadOnlySpan<byte> rest = records;
                    while (!rest.IsEmpty)
                    {
                        int end = rest.IndexOf((byte)'\n');
                        ReadOnlySpan<byte> line = end < 0 ? rest : rest.Slice(0, end);
                        sum += JsonSerializer.Deserialize(line, CamelContext.Default.DemoRecord)!.Score;
                        rest = end < 0 ? default : rest.Slice(end + 1);
                    }
                    return sum;
                },
                () =>
                {
                    long sum = 0;
                    foreach (DemoRecord? record in parser.DeserializeMany<DemoRecord>(records))
                    {
                        sum += record!.Score;
                    }
                    return sum;
                });
        }
        return 0;

        static void Case<T>(string name, byte[] json, JsonTypeInfo<T> info, SimdJsonParser parser)
            where T : ISimdJsonSerializable<T>
            => Compare(name, json.Length, () => JsonSerializer.Deserialize(json, info) is null ? 0 : 1, () => parser.Deserialize<T>(json) is null ? 0 : 1);
    }

    /// <summary>A reader of the points written by hand, for comparison with the generated one.</summary>
    private static BenchPoint[] HandWrittenPoints(ref SimdJsonReader r)
    {
        var array = new BenchPoint[r.GetArrayLength()];
        int n = 0;
        while (r.Read() && r.TokenType != SimdJsonTokenType.EndArray)
        {
            var p = new BenchPoint();
            while (r.Read() && r.TokenType == SimdJsonTokenType.PropertyName)
            {
                ReadOnlySpan<byte> k = r.GetUtf8String();
                r.Read();
                if (k.Length == 1)
                {
                    switch (k[0])
                    {
                        case (byte)'x': p.X = r.GetDouble(); continue;
                        case (byte)'y': p.Y = r.GetDouble(); continue;
                        case (byte)'z': p.Z = r.GetDouble(); continue;
                    }
                }
                r.Skip();
            }
            array[n++] = p;
        }
        return array;
    }

    public static int Serialize(string[] args)
    {
        var parser = new SimdJsonParser();
        var serializer = new SimdJsonSerializer();
        var buffer = new ArrayBufferWriter<byte>(8 << 20);
        var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Console.WriteLine($"{"Serialize",-34} {"STJ source-gen",22} {"SimdJson",22} {"Speedup",8}");

        Case("twitter", parser.Deserialize<TwitterRoot>(Data.Load("twitter"))!, SnakeContext.Default.TwitterRoot);
        Case("citm_catalog", parser.Deserialize<CitmCatalog>(Data.Load("citm_catalog"))!, CamelContext.Default.CitmCatalog);
        Case("canada", parser.Deserialize<FeatureCollection>(Data.Load("canada"))!, CamelContext.Default.FeatureCollection);
        BenchPoint[] points = parser.DeserializeArray<BenchPoint>(SerializationData.Points())!;
        Compare("points (30,000 x 3 doubles)", serializer.Serialize<BenchPoint>(points).Length,
            () =>
            {
                buffer.ResetWrittenCount();
                writer.Reset(buffer);
                JsonSerializer.Serialize(writer, points, CamelContext.Default.BenchPointArray);
                writer.Flush();
                return buffer.WrittenCount;
            },
            () => serializer.Serialize<BenchPoint>(points).Length);
        return 0;

        void Case<T>(string name, T value, JsonTypeInfo<T> info)
            where T : ISimdJsonSerializable<T>
        {
            int length = serializer.Serialize(value).Length;
            Compare(name, length,
                () =>
                {
                    buffer.ResetWrittenCount();
                    writer.Reset(buffer);
                    JsonSerializer.Serialize(writer, value, info);
                    writer.Flush();
                    return buffer.WrittenCount;
                },
                () => serializer.Serialize(value).Length);
        }
    }

    /// <summary>Times both sides, alternately, and prints time, throughput (bytes of JSON) and allocation per operation.</summary>
    private static void Compare(string name, long bytes, Func<long> stj, Func<long> simdJson)
    {
        (double stjTime, long stjAllocated) = Measure(stj);
        (double ourTime, long ourAllocated) = Measure(simdJson);
        Console.WriteLine($"{name,-34} {Format(stjTime, bytes, stjAllocated),22} {Format(ourTime, bytes, ourAllocated),22} {stjTime / ourTime,7:F2}x");

        static string Format(double ns, long bytes, long allocated)
            => $"{ns / 1e6,7:F3} ms {bytes / ns,5:F2} GB/s {allocated / 1024,6} KB";
    }

    private static (double Nanoseconds, long Allocated) Measure(Func<long> operation)
    {
        long sink = 0;
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 1000)
        {
            sink += operation();
        }
        double best = double.MaxValue;
        for (int round = 0; round < 15; round++)
        {
            // Every round starts from the same heap: the reads allocate megabytes of small objects, and the collections
            // they trigger otherwise depend on what ran before.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            int iterations = 0;
            long t0 = Stopwatch.GetTimestamp();
            TimeSpan elapsed;
            do
            {
                sink += operation();
                iterations++;
                elapsed = Stopwatch.GetElapsedTime(t0);
            }
            while (elapsed.TotalMilliseconds < 100);
            best = Math.Min(best, elapsed.TotalNanoseconds / iterations);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        sink += operation();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(sink);
        return (best, allocated);
    }
}

/// <summary>Typed reads: SimdJson's generated code against System.Text.Json's source generator.</summary>
public class DeserializeBenchmarks
{
    private byte[] _json = [];
    private SimdJsonParser _parser = null!;

    [Params("twitter", "citm_catalog", "canada")]
    public string File { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        _json = Data.Load(File);
        _parser = new SimdJsonParser();
        _parser.EnsureCapacity(_json.Length);
    }

    [Benchmark(Baseline = true, Description = "STJ source-gen")]
    public object? Stj() => File switch
    {
        "twitter" => JsonSerializer.Deserialize(_json, SnakeContext.Default.TwitterRoot),
        "citm_catalog" => JsonSerializer.Deserialize(_json, CamelContext.Default.CitmCatalog),
        _ => JsonSerializer.Deserialize(_json, CamelContext.Default.FeatureCollection),
    };

    [Benchmark(Description = "SimdJson")]
    public object? SimdJson() => File switch
    {
        "twitter" => _parser.Deserialize<TwitterRoot>(_json),
        "citm_catalog" => _parser.Deserialize<CitmCatalog>(_json),
        _ => _parser.Deserialize<FeatureCollection>(_json),
    };
}

/// <summary>Typed writes: SimdJson's generated code against System.Text.Json's source generator (relaxed escaping).</summary>
public class SerializeBenchmarks
{
    private SimdJsonSerializer _serializer = null!;
    private ArrayBufferWriter<byte> _buffer = null!;
    private Utf8JsonWriter _writer = null!;
    private TwitterRoot _twitter = null!;
    private CitmCatalog _citm = null!;
    private FeatureCollection _canada = null!;

    [Params("twitter", "citm_catalog", "canada")]
    public string File { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        var parser = new SimdJsonParser();
        _twitter = parser.Deserialize<TwitterRoot>(Data.Load("twitter"))!;
        _citm = parser.Deserialize<CitmCatalog>(Data.Load("citm_catalog"))!;
        _canada = parser.Deserialize<FeatureCollection>(Data.Load("canada"))!;
        _serializer = new SimdJsonSerializer();
        _buffer = new ArrayBufferWriter<byte>(8 << 20);
        _writer = new Utf8JsonWriter(_buffer, new JsonWriterOptions { SkipValidation = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    [Benchmark(Baseline = true, Description = "STJ source-gen")]
    public int Stj()
    {
        _buffer.ResetWrittenCount();
        _writer.Reset(_buffer);
        switch (File)
        {
            case "twitter": JsonSerializer.Serialize(_writer, _twitter, SnakeContext.Default.TwitterRoot); break;
            case "citm_catalog": JsonSerializer.Serialize(_writer, _citm, CamelContext.Default.CitmCatalog); break;
            default: JsonSerializer.Serialize(_writer, _canada, CamelContext.Default.FeatureCollection); break;
        }
        _writer.Flush();
        return _buffer.WrittenCount;
    }

    [Benchmark(Description = "SimdJson")]
    public int SimdJson() => File switch
    {
        "twitter" => _serializer.Serialize(_twitter).Length,
        "citm_catalog" => _serializer.Serialize(_citm).Length,
        _ => _serializer.Serialize(_canada).Length,
    };
}
