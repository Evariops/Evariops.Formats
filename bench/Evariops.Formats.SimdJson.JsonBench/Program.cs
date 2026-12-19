using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ManagedCompressions.Zlib;
using Microsoft.Win32.SafeHandles;

namespace Evariops.Formats.SimdJson.JsonBench;

/// <summary>
/// JSONBench's dataset (https://github.com/ClickHouse/ClickBench/tree/main/json) read by a parser: the first N
/// <c>file_*.json.gz</c> files of the Bluesky dataset, decompressed, split into lines, and every document parsed (strict
/// JSON, UTF-8 validated, the root an object). Nothing is stored. Without <c>--query</c>, the result is the number of
/// valid documents; with <c>--query &lt;1-5&gt;</c>, the result of one of JSONBench's five queries, computed on the
/// valid documents (see <see cref="Query"/>). The time is from the start of <c>Main</c> to the result. The files
/// missing from the directory are downloaded first, and the clock starts again once they are there.
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        long startTicks = Stopwatch.GetTimestamp();

        int fileCount = 1;
        int first = 0;
        if (args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal))
        {
            if (!int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out fileCount) || fileCount is < 1 or > Dataset.Files)
            {
                return Usage();
            }
            first = 1;
        }

        string directory = Path.Combine(DataDirectory(), "bluesky");
        int threads = Environment.ProcessorCount;
        bool inMemory = false;
        for (int i = first; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dir" when i + 1 < args.Length:
                    directory = args[++i];
                    break;
                case "--threads" when i + 1 < args.Length:
                    threads = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--no-share":
                    Pipeline.Share = false;   // each thread parses only the files it decompresses
                    break;
                case "--chunk" when i + 1 < args.Length:
                    Worker.ChunkSize = int.Parse(args[++i], CultureInfo.InvariantCulture) << 10;   // KiB
                    break;
                case "--crosscheck":
                    Worker.CrossCheck = true;
                    break;
                case "--no-parse":
                    Worker.Parse = false;
                    break;
                case "--query" when i + 1 < args.Length:
                    Worker.QueryNumber = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    if (Worker.QueryNumber is < 1 or > Query.Count)
                    {
                        Console.Error.WriteLine($"--query takes 1 to {Query.Count}");
                        return 2;
                    }
                    break;
                case "--zlib-ng":
                    Worker.ZlibNg = true;
                    break;
                case "--in-memory":
                    inMemory = true;
                    break;
                default:
                    Console.Error.WriteLine($"unknown argument: {args[i]}");
                    return Usage();
            }
        }

        string[] files = Dataset.FirstFiles(directory, fileCount);
        if (Dataset.DownloadMissing(files))
        {
            startTicks = Stopwatch.GetTimestamp();
        }
        if (inMemory)
        {
            return InMemory(files[0]);
        }

        threads = Math.Max(threads, 1);
        var pipeline = new Pipeline(files, threads);
        Counts total = pipeline.Run();
        List<string>? result = null;
        if (Worker.QueryNumber != 0)
        {
            result = Query.Merge(pipeline.Workers.Select(w => w.Query!).ToArray());
        }
        double seconds = Stopwatch.GetElapsedTime(startTicks).TotalSeconds;

        double gb = total.UncompressedBytes / 1e9;
        Console.WriteLine($"files               {files.Length} ({threads} threads, .NET {Environment.Version}, {(Pipeline.Share ? "shared chunks" : "one file per thread")}, {(Worker.ZlibNg ? "zlib-ng" : "ManagedCompressions.Zlib")})");
        Console.WriteLine($"compressed          {total.CompressedBytes / 1e9:F3} GB");
        Console.WriteLine($"uncompressed        {gb:F3} GB");
        Console.WriteLine($"lines               {total.Lines:N0}");
        Console.WriteLine($"valid documents     {total.Valid:N0}");
        Console.WriteLine($"invalid documents   {total.Lines - total.Valid:N0}");
        for (int e = 1; e < total.Errors.Length; e++)
        {
            if (total.Errors[e] > 0)
            {
                Console.WriteLine($"  {(e == Counts.NotAnObject ? "not an object" : ((SimdJsonError)e).ToString()),-18}{total.Errors[e]:N0}");
            }
        }
        Console.WriteLine($"{(result is null ? "load time  " : $"query {Worker.QueryNumber} time")}        {seconds:F3} s (GC: {GC.CollectionCount(0)} gen0, {GC.CollectionCount(1)} gen1, {GC.CollectionCount(2)} gen2)");
        Console.WriteLine($"throughput          {gb / seconds:F2} GB/s uncompressed, {total.Valid / seconds / 1e6:F1} M documents/s");
        if (Worker.CrossCheck)
        {
            Console.WriteLine($"System.Text.Json    {Worker.Disagreements:N0} disagreements");
        }
        if (result is not null)
        {
            Console.WriteLine("result");
            foreach (string row in result)
            {
                Console.WriteLine(row);
            }
            return 0;
        }
        Console.WriteLine($"{{\"num_loaded_documents\": {total.Valid}, \"load_time\": {seconds.ToString("F3", CultureInfo.InvariantCulture)}}}");
        return 0;
    }

    /// <summary>
    /// Parse throughput without decompression: the lines of one file, decompressed once into memory, parsed on one
    /// pinned core (SIMDJSON_BENCH_CORE, default 4) at high priority; best of 7 passes.
    /// </summary>
    private static int InMemory(string path)
    {
        byte[] data;
        using (var file = File.OpenRead(path))
        using (var gzip = new ZlibCompressionStream(file, CompressionMode.Decompress, ZlibFormat.Gzip, leaveOpen: false))
        using (var memory = new MemoryStream())
        {
            gzip.CopyTo(memory);
            data = memory.ToArray();
        }
        var lines = new List<(int Start, int Length)>();
        for (int start = 0; start < data.Length;)
        {
            int newline = data.AsSpan(start).IndexOf((byte)'\n');
            int length = newline < 0 ? data.Length - start : newline;
            if (length > 0)
            {
                lines.Add((start, length));
            }
            start += length + 1;
        }

        using (var process = Process.GetCurrentProcess())
        {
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
        }

        var parser = new SimdJsonParser();
        double best = double.MaxValue;
        long valid = 0;
        for (int pass = 0; pass < 7; pass++)
        {
            long start = Stopwatch.GetTimestamp();
            valid = 0;
            foreach ((int s, int l) in lines)
            {
                if (parser.TryParse(data.AsSpan(s, l), out SimdJsonElement root) == SimdJsonError.None && root.ValueKind == SimdJsonValueKind.Object)
                {
                    valid++;
                }
            }
            best = Math.Min(best, Stopwatch.GetElapsedTime(start).TotalSeconds);
        }
        Console.WriteLine($"{lines.Count:N0} lines, {valid:N0} valid, {data.Length / 1e9:F3} GB: best {best * 1e3:F1} ms, " +
            $"{data.Length / 1e9 / best:F2} GB/s, {best / lines.Count * 1e9:F0} ns per document");
        return 0;
    }

    private static int Usage()
    {
        Console.Error.WriteLine("usage: Evariops.Formats.SimdJson.JsonBench [number of files] [--dir <directory>] [--threads <n>] [--query <1-5>] [--no-share] [--zlib-ng]");
        Console.Error.WriteLine($"  the first 1 to {Dataset.Files} files of the dataset (default 1): file_0001.json.gz ... in <directory> (default: <SimdJsonDataDir>/bluesky),");
        Console.Error.WriteLine("  downloaded first when missing (about 135 MB each)");
        Console.Error.WriteLine("  --query runs one of JSONBench's five queries on the documents; --zlib-ng decompresses with .NET's zlib-ng");
        Console.Error.WriteLine("  diagnostics: --no-parse (decompress and split only), --in-memory (parse one file from memory, one core)");
        return 2;
    }

    /// <summary>The SimdJsonDataDir MSBuild property: artifacts/data at the root of the repository by default.</summary>
    private static string DataDirectory() =>
        typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "SimdJsonDataDir").Value!;
}

