using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using ManagedCompressions.Lz4;
using ManagedCompressions.Zlib;
using ManagedCompressions.Zstd;
using Microsoft.Win32.SafeHandles;

namespace Evariops.Formats.SimdJson.CompressedNdjson;

/// <summary>
/// D. Lemire's "Parsing compressed JSON at 40 GB/s" (https://lemire.me/blog/2026/10/01/parsing-compressed-json-at-40-gb-s/)
/// with SimdJson and ManagedCompressions: the demo's three readers (gz_stream_demo.cpp in
/// https://github.com/simdjson/simdjson_compressed_demo) and its options, on the data of <see cref="MakeData"/>.
/// </summary>
/// <remarks>
/// <code>
/// make-data data.ndjson.zst 5000000          the data (also .gz, .lz4, .ndjson)
/// run data.ndjson.gz [chunk]                 gzip, one thread
/// run --threads N data.ndjson.gz [chunk]     gzip: this thread decompresses, N threads parse
/// run --threads N data.ndjson.zst            zstd or lz4 frames: N threads decompress and parse whole frames
/// run --raw --threads N data.ndjson [chunk]  uncompressed file: N threads read and parse slices
/// run --decompress-only ...                  decompression alone
/// run --parse-only ...                       no query: parsing alone
/// run --lines ...                            the lines parsed one by one (TryParse) rather than with ParseMany
/// run --repeat N ...                         N runs in the same process (the first one includes the JIT's work)
/// run --read ...                             zstd or lz4: the file read into memory rather than mapped
/// run --raw --map --threads N ...            uncompressed: the slices parsed where the file is mapped, not read
/// run --in-memory ...                        the file (any format) loaded before the clock starts: our code alone
/// run --gc ...                               garbage collections allowed during a run
/// run --zlib-ng ...                          gzip: .NET's zlib-ng rather than ManagedCompressions.Zlib
/// run                                        without a file: &lt;SimdJsonDataDir&gt;/lemire/data.ndjson.zst (data.ndjson with --raw)
/// </code>
/// A file to run on that does not exist is written first, as make-data writes it with its defaults (1,000,000 records).
/// The time runs from the opening of the file to the last document, as in the demo (with --in-memory, from the start
/// of the decoding); the throughput is in MB (10^6 bytes) of decompressed NDJSON per second.
/// </remarks>
internal static class Program
{
    /// <summary>Whether each run is a no-GC region (see Main); --gc turns it off.</summary>
    private static bool NoGcRegion = true;

    /// <summary>Allocation allowed in a no-GC region: the file and about 4 MB per thread.</summary>
    private const long NoGcBytes = 1L << 30;

