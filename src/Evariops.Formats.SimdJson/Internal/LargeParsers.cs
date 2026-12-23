namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// The parsers of large documents, kept for reuse by any thread within a budget for all of them together. The last one
/// put back is the first one taken, so that no more parsers grow than work at the same time.
/// </summary>
/// <remarks>The lock is held for a few instructions, next to the microseconds that such a document takes.</remarks>
internal sealed class LargeParsers(long maxRetainedBytes)
{
    private readonly Lock _lock = new();
    private readonly Stack<SimdJsonParser> _parsers = new();
    private long _retainedBytes;

    /// <summary>What the parsers kept hold, all together.</summary>
    public long RetainedBytes
    {
        get
        {
            lock (_lock)
            {
                return _retainedBytes;
            }
        }
    }

    /// <summary>A parser, or <c>null</c> when none is left.</summary>
    public SimdJsonParser? Take()
    {
        lock (_lock)
        {
            if (!_parsers.TryPop(out SimdJsonParser? parser))
            {
                return null;
            }
            _retainedBytes -= parser.RetainedBytes;
            return parser;
        }
    }

    /// <summary>Keeps a parser if it fits in what is left of the budget, or drops it.</summary>
    public void Put(SimdJsonParser parser)
    {
        long bytes = parser.RetainedBytes;
        lock (_lock)
        {
            if (_retainedBytes + bytes <= maxRetainedBytes)
            {
                _retainedBytes += bytes;
                _parsers.Push(parser);
            }
        }
    }
}
