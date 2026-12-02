using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;

namespace SimdJson.Benchmarks;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] is "quick" or "stage1" or "numbers" or "strings")
        {
            // Less noise for the Stopwatch modes: one core, high priority.
            using var process = Process.GetCurrentProcess();
            process.PriorityClass = ProcessPriorityClass.High;
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                process.ProcessorAffinity = 1 << 4;
            }
        }

        if (args.Length > 0 && args[0] == "quick")
        {
            return QuickBench.Run(args.Skip(1).ToArray());
        }
        if (args.Length > 0 && args[0] == "strings")
        {
            return QuickBench.StringsOnly(args.Skip(1).ToArray());
        }
        if (args.Length > 0 && args[0] == "numbers")
        {
            return QuickBench.NumbersOnly(args.Skip(1).ToArray());
        }
        if (args.Length > 0 && args[0] == "stage1")
        {
            return QuickBench.Stage1Only(args.Skip(1).ToArray());
        }

        IConfig config = DefaultConfig.Instance
            .AddColumn(new ThroughputColumn())
            .AddDiagnoser(MemoryDiagnoser.Default)
            .WithOrderer(new BenchmarkDotNet.Order.DefaultOrderer(BenchmarkDotNet.Order.SummaryOrderPolicy.Declared));
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
        return 0;
    }
}

internal static class Data
{
    public static string Directory { get; } =
        Environment.GetEnvironmentVariable("SIMDJSON_DATA_DIR")
        ?? typeof(Data).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "SimdJsonDataDir").Value!;

    public static byte[] Load(string name) => File.ReadAllBytes(Path.Combine(Directory, "jsonexamples", name + ".json"));
}

/// <summary>Parse only: SimdJson tape vs System.Text.Json (JsonDocument and Utf8JsonReader).</summary>
public class ParseBenchmarks
{
    private byte[] _json = [];
    private SimdJsonParser _parser = null!;

    [Params("twitter", "citm_catalog", "canada", "gsoc-2018", "github_events", "mesh", "numbers", "update-center", "twitterescaped")]
    public string File { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        _json = Data.Load(File);
        _parser = new SimdJsonParser();
        _parser.EnsureCapacity(_json.Length);
    }

    [Benchmark(Description = "SimdJson")]
    public int SimdJson() => _parser.Parse(_json).TapeWordCount;

    [Benchmark(Description = "STJ JsonDocument")]
    public int StjDocument()
    {
        using var doc = JsonDocument.Parse(_json);
        return (int)doc.RootElement.ValueKind;
    }

    [Benchmark(Description = "STJ Utf8JsonReader")]
    public int StjReader()
    {
        var reader = new Utf8JsonReader(_json);
        int tokens = 0;
        while (reader.Read())
        {
            tokens++;
        }
        return tokens;
    }
}

/// <summary>Stage-1 kernels compared on the same input.</summary>
public class KernelBenchmarks
{
    private byte[] _json = [];
    private SimdJsonParser _parser = null!;

    [Params("twitter", "citm_catalog", "canada")]
    public string File { get; set; } = "";

    [ParamsSource(nameof(Kernels))]
    public SimdJsonImplementation Kernel { get; set; }

    public static IEnumerable<SimdJsonImplementation> Kernels =>
        Enum.GetValues<SimdJsonImplementation>().Where(k => k != SimdJsonImplementation.Auto && SimdJsonParser.IsSupported(k));

    [GlobalSetup]
    public void Setup()
    {
        _json = Data.Load(File);
        _parser = new SimdJsonParser(Kernel);
        _parser.EnsureCapacity(_json.Length);
    }

    [Benchmark]
    public int Parse() => _parser.Parse(_json).TapeWordCount;
}

/// <summary>Parse then read every value (sum of numbers, total string length).</summary>
public class ParseAndReadBenchmarks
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

    [Benchmark(Description = "SimdJson")]
    public double SimdJson() => Walk(_parser.Parse(_json).Root);

    [Benchmark(Description = "STJ JsonDocument")]
    public double StjDocument()
    {
        using var doc = JsonDocument.Parse(_json);
        return Walk(doc.RootElement);
    }

    private static double Walk(SimdJsonElement e)
    {
        switch (e.ValueKind)
        {
            case SimdJsonValueKind.Object:
                double o = 0;
                foreach (SimdJsonProperty p in e.EnumerateObject())
                {
                    o += p.Utf8Name.Length + Walk(p.Value);
                }
                return o;
            case SimdJsonValueKind.Array:
                double a = 0;
                foreach (SimdJsonElement item in e.EnumerateArray())
                {
                    a += Walk(item);
                }
                return a;
            case SimdJsonValueKind.String:
                return e.GetUtf8String().Length;
            case SimdJsonValueKind.Number:
                return e.GetDouble();
            default:
                return 1;
        }
    }

    private static double Walk(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                double o = 0;
                foreach (JsonProperty p in e.EnumerateObject())
                {
                    o += p.Name.Length + Walk(p.Value);
                }
                return o;
            case JsonValueKind.Array:
                double a = 0;
                foreach (JsonElement item in e.EnumerateArray())
                {
                    a += Walk(item);
                }
                return a;
            case JsonValueKind.String:
                return e.GetString()!.Length;
            case JsonValueKind.Number:
                return e.GetDouble();
            default:
                return 1;
        }
    }
}