    /// <summary>The SimdJsonDataDir MSBuild property: artifacts/data at the root of the repository by default.</summary>
    private static string DataDirectory() =>
        typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "SimdJsonDataDir").Value!;

    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "make-data")
        {
            return MakeData.Run(args[1..]);
        }
        if (args.Length > 0 && args[0] == "run")
        {
            args = args[1..];
        }

        bool raw = false, decompressOnly = false;
        string? path = null;
        int chunk = 0, threads = 0, repeat = 1;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--raw":
                    raw = true;
                    break;
                case "--lines":
                    LineParser.OneByOne = true;
                    break;
                case "--read":
                    FrameReader.Read = true;
                    break;
                case "--in-memory":
                    Input.InMemory = true;
                    break;
                case "--map":
                    RawReader.Map = true;
                    break;
                case "--gc":
                    NoGcRegion = false;
                    break;
                case "--parse-only":
                    LineParser.Query = false;
                    break;
                case "--decompress-only":
                    decompressOnly = true;
                    break;
                case "--zlib-ng":
                    GzipSource.ZlibNg = true;
                    break;
                case "--repeat" when i + 1 < args.Length:
                    repeat = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--threads" when i + 1 < args.Length:
                    threads = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                default:
                    if (path is null)
                    {
                        path = args[i];
                    }
                    else
                    {
                        chunk = int.Parse(args[i], CultureInfo.InvariantCulture);
                    }
                    break;
            }
        }
        if (path is not null && path.StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("usage: run [--raw [--map]|--decompress-only|--parse-only] [--in-memory] [--lines] [--threads N] [--repeat N] [--read] [--gc] [--zlib-ng] [file [chunk bytes]]");
            Console.Error.WriteLine("       make-data out.{ndjson,gz,zst,lz4} [records] [frame bytes]");
            return 2;
        }
        path ??= Path.Combine(DataDirectory(), "lemire", raw ? "data.ndjson" : "data.ndjson.zst");
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"{path} does not exist: written first (make-data, 1,000,000 records)");
            int status = MakeData.Run([path]);
            if (status != 0)
            {
                return status;
            }
        }
        if (chunk == 0)
        {
            chunk = threads > 0 && raw ? 1 << 16 : 1 << 20;
        }

        bool frames = false;
        if (!raw)
        {
            Span<byte> magic = stackalloc byte[4];
            using (FileStream probe = File.OpenRead(path))
            {
                probe.ReadAtLeast(magic, 4, throwOnEndOfStream: false);
            }
            uint m = BinaryPrimitives.ReadUInt32LittleEndian(magic);
            frames = m is Frames.ZstdMagic or Frames.Lz4Magic;
            if (frames && threads == 0)
            {
                threads = 1;
            }
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $".NET {Environment.Version}, {(System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported ? "JIT" : "Native AOT")}, " +
            $"Vector512 {System.Runtime.Intrinsics.Vector512.IsHardwareAccelerated}, AVX-512 VBMI2 {System.Runtime.Intrinsics.X86.Avx512Vbmi2.IsSupported}, " +
            $"Vector256 {System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated}, server GC {System.Runtime.GCSettings.IsServerGC}"));
        if (Input.InMemory)
        {
            Input.Load(path);
        }
        if (frames || (raw && (threads > 0 || Input.InMemory)))
        {
            Workers.Prepare(Math.Max(threads, 1));
        }
        for (int run = 0; run < repeat; run++)
        {
            // No garbage collection during a run (as with malloc in C++): the buffers of the threads (an output buffer
            // per thread, the parser's buffers) and of the file come from the large object heap, whose budget would
            // otherwise start a full collection that stops every thread.
            bool noGc = NoGcRegion && GC.TryStartNoGCRegion(NoGcBytes, NoGcBytes - (16 << 20), disallowFullBlockingGC: true);
            long start = Stopwatch.GetTimestamp();
            Stats stats;
            if (frames)
            {
                stats = FrameReader.Run(path, threads, decompressOnly);
            }
            else if (raw)
            {
                stats = threads > 0 || Input.InMemory ? RawReader.RunSlices(path, Math.Max(threads, 1), chunk) : RawReader.RunSequential(path, chunk);
            }
            else
            {
                stats = GzipReader.Run(path, threads, chunk, decompressOnly);
            }
            double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
            if (noGc && GCSettings.LatencyMode == GCLatencyMode.NoGCRegion)
            {
                GC.EndNoGCRegion();
            }

            if (!decompressOnly && run == 0)
            {
                Console.WriteLine(stats.Result);
            }
            double sinceStart = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{stats.Documents} documents, {stats.Bytes / 1e6:F1} MB decompressed, {stats.Chunks} chunks, {Math.Max(threads, 1)} threads, " +
                $"{seconds * 1e3:F2} ms ({stats.Bytes / 1e6 / seconds:F0} MB/s); {sinceStart * 1e3:F0} ms since the process started; " +
                $"GCs {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}, setup {FrameReader.SetupMs:F1} ms{(NoGcRegion && !noGc ? ", no GC region refused" : "")}"));
        }
        return 0;
    }
}

internal readonly record struct Stats(QueryResult Result, long Documents, long Bytes, long Chunks)
{
    public static Stats Sum(IEnumerable<LineParser> parsers)
    {
        var result = new QueryResult();
        long documents = 0, bytes = 0, chunks = 0;
        foreach (LineParser p in parsers)
        {
            result.Add(p.Result);
            documents += p.Documents;
            bytes += p.Bytes;
            chunks += p.Chunks;
        }
        return new Stats(result, documents, bytes, chunks);
    }
}