/// <summary>
/// JSONBench's Bluesky dataset: <see cref="Files"/> files of one million documents each, from the bucket JSONBench
/// downloads (https://github.com/ClickHouse/ClickBench/blob/main/json/download-data).
/// </summary>
internal static class Dataset
{
    public const int Files = 1000;

    private const string Url = "https://clickhouse-public-datasets.s3.eu-central-1.amazonaws.com/bluesky/";

    /// <summary>The paths of the first <paramref name="count"/> files in <paramref name="directory"/>.</summary>
    public static string[] FirstFiles(string directory, int count) =>
        Enumerable.Range(1, count).Select(i => Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"file_{i:D4}.json.gz"))).ToArray();

    /// <summary>
    /// Downloads the files of <paramref name="paths"/> that do not exist, four at a time. A file is written as .part and
    /// renamed once complete, so that an interrupted download is never read. Returns whether anything was downloaded.
    /// </summary>
    public static bool DownloadMissing(string[] paths)
    {
        string[] missing = paths.Where(p => !File.Exists(p)).ToArray();
        if (missing.Length == 0)
        {
            return false;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(missing[0])!);
        Console.Error.WriteLine($"downloading {missing.Length} file(s) of the dataset (about 135 MB each) into {Path.GetDirectoryName(missing[0])}");
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        Parallel.ForEach(missing, new ParallelOptions { MaxDegreeOfParallelism = 4 }, path =>
        {
            string name = Path.GetFileName(path);
            string part = path + ".part";
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    using (HttpResponseMessage response = client.Send(new HttpRequestMessage(HttpMethod.Get, new Uri(Url + name)), HttpCompletionOption.ResponseHeadersRead))
                    {
                        response.EnsureSuccessStatusCode();
                        using Stream body = response.Content.ReadAsStream();
                        using FileStream file = File.Create(part);
                        body.CopyTo(file, 1 << 20);
                        if (response.Content.Headers.ContentLength is long length && file.Length != length)
                        {
                            throw new IOException($"{name}: {file.Length} of {length} bytes");
                        }
                    }
                    File.Move(part, path, overwrite: true);
                    Console.Error.WriteLine($"  {name}");
                    return;
                }
                catch (Exception e) when (attempt < 5 && e is HttpRequestException or IOException or TaskCanceledException)
                {
                    Console.Error.WriteLine($"  {name}: {e.Message}, again");
                    Thread.Sleep(2000 * attempt);
                }
            }
        });
        return true;
    }
}

