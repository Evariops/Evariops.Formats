namespace Evariops.Formats.SimdJson.AspNetCore.Internal;

/// <summary>
/// The parsers of the requests, kept for reuse by any thread within a budget for all of them: a parser keeps buffers of
/// about ten times the largest body it has read. A budget rather than a cap per parser keeps a few large parsers when
/// large bodies come often, and drops them when too many come at once.
/// </summary>
internal sealed class ParserPool(long maxRetainedBytes, int size)
{
    private const int Stride = 16;   // 128 bytes: two slots in use never share a cache line, nor its neighbour

    // The first slot comes after a stride of its own: every access reads the array's length, which must not move with it.
    private readonly SimdJsonParser?[] _parsers = new SimdJsonParser?[(size + 1) * Stride];
    private long _maxRetainedBytes = maxRetainedBytes;
    private long _retainedBytes;

    /// <summary>The pool of the process: <see cref="SimdJsonRequestParsers"/> sets its budget; two parsers per processor at most.</summary>
    public static ParserPool Shared { get; } = new(128 << 20, Environment.ProcessorCount * 2);

    /// <summary>What the parsers in the pool may hold, all together. Lowered, it drops the parsers beyond it at once.</summary>
    public long MaxRetainedBytes
    {
        get => Volatile.Read(ref _maxRetainedBytes);
        set
        {
            Volatile.Write(ref _maxRetainedBytes, value);
            for (int i = 0; i < size && RetainedBytes > value; i++)
            {
                Take(Slot(i));
            }
        }
    }

    /// <summary>What the parsers in the pool hold, all together.</summary>
    public long RetainedBytes => Volatile.Read(ref _retainedBytes);

    public SimdJsonParser Rent()
    {
        int home = Home();
        for (int i = 0; i < size; i++)
        {
            if (Take(Slot(home + i)) is SimdJsonParser parser)
            {
                return parser;
            }
        }
        return new SimdJsonParser();
    }

    /// <summary>
    /// Where a search starts: the slot of the current processor, so that processors do not all fight for the first one.
    /// That is a hint and nothing more: a request returns its parser from whatever thread it ends on.
    /// </summary>
    private int Home() => (int)((uint)Thread.GetCurrentProcessorId() % (uint)size);

    /// <summary>The index of a slot, for a number below twice the size.</summary>
    private int Slot(int number) => ((number < size ? number : number - size) + 1) * Stride;

    private SimdJsonParser? Take(int i)
    {
        SimdJsonParser? parser = _parsers[i];
        if (parser is null || Interlocked.CompareExchange(ref _parsers[i], null, parser) != parser)
        {
            return null;
        }
        Interlocked.Add(ref _retainedBytes, -parser.RetainedBytes);
        return parser;
    }

    public void Return(SimdJsonParser parser)
    {
        long bytes = parser.RetainedBytes;
        if (Interlocked.Add(ref _retainedBytes, bytes) <= MaxRetainedBytes)
        {
            SimdJsonParser?[] parsers = _parsers;
            int home = Home();
            for (int i = 0; i < size; i++)
            {
                int slot = Slot(home + i);
                if (parsers[slot] is null && Interlocked.CompareExchange(ref parsers[slot], parser, null) is null)
                {
                    return;
                }
            }
        }
        Interlocked.Add(ref _retainedBytes, -bytes);
    }
}