/// <summary>
/// Runs <paramref name="body"/> on <c>threads</c> worker threads and waits for them. The workers are created at the first
/// call, before its clock starts, and kept for the next runs of the process.
/// </summary>
/// <remarks>
/// A new thread per worker and per run, as the demo does with <c>std::thread</c>, costs .NET far more: each
/// <see cref="Thread.Start()"/> waits until the new thread runs, and once the first workers fill the cores the main thread
/// waits its turn for each of the next ones. The last of 32 threads started 6 to 12 ms into a run of 29 ms. Woken together
/// through one shared event, they queue up on its lock, with the same effect; each worker has its own.
/// </remarks>
internal static class Workers
{
    private static Worker[] s_workers = [];

    /// <summary>Creates the workers ahead of <see cref="Run"/>, so that its time does not include their start.</summary>
    public static void Prepare(int threads)
    {
        if (s_workers.Length == threads)
        {
            return;
        }
        foreach (Worker worker in s_workers)
        {
            worker.Stop();
        }
        s_workers = new Worker[threads];
        for (int t = 0; t < threads; t++)
        {
            s_workers[t] = new Worker(t);
        }
    }

    public static void Run(int threads, Action<int> body)
    {
        Prepare(threads);
        foreach (Worker worker in s_workers)
        {
            worker.Begin(body);
        }
        Exception? failure = null;
        foreach (Worker worker in s_workers)
        {
            failure ??= worker.End();
        }
        if (failure is not null)
        {
            throw new AggregateException(failure);
        }
    }

    private sealed class Worker
    {
        private readonly int _index;
        private readonly ManualResetEventSlim _start = new(false);
        private readonly ManualResetEventSlim _done = new(false);
        private Action<int>? _body;
        private Exception? _failure;
        private bool _stop;

        public Worker(int index)
        {
            _index = index;
            new Thread(Loop) { IsBackground = true, Name = $"worker {index}" }.Start();
        }

        public void Begin(Action<int> body)
        {
            _body = body;
            _failure = null;
            _done.Reset();
            _start.Set();
        }

        public Exception? End()
        {
            _done.Wait();
            return _failure;
        }

        public void Stop()
        {
            _stop = true;
            _start.Set();
        }

        private void Loop()
        {
            while (true)
            {
                _start.Wait();
                _start.Reset();
                if (_stop)
                {
                    return;
                }
                try
                {
                    _body!(_index);
                }
                catch (Exception e)
                {
                    _failure = e;
                }
                _done.Set();
            }
        }
    }
}

/// <summary>Finds the frames of a file made of zstd and lz4 frames (the demo's frame_cursor), without decoding them.</summary>
internal static class Frames
{
    public const uint ZstdMagic = 0xFD2FB528;
    public const uint Lz4Magic = 0x184D2204;

    private static bool IsSkippable(uint magic) => (magic & 0xFFFFFFF0) == 0x184D2A50;

    /// <summary>
    /// The frame at <paramref name="position"/>, skippable frames skipped: false at the end of the data. Throws on a
    /// malformed or truncated frame.
    /// </summary>
    public static bool TryNext(ReadOnlySpan<byte> data, ref int position, out int start, out int length, out bool zstd)
    {
        while (position < data.Length)
        {
            ReadOnlySpan<byte> rest = data[position..];
            if (rest.Length < 4)
            {
                throw new InvalidDataException("truncated frame");
            }
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(rest);
            if (IsSkippable(magic))
            {
                if (rest.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(rest[4..]) > (uint)(rest.Length - 8))
                {
                    throw new InvalidDataException("truncated skippable frame");
                }
                position += 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(rest[4..]);
                continue;
            }
            zstd = magic == ZstdMagic;
            length = zstd ? ZstdFrameLength(rest) : magic == Lz4Magic ? Lz4FrameLength(rest) : throw new InvalidDataException("not a zstd or lz4 frame");
            if (length == 0)
            {
                throw new InvalidDataException("malformed or truncated frame");
            }
            start = position;
            position += length;
            return true;
        }
        start = length = 0;
        zstd = false;
        return false;
    }