/// <summary>Bytes read and documents parsed, per worker and in total.</summary>
internal sealed class Counts
{
    /// <summary>Error slot for a document that parses but whose root is not an object: after the codes of SimdJsonError.</summary>
    public static readonly int NotAnObject = Enum.GetValues<SimdJsonError>().Length;

    public long CompressedBytes;
    public long UncompressedBytes;
    public long Lines;
    public long Valid;
    public readonly long[] Errors = new long[NotAnObject + 1];

    public void Add(Counts other)
    {
        CompressedBytes += other.CompressedBytes;
        UncompressedBytes += other.UncompressedBytes;
        Lines += other.Lines;
        Valid += other.Valid;
        for (int i = 0; i < Errors.Length; i++)
        {
            Errors[i] += other.Errors[i];
        }
    }
}

/// <summary>A run of complete lines handed from the thread that decompressed it to an idle thread.</summary>
internal readonly record struct Chunk(byte[] Buffer, int Length);

/// <summary>
/// Spreads the files over the worker threads. Each thread claims a file, decompresses it in chunks of 4 MiB and parses
/// the complete lines of each chunk while they are in its cache. A thread that finds no file left to claim parses the
/// chunks that the others hand over: a decompressing thread hands a chunk over (instead of parsing it) while idle threads
/// wait for one. Fewer files than threads (and the last files of a large load) are then decompressed by some threads and
/// parsed by the others.
/// </summary>
internal sealed class Pipeline(string[] files, int threads)
{
    public static bool Share { get; set; } = true;

