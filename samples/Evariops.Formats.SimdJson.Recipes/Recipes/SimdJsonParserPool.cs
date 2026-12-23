using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes;

/// <summary>
/// A few parsers kept for reuse by any thread, within a budget of memory for all of them. A parser keeps buffers of
/// about ten times the largest document it has read: the budget keeps a burst of large documents from staying in memory,
/// while a few large parsers can still be kept for the large documents that come often.
/// </summary>
/// <remarks>
/// Rent a parser for as long as you read what it parsed, then return it. Two parsers rented together give two documents
/// that are both valid at once, to compare them for instance. A parser that is not returned is simply collected.
/// </remarks>
public sealed class SimdJsonParserPool
{
    private readonly SimdJsonParser?[] _parsers;
    private readonly long _maxRetainedBytes;
    private long _retainedBytes;   // what the parsers in the pool hold, all together

    /// <summary>Creates a pool.</summary>
    /// <param name="maxRetainedBytes">
    /// The most the parsers in the pool may hold together (<see cref="SimdJsonParser.RetainedBytes"/>): a parser returned
    /// beyond it is dropped. 128 MiB by default, a dozen parsers of 1 MB documents.
    /// </param>
    /// <param name="size">How many parsers the pool keeps: as many as there are documents parsed at the same time is enough.</param>
    public SimdJsonParserPool(long maxRetainedBytes = 128 << 20, int size = 0)
    {
        _maxRetainedBytes = maxRetainedBytes;
        _parsers = new SimdJsonParser?[size > 0 ? size : Environment.ProcessorCount * 2];
    }

    /// <summary>A pool shared by the whole process, with the default budget.</summary>
    public static SimdJsonParserPool Shared { get; } = new();

    /// <summary>What the parsers in the pool hold now, all together.</summary>
    public long RetainedBytes => Volatile.Read(ref _retainedBytes);

    /// <summary>A parser of the pool, or a new one when the pool has none left.</summary>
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

    /// <summary>Gives a parser back: the pool keeps it if it fits in the budget and the pool has room.</summary>
    /// <remarks>What the parser parsed must not be read afterwards: the next renter's parse overwrites it.</remarks>
    public void Return(SimdJsonParser parser)
    {
        long bytes = parser.RetainedBytes;
        if (Interlocked.Add(ref _retainedBytes, bytes) <= _maxRetainedBytes)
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
        Interlocked.Add(ref _retainedBytes, -bytes);   // over the budget, or no room: dropped
    }
}