    /// <summary>The length of the zstd frame <paramref name="s"/> starts with, from its block headers (ZSTD_findFrameCompressedSize); 0 if malformed.</summary>
    private static int ZstdFrameLength(ReadOnlySpan<byte> s)
    {
        if (s.Length < 5)
        {
            return 0;
        }
        int descriptor = s[4];
        if ((descriptor & 0x08) != 0)
        {
            return 0;   // reserved bit
        }
        bool singleSegment = (descriptor & 0x20) != 0;
        int position = 5 + (singleSegment ? 0 : 1)
            + (descriptor & 3) switch { 0 => 0, 1 => 1, 2 => 2, _ => 4 }
            + (descriptor >> 6) switch { 0 => singleSegment ? 1 : 0, 1 => 2, 2 => 4, _ => 8 };
        while (true)
        {
            if (position + 3 > s.Length)
            {
                return 0;
            }
            int header = s[position] | s[position + 1] << 8 | s[position + 2] << 16;
            position += 3;
            int size = header >> 3;
            switch ((header >> 1) & 3)
            {
                case 0:
                case 2:
                    position += size;
                    break;
                case 1:
                    position += 1;
                    break;
                default:
                    return 0;
            }
            if ((header & 1) != 0)
            {
                break;
            }
        }
        if ((descriptor & 0x04) != 0)
        {
            position += 4;
        }
        return position <= s.Length ? position : 0;
    }

    /// <summary>The length of the lz4 frame <paramref name="s"/> starts with, from its block headers; 0 if malformed.</summary>
    private static int Lz4FrameLength(ReadOnlySpan<byte> s)
    {
        if (s.Length < 7)
        {
            return 0;
        }
        int flags = s[4];
        if (flags >> 6 != 1)
        {
            return 0;   // version
        }
        bool blockChecksum = (flags & 0x10) != 0, contentChecksum = (flags & 0x04) != 0;
        long position = 6 + ((flags & 0x08) != 0 ? 8 : 0) + ((flags & 0x01) != 0 ? 4 : 0) + 1;
        while (true)
        {
            if (position + 4 > s.Length)
            {
                return 0;
            }
            uint block = BinaryPrimitives.ReadUInt32LittleEndian(s[(int)position..]);
            position += 4;
            if (block == 0)
            {
                break;   // end mark
            }
            position += (block & 0x7FFFFFFF) + (blockChecksum ? 4 : 0);
        }
        position += contentChecksum ? 4 : 0;
        return position <= s.Length ? (int)position : 0;
    }
}

/// <summary>
/// zstd and lz4 frames (the demo's for_each_ndjson_document_in_frames): the threads take the frames one at a time;
/// each decompresses a frame into its own buffer and parses it. The compressed file is mapped into memory, as in the
/// demo (--read: the threads first read it into an array, a slice each).
/// </summary>
internal static class FrameReader
{
    /// <summary>Whether the file is read into memory rather than mapped.</summary>
    public static bool Read { get; set; }

    /// <summary>Milliseconds from the start of the last run to the moment the threads start on the frames.</summary>
    public static double SetupMs { get; private set; }