    private readonly ConcurrentQueue<Chunk> _chunks = new();
    private readonly ConcurrentQueue<byte[]> _free = new();
    private readonly SemaphoreSlim _ready = new(0);
    private int _next = -1;          // last file index claimed
    private int _decompressing;      // threads that may still hand over a chunk
    private int _idle;               // threads waiting for chunks

    /// <summary>The workers of the last <see cref="Run"/>, with their counts and partial query results.</summary>
    public Worker[] Workers { get; private set; } = [];

    public Counts Run()
    {
        var workers = Workers = new Worker[threads];
        var running = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            Worker worker = workers[t] = new Worker(this);
            running[t] = new Thread(() => Work(worker));
            running[t].Start();
        }
        var total = new Counts();
        for (int t = 0; t < threads; t++)
        {
            running[t].Join();
            total.Add(workers[t].Counts);
        }
        return total;
    }

    private void Work(Worker worker)
    {
        while (true)
        {
            // Counted before the claim, so that no thread sees zero decompressing threads while a file is being started.
            Interlocked.Increment(ref _decompressing);
            int f = Interlocked.Increment(ref _next);
            if (f >= files.Length)
            {
                break;
            }
            worker.Load(files[f]);
            Interlocked.Decrement(ref _decompressing);
        }
        if (Interlocked.Decrement(ref _decompressing) == 0)
        {
            _ready.Release(threads);   // wake the idle threads: no chunk will come any more
        }

        // No file left: parse the chunks handed over. A chunk is queued before its thread stops counting as
        // decompressing, and that thread comes here too, so the queue is empty when the last thread leaves.
        Interlocked.Increment(ref _idle);
        while (true)
        {
            if (_chunks.TryDequeue(out Chunk chunk))
            {
                worker.ParseLines(chunk.Buffer.AsSpan(0, chunk.Length));
                _free.Enqueue(chunk.Buffer);
                continue;
            }
            if (Volatile.Read(ref _decompressing) == 0 && _chunks.IsEmpty)
            {
                break;
            }
            _ready.Wait(10);
        }
        Interlocked.Decrement(ref _idle);
    }

    /// <summary>Whether a decompressing thread should hand its next chunk over rather than parse it.</summary>
    public bool WantsChunk() => Share && Volatile.Read(ref _idle) > _chunks.Count;

    /// <summary>A buffer of at least <paramref name="length"/> bytes to decompress into, from the chunks already parsed.</summary>
    public byte[] Rent(int length) =>
        _free.TryDequeue(out byte[]? free) && free.Length >= length ? free : GC.AllocateUninitializedArray<byte>(length);

    /// <summary>
    /// Queues <paramref name="buffer"/>[0..<paramref name="length"/>) for an idle thread. The caller no longer touches the
    /// buffer: it goes back to the pool once parsed.
    /// </summary>
    public void HandOver(byte[] buffer, int length)
    {
        _chunks.Enqueue(new Chunk(buffer, length));
        _ready.Release();
    }
}

/// <summary>One per thread: a parser, a decompressor and a line buffer, reused for every file.</summary>
internal sealed class Worker(Pipeline pipeline)
{
    public static bool Parse { get; set; } = true;

    public static int ChunkSize { get; set; } = 4 << 20;

    /// <summary>The query to run on the documents, 1 to 5; 0 to count them only.</summary>
    public static int QueryNumber { get; set; }

