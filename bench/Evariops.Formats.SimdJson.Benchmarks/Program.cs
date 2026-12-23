using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;

namespace Evariops.Formats.SimdJson.Benchmarks;

internal static class Program
{
    public static int Main(string[] args)
    {
        // The Stopwatch modes; anything else goes to BenchmarkDotNet.
        Func<string[], int>? mode = args.Length == 0 ? null : args[0] switch
        {
            "quick" => QuickBench.Run,
            "walk" => QuickBench.ParseAndWalk,
            "strings" => QuickBench.StringsOnly,
            "numbers" => QuickBench.NumbersOnly,
            "stage1" => QuickBench.Stage1Only,
            "ndjson" => QuickBench.Ndjson,
            "phases" => QuickBench.Phases,
            "deserialize" => SerializationBench.Deserialize,
            "serialize" => SerializationBench.Serialize,
            _ => null,
        };
        if (mode is not null)
        {
            Quiet();
            return mode(args[1..]);
        }

        IConfig config = DefaultConfig.Instance
            .AddColumn(new ThroughputColumn())
            .AddDiagnoser(MemoryDiagnoser.Default)
            .WithOrderer(new BenchmarkDotNet.Order.DefaultOrderer(BenchmarkDotNet.Order.SummaryOrderPolicy.Declared));
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
        return 0;
    }

    /// <summary>
    /// Less noise for the Stopwatch modes: one logical processor (SIMDJSON_BENCH_CORE, default 4: choose one whose SMT
    /// sibling is idle) at high priority, where the machine has it and the system allows it.
    /// </summary>
    internal static void Quiet()
    {
        using var process = Process.GetCurrentProcess();
        try
        {
            process.PriorityClass = ProcessPriorityClass.High;
        }
        catch (Win32Exception)
        {
            Console.Error.WriteLine("note: normal priority (raising it takes privileges here)");
        }
        int core = int.TryParse(Environment.GetEnvironmentVariable("SIMDJSON_BENCH_CORE"), out int c) ? c : 4;
        if ((OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && core >= 0 && core < Environment.ProcessorCount)
        {
            process.ProcessorAffinity = (nint)(1L << core);
        }
        else
        {
            Console.Error.WriteLine($"note: not pinned (no logical processor {core} here)");
        }
    }
}

internal static class Data
{
    /// <summary>The SimdJsonDataDir MSBuild property, which the build of this project fills (tools/SimdJsonData.proj).</summary>
    public static string Directory { get; } =
        typeof(Data).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "SimdJsonDataDir").Value!;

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
    public int SimdJson() => (int)_parser.Parse(_json).ValueKind;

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

    // Kernel names: BenchmarkDotNet parameters must be public, and SimdJsonImplementation is internal.
    [ParamsSource(nameof(Kernels))]
    public string Kernel { get; set; } = "";

    public static IEnumerable<string> Kernels =>
        Enum.GetValues<SimdJsonImplementation>()
            .Where(k => k != SimdJsonImplementation.Auto && SimdJsonParser.IsSupported(k))
            .Select(k => k.ToString());

    [GlobalSetup]
    public void Setup()
    {
        _json = Data.Load(File);
        _parser = new SimdJsonParser(Enum.Parse<SimdJsonImplementation>(Kernel));
        _parser.EnsureCapacity(_json.Length);
    }

    [Benchmark]
    public int Parse() => (int)_parser.Parse(_json).ValueKind;
}