    public static Stats Run(string path, int threads, bool decompressOnly)
    {
        long started = Stopwatch.GetTimestamp();
        bool inMemory = Input.InMemory;
        using SafeFileHandle? handle = inMemory ? null : File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        int length = inMemory ? Input.File.Length : checked((int)RandomAccess.GetLength(handle!));
        using MappedFile? mapped = inMemory || Read ? null : new MappedFile(handle!, length);
        ReadOnlyMemory<byte> data = inMemory ? Input.File : mapped?.Memory ?? GC.AllocateUninitializedArray<byte>(length);
        var parsers = new LineParser[threads];
        using var loaded = new Barrier(threads);
        var cursorLock = new Lock();
        int cursor = 0;

        Workers.Run(threads, t =>
        {
            var parser = parsers[t] = new LineParser();
            if (handle is not null && mapped is null)
            {
                // Each thread reads its slice of the file, then all of them decode.
                long slice = (length / threads + 0xFFFF) & ~0xFFFFL;
                long from = Math.Min(length, t * slice), to = Math.Min(length, from + slice);
                Span<byte> mine = MemoryMarshal.AsMemory(data).Span[(int)from..(int)to];
                while (!mine.IsEmpty)
                {
                    int read = RandomAccess.Read(handle, mine, from);
                    mine = mine[read..];
                    from += read;
                }
                loaded.SignalAndWait();
            }
            if (t == 0)
            {
                SetupMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }

            var zstd = new ZstdDecompressor();
            var lz4 = new Lz4FrameDecoder();
            byte[] output = [];
            while (true)
            {
                int start, frameLength;
                bool isZstd;
                lock (cursorLock)
                {
                    if (!Frames.TryNext(data.Span, ref cursor, out start, out frameLength, out isZstd))
                    {
                        break;
                    }
                }
                ReadOnlySpan<byte> frame = data.Span.Slice(start, frameLength);
                ulong size;
                if (isZstd)
                {
                    if (!ZstdDecompressor.TryGetFrameContentSize(frame, out size))
                    {
                        throw new InvalidDataException("a zstd frame without its content size");
                    }
                }
                else if (!Lz4Frame.TryGetFrameInfo(frame, out Lz4FrameInfo info) || info.ContentSize is not ulong lz4Size)
                {
                    throw new InvalidDataException("an lz4 frame without its content size");
                }
                else
                {
                    size = lz4Size;
                }
                if (output.Length < (long)size)
                {
                    output = GC.AllocateUninitializedArray<byte>(checked((int)size));
                }
                int written;
                OperationStatus status = isZstd
                    ? zstd.Decompress(frame, output.AsSpan(0, (int)size), out _, out written)
                    : lz4.Decompress(frame, output.AsSpan(0, (int)size), out _, out written);
                if (status != OperationStatus.Done || written != (int)size)
                {
                    throw new InvalidDataException($"frame at {start}: {status}");
                }
                // No line spans two frames: every frame but the last ends with a newline.
                if (written > 0 && output[written - 1] != (byte)'\n' && start + frameLength < length)
                {
                    throw new InvalidDataException($"frame at {start} does not end with a newline");
                }
                if (decompressOnly)
                {
                    parser.Bytes += written;
                    parser.Chunks++;
                }
                else
                {
                    parser.ParseLines(output.AsSpan(0, written));
                }
            }
        });
        return Stats.Sum(parsers);
    }
}

/// <summary>A read-only mapping of a whole file (at most 2 GiB), exposed as memory.</summary>
internal sealed unsafe class MappedFile : MemoryManager<byte>
{
    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte* _pointer;
    private readonly int _length;

    public MappedFile(SafeFileHandle handle, int length)
    {
        _length = length;
        _file = MemoryMappedFile.CreateFromFile(handle, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        _view = _file.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
        byte* pointer = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        _pointer = pointer + _view.PointerOffset;
    }

    public override Span<byte> GetSpan() => new(_pointer, _length);

    public override MemoryHandle Pin(int elementIndex = 0) => new(_pointer + elementIndex);

    public override void Unpin()
    {
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
            _file.Dispose();
        }
    }
}

/// <summary>An uncompressed file (the demo's for_each_ndjson_document_in_file and its single-threaded reader).</summary>
internal static class RawReader
{
    /// <summary>Whether the threads parse their slices where the file is mapped rather than read them (as the demo).</summary>
    public static bool Map { get; set; }