    /// <summary>
    /// Decompress with .NET's zlib-ng (GZipDecoder on .NET 11, GZipStream on .NET 10) rather than ManagedCompressions.Zlib.
    /// </summary>
    public static bool ZlibNg { get; set; }

    private readonly SimdJsonParser _parser = new();
    private byte[] _buffer = new byte[ChunkSize];
    private readonly byte[] _input = new byte[1 << 20];
    private readonly ZlibStreamDecoder _decoder = new(ZlibFormat.Gzip);
#if NET11_0_OR_GREATER
    private readonly GZipDecoder? _zlibNg = ZlibNg ? new() : null;
#endif

    public Counts Counts { get; } = new();

    /// <summary>This thread's part of the query's result, merged with the others' at the end.</summary>
    public Query? Query { get; } = QueryNumber == 0 ? null : Query.Create(QueryNumber);

    public void Load(string path)
    {
#if !NET11_0_OR_GREATER
        if (ZlibNg)
        {
            LoadWithGZipStream(path);
            return;
        }
#endif
        // _buffer[0..filled) holds decompressed bytes: the complete lines are parsed (or handed over) as soon as they
        // arrive, and the partial last line is moved to the front. The decoder takes 1 MiB reads of the file.
        int filled = 0;
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
        Counts.CompressedBytes += RandomAccess.GetLength(handle);
        ResetDecoder();
        long fileOffset = 0;
        int inStart = 0, inEnd = 0;   // _input[inStart..inEnd) is compressed input not consumed yet
        while (true)
        {
            if (filled == _buffer.Length)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);   // a line longer than the buffer
            }
            OperationStatus status = Decompress(_input.AsSpan(inStart, inEnd - inStart), _buffer.AsSpan(filled), out int consumed, out int written);
            inStart += consumed;
            if (written > 0)
            {
                Counts.UncompressedBytes += written;
                filled = ParseCompleteLines(filled + written);
            }
            if (status == OperationStatus.Done || status == OperationStatus.NeedMoreData)
            {
                if (inStart == inEnd)
                {
                    inStart = 0;
                    inEnd = RandomAccess.Read(handle, _input, fileOffset);
                    fileOffset += inEnd;
                    if (inEnd == 0)
                    {
                        if (status == OperationStatus.NeedMoreData)
                        {
                            throw new InvalidDataException($"{path}: truncated gzip stream");
                        }
                        break;
                    }
                }
                if (status == OperationStatus.Done)
                {
                    ResetDecoder();   // another gzip member follows
                }
            }
            else if (status == OperationStatus.InvalidData)
            {
                throw new InvalidDataException($"{path}: invalid gzip data");
            }
        }
        ParseRest(filled);
    }

    private OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written)
    {
#if NET11_0_OR_GREATER
        if (_zlibNg is not null)
        {
            return _zlibNg.Decompress(source, destination, out consumed, out written);
        }
#endif
        return _decoder.Decompress(source, destination, out consumed, out written);
    }

    private void ResetDecoder()
    {
#if NET11_0_OR_GREATER
        if (_zlibNg is not null)
        {
            _zlibNg.Reset();
            return;
        }
#endif
        _decoder.Reset();
    }

#if !NET11_0_OR_GREATER
    /// <summary>.NET 10's zlib-ng, which has no span API: GZipStream over a FileStream.</summary>
    private void LoadWithGZipStream(string path)
    {
        int filled = 0;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        Counts.CompressedBytes += file.Length;
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        while (true)
        {
            if (filled == _buffer.Length)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);   // a line longer than the buffer
            }
            int read = gzip.Read(_buffer, filled, _buffer.Length - filled);
            if (read == 0)
            {
                break;
            }
            Counts.UncompressedBytes += read;
            filled = ParseCompleteLines(filled + read);
        }
        ParseRest(filled);
    }