/// <summary>
/// Parse, then read every value, the same way on every side: each string and property name as a .NET string
/// (unescaped, UTF-8 validated, transcoded), each number as a double. The checksum adds the bits of every double, the
/// length of every string and 1 per literal, as integers: exact in any order, so that a walk of the tree and a pass of a
/// reader get the same one, which Setup checks. "SimdJson, UTF-8" reads the strings as UTF-8 spans instead, without a
/// copy, and sums as the walk mode does: it compares with the other SimdJson rows only.
/// </summary>
public class ParseAndReadBenchmarks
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
        long[] sums = [SimdJson(), SimdJsonReader(), StjDocument(), StjReader()];
        if (sums.Any(s => s != sums[0]))
        {
            throw new InvalidOperationException($"{File}: the checksums differ: {string.Join(", ", sums)}");
        }
    }

    [Benchmark(Description = "SimdJson")]
    public long SimdJson() => Walk(_parser.Parse(_json));

    [Benchmark(Description = "SimdJson reader")]
    public long SimdJsonReader() => ReadAll(_parser.Parse(_json).CreateReader());

    [Benchmark(Description = "STJ JsonDocument")]
    public long StjDocument()
    {
        using var doc = JsonDocument.Parse(_json);
        return Walk(doc.RootElement);
    }

    [Benchmark(Description = "STJ Utf8JsonReader")]
    public long StjReader()
    {
        var reader = new Utf8JsonReader(_json);
        long sum = 0;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                case JsonTokenType.String:
                    sum += reader.GetString()!.Length;
                    break;
                case JsonTokenType.Number:
                    sum += Bits(reader.GetDouble());
                    break;
                case JsonTokenType.True:
                case JsonTokenType.False:
                case JsonTokenType.Null:
                    sum += 1;
                    break;
            }
        }
        return sum;
    }

    [Benchmark(Description = "SimdJson, UTF-8")]
    public double SimdJsonUtf8() => WalkUtf8(_parser.Parse(_json));

    /// <summary>Same sum as <see cref="Walk(SimdJsonElement)"/>, with the forward reader.</summary>
    internal static long ReadAll(Evariops.Formats.SimdJson.SimdJsonReader reader)
    {
        long sum = 0;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case SimdJsonTokenType.PropertyName:
                case SimdJsonTokenType.String:
                    sum += reader.GetString().Length;
                    break;
                case SimdJsonTokenType.Number:
                    sum += Bits(reader.GetDouble());
                    break;
                case SimdJsonTokenType.True:
                case SimdJsonTokenType.False:
                case SimdJsonTokenType.Null:
                    sum += 1;
                    break;
            }
        }
        return sum;
    }

    /// <summary>Same sum as <see cref="WalkUtf8(SimdJsonElement)"/>, with the forward reader.</summary>
    internal static double ReadAllUtf8(Evariops.Formats.SimdJson.SimdJsonReader reader)
    {
        double sum = 0;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case SimdJsonTokenType.PropertyName:
                case SimdJsonTokenType.String:
                    sum += reader.GetUtf8String().Length;
                    break;
                case SimdJsonTokenType.Number:
                    sum += reader.GetDouble();
                    break;
                case SimdJsonTokenType.True:
                case SimdJsonTokenType.False:
                case SimdJsonTokenType.Null:
                    sum += 1;
                    break;
            }
        }
        return sum;
    }

    internal static long Walk(SimdJsonElement e)
    {
        switch (e.ValueKind)
        {
            case SimdJsonValueKind.Object:
                long o = 0;
                foreach (SimdJsonProperty p in e.EnumerateObject())
                {
                    o += p.Name.Length + Walk(p.Value);
                }
                return o;
            case SimdJsonValueKind.Array:
                long a = 0;
                foreach (SimdJsonElement item in e.EnumerateArray())
                {
                    a += Walk(item);
                }
                return a;
            case SimdJsonValueKind.String:
                return e.GetString().Length;
            case SimdJsonValueKind.Number:
                return Bits(e.GetDouble());
            default:
                return 1;
        }
    }

    /// <summary>The walk of the <c>walk</c> mode and of the C++ harness: strings as UTF-8, their length in bytes.</summary>
    internal static double WalkUtf8(SimdJsonElement e)
    {
        switch (e.ValueKind)
        {
            case SimdJsonValueKind.Object:
                double o = 0;
                foreach (SimdJsonProperty p in e.EnumerateObject())
                {
                    o += p.Utf8Name.Length + WalkUtf8(p.Value);
                }
                return o;
            case SimdJsonValueKind.Array:
                double a = 0;
                foreach (SimdJsonElement item in e.EnumerateArray())
                {
                    a += WalkUtf8(item);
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

    private static long Walk(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                long o = 0;
                foreach (JsonProperty p in e.EnumerateObject())
                {
                    o += p.Name.Length + Walk(p.Value);
                }
                return o;
            case JsonValueKind.Array:
                long a = 0;
                foreach (JsonElement item in e.EnumerateArray())
                {
                    a += Walk(item);
                }
                return a;
            case JsonValueKind.String:
                return e.GetString()!.Length;
            case JsonValueKind.Number:
                return Bits(e.GetDouble());
            default:
                return 1;
        }
    }

    /// <summary>The bits of a double, for the checksum; both zeros count as 0, as <c>-0</c> is an integer to SimdJson.</summary>
    private static long Bits(double value) => value == 0 ? 0 : BitConverter.DoubleToInt64Bits(value);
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
    /// <summary>
    /// Newline-delimited JSON made of small documents (JSONBench Bluesky, ~480 bytes each): per-document cost of
    /// stage 1, stage 1 + tape, the full parse, and stage 1 over the whole buffer at once. Uses the first 8 MB of lines
    /// of the first file (the loader parses the lines of each decompressed chunk while they are in the cache).
    /// </summary>
    public static int Ndjson(string[] args)
    {
        string path = args.Length > 0 ? args[0] : Path.Combine(Data.Directory, "bluesky", "file_0001.json.gz");
        byte[] all;
        using (var file = File.OpenRead(path))
        using (var memory = new MemoryStream())
        {
            if (path.EndsWith(".gz", StringComparison.Ordinal))
            {
                using var gzip = new GZipStream(file, CompressionMode.Decompress);
                gzip.CopyTo(memory);
            }
            else
            {
                file.CopyTo(memory);
            }
            all = memory.ToArray();
        }
        int size = all.AsSpan(0, Math.Min(all.Length, 8_000_000)).LastIndexOf((byte)'\n') + 1;
        byte[] json = all.AsSpan(0, size).ToArray();
        var lines = new List<(int Start, int Length)>();
        int maxLine = 0;
        for (int start = 0; start < json.Length;)
        {
            int length = json.AsSpan(start).IndexOf((byte)'\n');
            lines.Add((start, length));
            maxLine = Math.Max(maxLine, length);
            start += length + 1;
        }

        // Stage 1 with the kernel a parser picks here: the measurements run on any CPU.
        return SimdJsonParser.BestImplementation switch
        {
            SimdJsonImplementation.Avx512 => Ndjson<Internal.Avx512Classifier>(json, lines, maxLine),
            SimdJsonImplementation.Avx2 => Ndjson<Internal.Avx2Classifier>(json, lines, maxLine),
            SimdJsonImplementation.Vector128 => Ndjson<Internal.Vector128Classifier>(json, lines, maxLine),
            _ => Ndjson<Internal.ScalarClassifier>(json, lines, maxLine),
        };
    }

    private static int Ndjson<TClassifier>(byte[] json, List<(int Start, int Length)> lines, int maxLine)
        where TClassifier : struct, Internal.IBlockClassifier<TClassifier>
    {
        uint[] indices = new uint[json.Length + Internal.Stage1.IndexSlack];
        ulong[] tape = new ulong[maxLine + 4096];
        byte[] strings = new byte[maxLine + 4096];
        var parser = new SimdJsonParser();
        double Ns(double gbps) => json.Length / gbps / lines.Count;

        double s = Ns(Measure(json, () =>
        {
            foreach ((int start, int length) in lines)
            {
                Internal.Stage1.Run<TClassifier>(json.AsSpan(start, length), indices, out _);
            }
        }));
        double i = Ns(Measure(json, () =>
        {
            foreach ((int start, int length) in lines)
            {
                ReadOnlySpan<byte> line = json.AsSpan(start, length);
                Internal.Stage1.Run<TClassifier>(line, indices, out int n);
                Internal.TapeBuilder.Build<Internal.NoNumberOffsets>(line, indices, n, tape, strings, 1024, out _);
            }
        }));
        double f = Ns(Measure(json, () =>
        {
            foreach ((int start, int length) in lines)
            {
                parser.TryParse(json.AsSpan(start, length), out _);
            }
        }));
        double b = Ns(Measure(json, () => Internal.Stage1.Run<TClassifier>(json, indices, out _)));
        // Full parse, then one field per document through the element API: the cost of reading after parsing.
        long sink = 0;
        double q = Ns(Measure(json, () =>
        {
            foreach ((int start, int length) in lines)
            {
                parser.TryParse(json.AsSpan(start, length), out SimdJsonElement root);
                foreach (SimdJsonProperty field in root.EnumerateObject())
                {
                    if (field.NameEquals("score"u8) && field.Value.TryGetInt64(out long v))
                    {
                        sink += v;
                    }
                }
            }
        }));
        // All the documents at once (stage 1 over the whole buffer), as ParseMany does.
        double m = Ns(Measure(json, () =>
        {
            foreach (SimdJsonElement document in parser.ParseMany(json))
            {
                sink += (int)document.ValueKind;
            }
        }));
        // The query of D. Lemire's compressed-JSON demo (its records: active, user.tags, score), after ParseMany.
        double mq = Ns(Measure(json, () =>
        {
            foreach (SimdJsonElement document in parser.ParseMany(json))
            {
                bool active = false, admin = false;
                long score = 0;
                foreach (SimdJsonProperty field in document.EnumerateObject())
                {
                    ReadOnlySpan<byte> key = field.Utf8Name;
                    if (key.SequenceEqual("active"u8))
                    {
                        active = field.Value.GetBoolean();
                    }
                    else if (key.SequenceEqual("user"u8))
                    {
                        foreach (SimdJsonElement tag in field.Value["tags"u8].EnumerateArray())
                        {
                            admin |= tag.ValueEquals("admin"u8);
                        }
                    }
                    else if (key.SequenceEqual("score"u8))
                    {
                        score = field.Value.GetInt64();
                    }
                }
                sink += active && admin ? score : 0;
            }
        }));
        GC.KeepAlive(sink);

        var structurals = new List<int>(lines.Count);
        foreach ((int start, int length) in lines)
        {
            Internal.Stage1.Run<TClassifier>(json.AsSpan(start, length), indices, out int n);
            structurals.Add(n);
        }
        structurals.Sort();
        Console.WriteLine($"structurals per document: average {structurals.Average():F0}, " +
            string.Join(", ", new[] { 10, 25, 50, 75, 90, 99 }.Select(p => $"p{p} {structurals[structurals.Count * p / 100]}")));
        Console.WriteLine($"{lines.Count:N0} documents, {json.Length / (double)lines.Count:F0} bytes on average, ns per document:");
        Console.WriteLine($"  stage 1 per document   {s,6:F1}");
        Console.WriteLine($"  + tape                 {i - s,6:F1}   (stage 1 + tape {i:F1})");
        Console.WriteLine($"  full TryParse          {f,6:F1}   ({json.Length / f / lines.Count:F2} GB/s)");
        Console.WriteLine($"  stage 1, whole buffer  {b,6:F1}");
        Console.WriteLine($"  full + EnumerateObject {q,6:F1}   (reading every field name, one value)");
        Console.WriteLine($"  ParseMany              {m,6:F1}   ({json.Length / m / lines.Count:F2} GB/s)");
        Console.WriteLine($"  ParseMany + query      {mq,6:F1}   (the compressed-JSON demo's: active, user.tags, score)");
        return 0;
    }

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

    /// <summary>
    /// A parser that leaves strings in the copy of the input made by stage 1 (1) or copies each one (0), as
    /// SIMDJSON_BENCH_STRINGS_IN_PLACE says; without it, the parser's own choice for the CPU.
    /// </summary>
    private static SimdJsonParser NewParser()
    {
        var parser = new SimdJsonParser();
        if (Environment.GetEnvironmentVariable("SIMDJSON_BENCH_STRINGS_IN_PLACE") is { Length: > 0 } inPlace)
        {
            parser.StringsInPlace = inPlace == "1";
        }
        return parser;
    }

    /// <summary>
    /// Parse only vs parse then read every value, with the best kernel. Same walk and methodology as the
    /// C++ simdjson harness used for comparisons, so the numbers can be put side by side.
    /// </summary>
    public static int ParseAndWalk(string[] files)
    {
        if (files.Length == 0)
        {
            files = ["twitter", "citm_catalog", "canada", "gsoc-2018", "github_events", "mesh", "numbers", "update-center", "twitterescaped", "marine_ik"];
        }

        Console.WriteLine($".NET {Environment.Version}, kernel: {SimdJsonParser.BestImplementation}");
        Console.WriteLine($"{"file",-16}{"MB",8}{"parse GB/s",12}{"parse+walk GB/s",17}{"parse+reader",14}{"checksum",22}");
        foreach (string name in files)
        {
            byte[] json = Data.Load(name);
            var parser = NewParser();
            double parse = Measure(json, () => parser.Parse(json));
            double checksum = 0;
            double walk = Measure(json, () => checksum = ParseAndReadBenchmarks.WalkUtf8(parser.Parse(json)));
            double read = Measure(json, () => ParseAndReadBenchmarks.ReadAllUtf8(parser.Parse(json).CreateReader()));
            Console.WriteLine($"{name,-16}{json.Length / 1e6,8:F2}{parse,12:F2}{walk,17:F2}{read,14:F2}{checksum,22:R}");
        }
        return 0;
    }

    /// <summary>Stage 1 alone (structural indexing + UTF-8 validation) per kernel.</summary>
    public static int Stage1Only(string[] files)
    {
        if (files.Length == 0)
        {
            files = ["twitter", "citm_catalog", "canada", "gsoc-2018", "mesh", "twitterescaped"];
        }
        Console.WriteLine($"{"file",-16}{"kernel",-10}{"stage1 GB/s",12}{"full GB/s",12}{"structurals/byte",18}");
        foreach (string name in files)
        {
            byte[] json = Data.Load(name);
            uint[] indices = new uint[json.Length + Internal.Stage1.IndexSlack];
            foreach (SimdJsonImplementation kernel in new[] { SimdJsonImplementation.Vector128, SimdJsonImplementation.Avx2, SimdJsonImplementation.Avx512 })
            {
                if (!SimdJsonParser.IsSupported(kernel))
                {
                    continue;
                }
                int count = 0;
                double s1 = Measure(json, () => _ = kernel switch
                {
                    SimdJsonImplementation.Avx512 => Internal.Stage1.Run(new Internal.Avx512Classifier(), json, indices, out count),
                    SimdJsonImplementation.Avx2 => Internal.Stage1.Run(new Internal.Avx2Classifier(), json, indices, out count),
                    _ => Internal.Stage1.Run(new Internal.Vector128Classifier(), json, indices, out count),
                });
                var parser = new SimdJsonParser(kernel);
                double full = Measure(json, () => parser.Parse(json));
                Console.WriteLine($"{name,-16}{kernel,-10}{s1,12:F2}{full,12:F2}{(double)count / json.Length,18:F3}");
            }
        }
        return 0;
    }

    /// <summary>
    /// Time per phase with the AVX-512 kernel (AVX2 without it), in microseconds: stage 1 (s), stage 1 + tape with
    /// numbers parsed in place (i), stage 1 + tape with numbers deferred (d), full parse (f, deferred numbers then the
    /// batch parser when the document has many numbers). PHASES_ORDER sets the order of the measurements (default "fsid").
    /// </summary>
    public static int Phases(string[] files)
    {
        bool avx512 = Internal.Avx512Classifier.IsSupported;
        if (!avx512 && !Internal.Avx2Classifier.IsSupported)
        {
            Console.WriteLine("phases needs AVX2");
            return 1;
        }
        if (files.Length == 0)
        {
            files = ["twitter", "citm_catalog", "canada", "mesh", "numbers", "gsoc-2018"];
        }
        string order = Environment.GetEnvironmentVariable("PHASES_ORDER") ?? "fsid";
        foreach (string name in files)
        {
            byte[] json = Data.Load(name);
            uint[] indices = new uint[json.Length + Internal.Stage1.IndexSlack];
            ulong[] tape = new ulong[json.Length + 4096];
            byte[] strings = new byte[json.Length + 4096];
            int n = 0;
            double Microseconds(double gbps) => json.Length / gbps / 1000.0;
            var parser = new SimdJsonParser(avx512 ? SimdJsonImplementation.Avx512 : SimdJsonImplementation.Avx2);
            void Index()
            {
                if (avx512)
                {
                    Internal.Stage1.Run(new Internal.Avx512Classifier(), json, indices, out n);
                }
                else
                {
                    Internal.Stage1.Run(new Internal.Avx2Classifier(), json, indices, out n);
                }
            }
            var results = new Dictionary<char, double>();
            foreach (char phase in order)
            {
                results[phase] = phase switch
                {
                    's' => Microseconds(Measure(json, Index)),
                    'i' => Microseconds(Measure(json, () =>
                    {
                        Index();
                        Internal.TapeBuilder.Build<Internal.NoNumberOffsets>(json, indices, n, tape, strings, 1024, out _);
                    })),
                    'd' => Microseconds(Measure(json, () =>
                    {
                        Index();
                        Internal.TapeBuilder.BuildDeferred(json, indices, n, tape, strings, 1024, out _);
                    })),
                    _ => Microseconds(Measure(json, () => parser.Parse(json))),
                };
            }
            Index();
            int numbers = 0, quotes = 0;
            for (int q = 0; q < n; q++)
            {
                byte c = json[indices[q]];
                if (c == (byte)'"')
                {
                    quotes++;
                }
                else if (c == (byte)'-' || (uint)(c - '0') <= 9)
                {
                    numbers++;
                }
            }
            var line = new StringBuilder($"{name,-16} n={n,8} numbers={numbers,7} strings={quotes,7} ");
            line.AppendJoin("  ", order.Select(c => $"{c}={results[c],8:F1}us"));
            if (results.TryGetValue('s', out double s1))
            {
                if (results.TryGetValue('d', out double deferred))
                {
                    line.Append($"  | tape (deferred)={deferred - s1,7:F1}");
                    if (results.TryGetValue('f', out double full))
                    {
                        line.Append($" batch={full - deferred,7:F1}");
                    }
                }
                if (results.TryGetValue('i', out double inline))
                {
                    line.Append($" tape (inline)={inline - s1,7:F1}");
                }
            }
            Console.WriteLine(line);
        }
        return 0;
    }

    private static byte[] LoadPrefix(string path, int max)
    {
        byte[] all = File.ReadAllBytes(path);
        int size = all.Length <= max ? all.Length : all.AsSpan(0, max).LastIndexOf((byte)'\n') + 1;
        return all.AsSpan(0, size).ToArray();
    }

    /// <summary>The raw length of the string whose content starts at <paramref name="i"/>.</summary>
    private static int RawLength(byte[] json, int i)
    {
        int start = i;
        for (; i < json.Length && json[i] != (byte)'"'; i++)
        {
            if (json[i] == (byte)'\\')
            {
                i++;
            }
        }
        return i - start;
    }

    /// <summary>Whether the string whose content starts at <paramref name="i"/> has a backslash before its end.</summary>
    private static bool HasBackslash(byte[] json, int i)
    {
        for (; i < json.Length && json[i] != (byte)'"'; i++)
        {
            if (json[i] == (byte)'\\')
            {
                return true;
            }
        }
        return false;
    }

    private static uint[] StructuralsWhere(byte[] json, Func<byte, bool> first)
    {
        uint[] indices = new uint[json.Length + Internal.Stage1.IndexSlack];
        Internal.Stage1.Run<Internal.ScalarClassifier>(json, indices, out int count);
        return indices.Take(count).Where(i => first(json[i])).ToArray();
    }

    /// <summary>Cost of number parsing alone: parses every number token of a file with NumberParser.</summary>
    public static int NumbersOnly(string[] files)
    {
        if (files.Length == 0)
        {
            files = ["canada", "mesh", "marine_ik", "numbers"];
        }
        foreach (string name in files)
        {
            byte[] json = Data.Load(name);
            uint[] numbers = StructuralsWhere(json, c => c == '-' || (uint)(c - '0') <= 9);
            ulong sink = 0;
            double gbps = Measure(json, () =>
            {
                ulong s = 0;
                foreach (uint i in numbers)
                {
                    Internal.NumberParser.Parse(json, (int)i, out ulong type, out ulong value);
                    s ^= type ^ value;
                }
                sink = s;
            });
            GC.KeepAlive(sink);
            double perNumberNs = json.Length / gbps / numbers.Length;
            var parser = new SimdJsonParser();
            double full = Measure(json, () => parser.Parse(json));
            double fullNs = json.Length / full;
            Console.WriteLine($"{name,-14} numbers={numbers.Length,8}  number parse {perNumberNs,6:F2} ns/number = {perNumberNs * numbers.Length / fullNs * 100,5:F1}% of full parse ({full:F2} GB/s)");
        }
        return 0;
    }

    /// <summary>String unescaping alone, on every string token of a file: inlined fast path vs the general loops.</summary>
    public static int StringsOnly(string[] files)
    {
        if (files.Length == 0)
        {
            files = ["twitter", "citm_catalog", "gsoc-2018", "update-center", "twitterescaped", "github_events"];
        }
        foreach (string name in files)
        {
            // A path (an NDJSON file, say) is read up to its first 8 MB, cut after a newline.
            byte[] json = name.Contains('.') ? LoadPrefix(name, 8_000_000) : Data.Load(name);
            uint[] strings = StructuralsWhere(json, c => c == '"');
            // STRINGS_ESCAPED=1 keeps the strings with a backslash only.
            if (Environment.GetEnvironmentVariable("STRINGS_ESCAPED") == "1")
            {
                strings = strings.Where(i => HasBackslash(json, (int)i + 1)).ToArray();
            }
            // STRINGS_LENGTH=N keeps the strings of N raw bytes only (the same branches for every string).
            if (int.TryParse(Environment.GetEnvironmentVariable("STRINGS_LENGTH"), out int rawLength))
            {
                strings = strings.Where(i => RawLength(json, (int)i + 1) == rawLength).ToArray();
            }
            byte[] output = new byte[json.Length * 2 + 256];

            var line = new StringBuilder($"{Path.GetFileName(name),-16}{strings.Length,8} strings ");
            // STRINGS_VARIANTS picks the variants, e.g. "fast,256".
            foreach (string variant in (Environment.GetEnvironmentVariable("STRINGS_VARIANTS") ?? "fast,128,256,512").Split(','))
            {
                Action run = variant switch
                {
                    "fast" => () => { int d = 0; foreach (uint i in strings) { d = Internal.StringParser.Parse(json, (int)i + 1, output, d); } },
                    "128" => () => { int d = 0; foreach (uint i in strings) { d = Internal.StringParser.ParseGeneral128(json, (int)i + 1, output, d); } },
                    "256" => () => { int d = 0; foreach (uint i in strings) { d = Internal.StringParser.ParseGeneral256(json, (int)i + 1, output, d); } },
                    "esc" => () => { int d = 0; foreach (uint i in strings) { d = Internal.StringParser.ParseEscapes512(json, (int)i + 1, output, d); } },
                    _ => () => { int d = 0; foreach (uint i in strings) { d = Internal.StringParser.ParseGeneral512(json, (int)i + 1, output, d); } },
                };
                double gbps = Measure(json, run);
                double nsPerString = json.Length / gbps / strings.Length;
                line.Append($"  {variant}: {nsPerString:F2} ns");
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