    /// <summary>One thread: reads chunks, parses their complete lines and moves the partial last line to the front.</summary>
    public static Stats RunSequential(string path, int chunk)
    {
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
        var parser = new LineParser();
        byte[] buffer = new byte[chunk];
        int filled = 0;
        long offset = 0;
        while (true)
        {
            if (filled == buffer.Length)
            {
                Array.Resize(ref buffer, buffer.Length * 2);
            }
            int read = RandomAccess.Read(handle, buffer.AsSpan(filled), offset);
            if (read == 0)
            {
                break;
            }
            offset += read;
            filled += read;
            int end = buffer.AsSpan(0, filled).LastIndexOf((byte)'\n') + 1;
            parser.ParseLines(buffer.AsSpan(0, end));
            buffer.AsSpan(end, filled - end).CopyTo(buffer);
            filled -= end;
        }
        parser.ParseLines(buffer.AsSpan(0, filled));
        return Stats.Sum([parser]);
    }

    /// <summary>
    /// Threads take slices of <paramref name="chunk"/> bytes from a counter. Slice k starts after the first newline at
    /// or after k * chunk - 1 and ends where slice k + 1 starts, so that each thread finds its bounds on its own.
    /// </summary>
    public static Stats RunSlices(string path, int threads, int chunk)
    {
        bool inMemory = Input.InMemory;
        using SafeFileHandle? handle = inMemory ? null : File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = inMemory ? Input.File.Length : RandomAccess.GetLength(handle!);
        long slices = (length + chunk - 1) / chunk;
        long next = -1;
        var parsers = new LineParser[threads];
        if (inMemory || Map)
        {
            // The same slices, parsed in place: in the file loaded before the clock starts, or where it is mapped.
            using MappedFile? mapped = inMemory ? null : new MappedFile(handle!, checked((int)length));
            ReadOnlyMemory<byte> memory = mapped?.Memory ?? Input.File;
            Workers.Run(threads, t =>
            {
                var parser = parsers[t] = new LineParser();
                ReadOnlySpan<byte> file = memory.Span;
                long k;
                while ((k = Interlocked.Increment(ref next)) < slices)
                {
                    int start = k == 0 ? 0 : AfterNewlineOrEnd(file, (int)(k * chunk - 1));
                    int end = AfterNewlineOrEnd(file, (int)Math.Min(length, (k + 1) * chunk - 1));
                    if (start < end)
                    {
                        parser.ParseLines(file[start..end]);
                    }
                }
            });
            return Stats.Sum(parsers);
        }
        Workers.Run(threads, t =>
        {
            var parser = parsers[t] = new LineParser();
            // The slice and a little more, where its last line ends (as the demo: chunk + chunk / 16 + 1 bytes); a longer
            // last line grows the buffer.
            byte[] buffer = new byte[chunk + chunk / 16 + 1];
            long k;
            while ((k = Interlocked.Increment(ref next)) < slices)
            {
                // Read from k * chunk - 1, so that the newline that ends the previous slice is in the buffer.
                long from = Math.Max(0, k * chunk - 1);
                int filled = Fill(handle!, buffer, 0, from, length);
                int start = k == 0 ? 0 : IndexAfterNewline(buffer.AsSpan(0, filled), 0);
                if (start < 0)
                {
                    continue;   // a line spans the whole slice: an earlier slice parses it
                }
                // The end: after the first newline at or after (k + 1) * chunk - 1, read further if needed.
                int endFrom = (int)((k + 1) * chunk - 1 - from);
                int end;
                while ((end = endFrom < filled ? IndexAfterNewline(buffer.AsSpan(0, filled), endFrom) : -1) < 0)
                {
                    if (from + filled >= length)
                    {
                        end = filled;
                        break;
                    }
                    if (filled == buffer.Length)
                    {
                        Array.Resize(ref buffer, buffer.Length * 2);
                    }
                    filled = Fill(handle!, buffer, filled, from, length);
                }
                if (start < end)
                {
                    parser.ParseLines(buffer.AsSpan(start, end - start));
                }
            }
        });
        return Stats.Sum(parsers);
    }

