namespace Evariops.Formats.SimdJson.AspNetCore.Internal;

/// <summary>
/// The parsers of the requests, kept for reuse by any thread within a budget for all of them: a parser keeps buffers of
/// about ten times the largest body it has read. A budget rather than a cap per parser keeps a few large parsers when
/// large bodies come often, and drops them when too many come at once.
/// </summary>
internal sealed class ParserPool(long maxRetainedBytes, int size)
{
    private readonly SimdJsonParser?[] _parsers = new SimdJsonParser?[size];
    private long _retainedBytes;

    /// <summary>The pool of the process: 128 MiB, two parsers per processor at most.</summary>
    public static ParserPool Shared { get; } = new(128 << 20, Environment.ProcessorCount * 2);

    /// <summary>What the parsers in the pool hold, all together.</summary>
    public long RetainedBytes => Volatile.Read(ref _retainedBytes);

    public SimdJsonParser Rent()
    {
        SimdJsonParser?[] parsers = _parsers;
        for (int i = 0; i < parsers.Length; i++)
        {
            SimdJsonParser? parser = parsers[i];
            if (parser is not null && Interlocked.CompareExchange(ref parsers[i], null, parser) == parser)
            {
                Interlocked.Add(ref _retainedBytes, -parser.RetainedBytes);
                return parser;
            }
        }
        return new SimdJsonParser();
    }

    public void Return(SimdJsonParser parser)
    {
        long bytes = parser.RetainedBytes;
        if (Interlocked.Add(ref _retainedBytes, bytes) <= maxRetainedBytes)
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