#endif

    /// <summary>The end of a file: the lines of the last partial chunk, then a last line without a newline, if any.</summary>
    private void ParseRest(int filled)
    {
        int end = _buffer.AsSpan(0, filled).LastIndexOf((byte)'\n') + 1;
        ParseLines(_buffer.AsSpan(0, end));
        if (end < filled)
        {
            ParseLine(_buffer.AsSpan(end, filled - end));
        }
    }

    /// <summary>
    /// With <c>_buffer[0..filled)</c> decompressed: once the buffer is full, parses (or hands over) its complete lines and
    /// moves the partial last line to the front. Returns the number of bytes left in the buffer.
    /// </summary>
    private int ParseCompleteLines(int filled)
    {
        if (filled < _buffer.Length)
        {
            return filled;   // only full chunks are processed: a handed-over chunk is then worth the handover
        }
        int end = _buffer.AsSpan(0, filled).LastIndexOf((byte)'\n') + 1;
        if (end == 0)
        {
            return filled;   // a line longer than the buffer: Load grows it
        }
        if (pipeline.WantsChunk())
        {
            // The partial last line is copied out before the handover: once queued, the buffer belongs to the pool.
            byte[] next = pipeline.Rent(_buffer.Length);
            _buffer.AsSpan(end, filled - end).CopyTo(next);
            pipeline.HandOver(_buffer, end);
            _buffer = next;
        }
        else
        {
            ParseLines(_buffer.AsSpan(0, end));
            _buffer.AsSpan(end, filled - end).CopyTo(_buffer);
        }
        return filled - end;
    }

    /// <summary>Parses newline-terminated lines.</summary>
    public void ParseLines(ReadOnlySpan<byte> lines)
    {
        while (!lines.IsEmpty)
        {
            int newline = lines.IndexOf((byte)'\n');
            ParseLine(lines[..newline]);
            lines = lines[(newline + 1)..];
        }
    }

    private void ParseLine(ReadOnlySpan<byte> line)
    {
        if (line.IndexOfAnyExcept(" \t\r"u8) < 0)
        {
            return;   // blank line
        }
        Counts.Lines++;
        if (!Parse)
        {
            return;
        }
        SimdJsonError error = _parser.TryParse(line, out SimdJsonElement root);
        bool valid = false;
        if (error != SimdJsonError.None)
        {
            Counts.Errors[(int)error]++;
        }
        else if (root.ValueKind != SimdJsonValueKind.Object)
        {
            Counts.Errors[Counts.NotAnObject]++;
        }
        else
        {
            Counts.Valid++;
            valid = true;
            Query?.Add(root);
        }
        if (CrossCheck)
        {
            CheckWithSystemTextJson(line, valid, error);
        }
    }

    /// <summary>Validates every line with System.Text.Json as well and reports the lines where the two disagree.</summary>
    public static bool CrossCheck { get; set; }

    private static int s_disagreements;

    public static int Disagreements => s_disagreements;

    private static void CheckWithSystemTextJson(ReadOnlySpan<byte> line, bool valid, SimdJsonError error)
    {
        bool stjValid;
        string stjError = "";
        try
        {
            var reader = new Utf8JsonReader(line, new JsonReaderOptions { MaxDepth = SimdJsonParser.DefaultMaxDepth });
            stjValid = reader.Read() && reader.TokenType == JsonTokenType.StartObject;
            while (reader.Read())
            {
            }
        }
        catch (JsonException e)
        {
            stjValid = false;
            stjError = e.Message;
        }
        if (stjValid != valid && Interlocked.Increment(ref s_disagreements) <= 10)
        {
            string text = Encoding.UTF8.GetString(line[..Math.Min(line.Length, 300)]);
            Console.Error.WriteLine($"disagreement: SimdJson {(valid ? "valid" : error.ToString())}, System.Text.Json {(stjValid ? "valid" : stjError)}, {line.Length} bytes: {text}");
        }
    }
}