    /// <summary>Reads into buffer[filled..] from file offset from + filled, up to the buffer or the file's end.</summary>
    private static int Fill(SafeFileHandle handle, byte[] buffer, int filled, long from, long length)
    {
        while (filled < buffer.Length && from + filled < length)
        {
            int read = RandomAccess.Read(handle, buffer.AsSpan(filled), from + filled);
            if (read == 0)
            {
                break;
            }
            filled += read;
        }
        return filled;
    }

    private static int IndexAfterNewline(ReadOnlySpan<byte> buffer, int from)
    {
        int newline = buffer[from..].IndexOf((byte)'\n');
        return newline < 0 ? -1 : from + newline + 1;
    }

    /// <summary>The index after the first newline at or after <paramref name="from"/>, or the end of <paramref name="file"/>.</summary>
    private static int AfterNewlineOrEnd(ReadOnlySpan<byte> file, int from)
    {
        int found = from < file.Length ? IndexAfterNewline(file, from) : -1;
        return found < 0 ? file.Length : found;
    }
}

/// <summary>
/// A gzip stream (the demo's gzip_reader with for_each_ndjson_document and for_each_ndjson_document_parallel): one
/// thread decompresses; with threads, it hands chunks of complete lines to the parsing threads through a bounded
/// queue (2 * threads + 2 buffers, as the demo).
/// </summary>
internal static class GzipReader
{
    public static Stats Run(string path, int threads, int chunk, bool decompressOnly)
    {
        using var source = new GzipSource(path);
        if (decompressOnly)
        {
            byte[] buffer = new byte[chunk];
            long bytes = 0, chunks = 0;
            int read;
            while ((read = source.Read(buffer)) > 0)
            {
                bytes += read;
                chunks++;
            }
            return new Stats(default, 0, bytes, chunks);
        }
        if (threads == 0)
        {
            var parser = new LineParser();
            byte[] buffer = new byte[chunk];
            int filled = 0;
            while (true)
            {
                if (filled == buffer.Length)
                {
                    Array.Resize(ref buffer, buffer.Length * 2);
                }
                int read = source.Read(buffer.AsSpan(filled));
                if (read == 0)
                {
                    break;
                }
                filled += read;
                int end = buffer.AsSpan(0, filled).LastIndexOf((byte)'\n') + 1;
                parser.ParseLines(buffer.AsSpan(0, end));
                buffer.AsSpan(end, filled - end).CopyTo(buffer);
                filled -= end;
            }
            parser.ParseLines(buffer.AsSpan(0, filled));
            return Stats.Sum([parser]);
        }

        using var free = new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>());
        using var full = new BlockingCollection<(byte[] Buffer, int Length)>(new ConcurrentQueue<(byte[], int)>());
        for (int i = 0; i < 2 * threads + 2; i++)
        {
            free.Add(new byte[chunk]);
        }
        var parsers = new LineParser[threads];
        var running = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            var parser = parsers[t] = new LineParser();
            running[t] = new Thread(() =>
            {
                foreach ((byte[] buffer, int length) in full.GetConsumingEnumerable())
                {
                    parser.ParseLines(buffer.AsSpan(0, length));
                    free.Add(buffer);
                }
            });
            running[t].Start();
        }

        // This thread decompresses: it fills a buffer, hands its complete lines over and starts the next buffer with
        // the partial last line.
        byte[] current = free.Take();
        int filledBytes = 0;
        while (true)
        {
            if (filledBytes == current.Length)
            {
                Array.Resize(ref current, current.Length * 2);   // a line longer than the buffer
            }
            int read = source.Read(current.AsSpan(filledBytes));
            if (read == 0)
            {
                break;
            }
            filledBytes += read;
            if (filledBytes < current.Length)
            {
                continue;
            }
            int end = current.AsSpan(0, filledBytes).LastIndexOf((byte)'\n') + 1;
            if (end == 0)
            {
                continue;
            }
            byte[] next = free.Take();
            if (next.Length < current.Length)
            {
                next = new byte[current.Length];
            }
            current.AsSpan(end, filledBytes - end).CopyTo(next);
            full.Add((current, end));
            filledBytes -= end;
            current = next;
        }
        full.Add((current, filledBytes));
        full.CompleteAdding();
        foreach (Thread thread in running)
        {
            thread.Join();
        }
        return Stats.Sum(parsers);
    }
}