/// <summary>Adds a GB/s column computed from the file size.</summary>
internal sealed class ThroughputColumn : IColumn
{
    private readonly Dictionary<string, long> _sizes = [];

    public string Id => nameof(ThroughputColumn);
    public string ColumnName => "GB/s";
    public bool AlwaysShow => true;
    public ColumnCategory Category => ColumnCategory.Custom;
    public int PriorityInCategory => 0;
    public bool IsNumeric => true;
    public UnitType UnitType => UnitType.Dimensionless;
    public string Legend => "Input bytes processed per second (10^9)";

    public string GetValue(Summary summary, BenchmarkDotNet.Running.BenchmarkCase benchmarkCase)
    {
        var file = benchmarkCase.Parameters.Items.FirstOrDefault(p => p.Name == "File")?.Value as string;
        BenchmarkDotNet.Mathematics.Statistics? stats = summary[benchmarkCase]?.ResultStatistics;
        if (file is null || stats is null)
        {
            return "-";
        }
        if (!_sizes.TryGetValue(file, out long size))
        {
            size = new FileInfo(Path.Combine(Data.Directory, "jsonexamples", file + ".json")).Length;
            _sizes[file] = size;
        }
        return (size / stats.Mean).ToString("F2"); // bytes per ns == GB/s
    }

    public string GetValue(Summary summary, BenchmarkDotNet.Running.BenchmarkCase benchmarkCase, SummaryStyle style) => GetValue(summary, benchmarkCase);
    public bool IsDefault(Summary summary, BenchmarkDotNet.Running.BenchmarkCase benchmarkCase) => false;
    public bool IsAvailable(Summary summary) => true;
}

/// <summary>Fast Stopwatch-based throughput check used while tuning: dotnet run -c Release -- quick [files...]</summary>
internal static class QuickBench
{
    public static int Run(string[] files)
    {
        if (files.Length == 0)
        {
            files = ["twitter", "citm_catalog", "canada", "gsoc-2018", "github_events", "mesh", "numbers", "update-center", "twitterescaped", "marine_ik"];
        }

        Console.WriteLine($".NET {Environment.Version}, best kernel: {SimdJsonParser.BestImplementation}");
        Console.WriteLine($"{"file",-16}{"MB",8}  {"kernel",-10}{"SimdJson GB/s",15}{"STJ Doc GB/s",14}{"STJ Reader GB/s",17}");
        foreach (string name in files)
        {
            byte[] json = Data.Load(name);
            foreach (SimdJsonImplementation kernel in Enum.GetValues<SimdJsonImplementation>())
            {
                if (kernel == SimdJsonImplementation.Auto || !SimdJsonParser.IsSupported(kernel))
                {
                    continue;
                }
                var parser = new SimdJsonParser(kernel);
                double simd = Measure(json, () => parser.Parse(json));
                string stjDoc = "", stjReader = "";
                if (kernel == SimdJsonParser.BestImplementation)
                {
                    stjDoc = Measure(json, () => JsonDocument.Parse(json).Dispose()).ToString("F2");
                    stjReader = Measure(json, () =>
                    {
                        var reader = new Utf8JsonReader(json);
                        while (reader.Read())
                        {
                        }
                    }).ToString("F2");
                }
                Console.WriteLine($"{name,-16}{json.Length / 1e6,8:F2}  {kernel,-10}{simd,15:F2}{stjDoc,14}{stjReader,17}");
            }
        }
        return 0;
    }

    /// <summary>Stage 1 alone (structural indexing + UTF-8 validation) per kernel.</summary>
    public static unsafe int Stage1Only(string[] files)
    {
        if (files.Length == 0)
        {
            files = ["twitter", "citm_catalog", "canada", "gsoc-2018", "mesh", "twitterescaped"];
        }
        Console.WriteLine($"{"file",-16}{"kernel",-10}{"stage1 GB/s",12}{"full GB/s",12}{"structurals/byte",18}");
        foreach (string name in files)
        {
            byte[] json = Data.Load(name);
            uint[] indices = GC.AllocateUninitializedArray<uint>(json.Length + 128, pinned: true);
            foreach (SimdJsonImplementation kernel in new[] { SimdJsonImplementation.Vector128, SimdJsonImplementation.Avx2, SimdJsonImplementation.Avx512 })
            {
                if (!SimdJsonParser.IsSupported(kernel))
                {
                    continue;
                }
                int count = 0;
                double s1 = Measure(json, () =>
                {
                    fixed (byte* p = json)
                    fixed (uint* idx = indices)
                    {
                        _ = kernel switch
                        {
                            SimdJsonImplementation.Avx512 => Internal.Stage1.Run(new Internal.Avx512Classifier(), p, json.Length, idx, out count),
                            SimdJsonImplementation.Avx2 => Internal.Stage1.Run(new Internal.Avx2Classifier(), p, json.Length, idx, out count),
                            _ => Internal.Stage1.Run(new Internal.Vector128Classifier(), p, json.Length, idx, out count),
                        };
                    }
                });
                var parser = new SimdJsonParser(kernel);
                double full = Measure(json, () => parser.Parse(json));
                Console.WriteLine($"{name,-16}{kernel,-10}{s1,12:F2}{full,12:F2}{(double)count / json.Length,18:F3}");
            }
        }
        return 0;
    }

