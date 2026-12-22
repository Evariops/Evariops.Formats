namespace Evariops.Formats.SimdJson.AspNetCore.Internal;

/// <summary>
/// The parsers of the requests, kept for reuse by any thread within a budget for all of them: a parser keeps buffers of
/// about ten times the largest body it has read. A budget rather than a cap per parser keeps a few large parsers when
/// large bodies come often, and drops them when too many come at once.
/// </summary>
internal sealed class ParserPool(long maxRetainedBytes, int size)
{
    private readonly SimdJsonParser?[] _parsers = new SimdJsonParser?[size];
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
            for (int i = 0; i < _parsers.Length && RetainedBytes > value; i++)
            {
                Take(i);
            }
        }
    }

    /// <summary>What the parsers in the pool hold, all together.</summary>
    public long RetainedBytes => Volatile.Read(ref _retainedBytes);

    public SimdJsonParser Rent()
    {
        for (int i = 0; i < _parsers.Length; i++)
        {
            if (Take(i) is SimdJsonParser parser)
            {
                return parser;
            }
        }
        return new SimdJsonParser();
    }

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
            for (int i = 0; i < parsers.Length; i++)
            {
                if (parsers[i] is null && Interlocked.CompareExchange(ref parsers[i], parser, null) is null)
                {
                    return;
                }
            }
        }
        Interlocked.Add(ref _retainedBytes, -bytes);
    }
}