/// <summary>The input file, loaded before the clock starts with --in-memory: the runs then measure the code alone.</summary>
internal static class Input
{
    public static bool InMemory { get; set; }

    public static byte[] File { get; private set; } = [];

    public static void Load(string path) => File = System.IO.File.ReadAllBytes(path);
}

/// <summary>
/// Decompresses a gzip file on 1 MiB reads, with ManagedCompressions.Zlib, or with --zlib-ng with .NET's zlib-ng:
/// GZipDecoder with .NET 11, GZipStream (which has no span API) with .NET 10.
/// </summary>
internal sealed class GzipSource : IDisposable
{
    public static bool ZlibNg { get; set; }

    private readonly SafeFileHandle? _handle;
    private readonly ZlibStreamDecoder? _decoder;
#if NET11_0_OR_GREATER
    private readonly GZipDecoder? _zlibNg;
#else
    private readonly GZipStream? _stream;
#endif
    private readonly byte[] _input = [];
    private long _offset;
    private int _start, _end;
    private bool _done;

    public GzipSource(string path)
    {
#if !NET11_0_OR_GREATER
        if (ZlibNg)
        {
            _stream = new GZipStream(
                Input.InMemory ? new MemoryStream(Input.File, writable: false)
                    : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan),
                CompressionMode.Decompress);
            return;
        }
#endif
        if (Input.InMemory)
        {
            _input = Input.File;   // the whole stream at once; no handle to read more from
            _end = _input.Length;
        }
        else
        {
            _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
            _input = new byte[1 << 20];
        }
#if NET11_0_OR_GREATER
        if (ZlibNg)
        {
            _zlibNg = new GZipDecoder();
            return;
        }
#endif
        _decoder = new ZlibStreamDecoder(ZlibFormat.Gzip);
    }

    /// <summary>Fills <paramref name="destination"/> unless the stream ends first; returns the bytes written.</summary>
    public int Read(Span<byte> destination)
    {
        int total = 0;
#if !NET11_0_OR_GREATER
        if (_stream is not null)
        {
            int read;
            while (total < destination.Length && (read = _stream.Read(destination[total..])) > 0)
            {
                total += read;
            }
            return total;
        }
#endif
        while (!_done && total < destination.Length)
        {
            OperationStatus status = Decompress(_input.AsSpan(_start, _end - _start), destination[total..], out int consumed, out int written);
            _start += consumed;
            total += written;
            if (status is OperationStatus.Done or OperationStatus.NeedMoreData)
            {
                if (_start == _end)
                {
                    _start = 0;
                    _end = _handle is null ? 0 : RandomAccess.Read(_handle, _input, _offset);
                    _offset += _end;
                    if (_end == 0)
                    {
                        if (status == OperationStatus.NeedMoreData)
                        {
                            throw new InvalidDataException("truncated gzip stream");
                        }
                        _done = true;
                    }
                }
                if (status == OperationStatus.Done && !_done)
                {
                    Reset();   // another gzip member follows
                }
            }
            else if (status == OperationStatus.InvalidData)
            {
                throw new InvalidDataException("invalid gzip data");
            }
        }
        return total;
    }

    private OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written)
    {
#if NET11_0_OR_GREATER
        if (_zlibNg is not null)
        {
            return _zlibNg.Decompress(source, destination, out consumed, out written);
        }
#endif
        return _decoder!.Decompress(source, destination, out consumed, out written);
    }

    private void Reset()
    {
#if NET11_0_OR_GREATER
        if (_zlibNg is not null)
        {
            _zlibNg.Reset();
            return;
        }
#endif
        _decoder!.Reset();
    }

    public void Dispose()
    {
#if NET11_0_OR_GREATER
        _zlibNg?.Dispose();
#else
        _stream?.Dispose();
#endif
        _handle?.Dispose();
    }
}