    /// <summary>Cost of number parsing alone: parses every number token of a file with NumberParser.</summary>
    public static unsafe int NumbersOnly(string[] files)
    {
        if (files.Length == 0)
        {
            files = ["canada", "mesh", "marine_ik", "numbers"];
        }
        foreach (string name in files)
        {
            byte[] json = GC.AllocateUninitializedArray<byte>(Data.Load(name).Length, pinned: true);
            Data.Load(name).CopyTo(json, 0);
            uint[] indices = GC.AllocateUninitializedArray<uint>(json.Length + 128, pinned: true);
            ulong[] tape = new ulong[2];
            int count;
            fixed (byte* p = json)
            fixed (uint* idx = indices)
            {
                Internal.Stage1.Run(new Internal.Avx512Classifier(), p, json.Length, idx, out count);
            }
            uint[] numbers = indices.Take(count).Where(i => json[i] == '-' || (uint)(json[i] - '0') <= 9).ToArray();

            double perNumberNs = 0;
            double gbps = Measure(json, () =>
            {
                fixed (byte* p = json)
                fixed (ulong* t = tape)
                {
                    byte* end = p + json.Length;
                    foreach (uint i in numbers)
                    {
                        Internal.NumberParser.Parse(p + i, end, t);
                    }
                }
            });
            perNumberNs = json.Length / gbps / numbers.Length;
            var parser = new SimdJsonParser();
            double full = Measure(json, () => parser.Parse(json));
            double fullNs = json.Length / full;
            Console.WriteLine($"{name,-14} numbers={numbers.Length,8}  number parse {perNumberNs,6:F2} ns/number = {perNumberNs * numbers.Length / fullNs * 100,5:F1}% of full parse ({full:F2} GB/s)");
        }
        return 0;
    }

    /// <summary>String unescaping alone, 128 vs 256 vs 512-bit chunks, on every string token of a file.</summary>
    public static unsafe int StringsOnly(string[] files)
    {
        if (files.Length == 0)
        {
            files = ["twitter", "citm_catalog", "gsoc-2018", "update-center", "twitterescaped", "github_events"];
        }
        foreach (string name in files)
        {
            byte[] raw = Data.Load(name);
            byte[] json = GC.AllocateUninitializedArray<byte>(raw.Length, pinned: true);
            raw.CopyTo(json, 0);
            uint[] indices = GC.AllocateUninitializedArray<uint>(json.Length + 128, pinned: true);
            byte[] output = GC.AllocateUninitializedArray<byte>(json.Length * 2 + 256, pinned: true);
            int count;
            fixed (byte* p = json)
            fixed (uint* idx = indices)
            {
                Internal.Stage1.Run(new Internal.Avx512Classifier(), p, json.Length, idx, out count);
            }
            uint[] strings = indices.Take(count).Where(i => json[i] == '"').ToArray();

            var line = new System.Text.StringBuilder($"{name,-16}{strings.Length,8} strings ");
            for (int round = 0; round < 2; round++)
            {
                foreach (int width in new[] { 128, 256, 512 })
                {
                    double gbps = Measure(json, () =>
                    {
                        fixed (byte* p = json)
                        fixed (byte* o = output)
                        {
                            byte* end = p + json.Length;
                            byte* dst = o;
                            foreach (uint i in strings)
                            {
                                dst = width switch
                                {
                                    128 => Internal.StringParser.Parse128(p + i + 1, end, dst),
                                    256 => Internal.StringParser.Parse256(p + i + 1, end, dst),
                                    _ => Internal.StringParser.Parse512(p + i + 1, end, dst),
                                };
                            }
                        }
                    });
                    double nsPerString = json.Length / gbps / strings.Length;
                    line.Append($"  {width}: {nsPerString:F2} ns");
                }
            }
            Console.WriteLine(line);
        }
        return 0;
    }

    private static double Measure(byte[] json, Action action)
    {
        // Warm up (lets tiered compilation reach tier 1), then keep the best of several timed rounds.
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 400)
        {
            action();
        }

        double best = double.MaxValue;
        for (int round = 0; round < 15; round++)
        {
            int iterations = 0;
            sw.Restart();
            while (sw.ElapsedMilliseconds < 100)
            {
                action();
                iterations++;
            }
            best = Math.Min(best, sw.Elapsed.TotalSeconds / iterations);
        }
        return json.Length / best / 1e9;
    }
}
