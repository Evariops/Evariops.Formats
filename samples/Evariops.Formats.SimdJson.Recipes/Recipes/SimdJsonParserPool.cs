using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes;

/// <summary>
/// A few parsers kept for reuse by any thread, each only while its buffers hold at most a cap. A parser keeps buffers of
/// about ten times the largest document it has read: the cap keeps a rare large document from staying in memory.
/// </summary>
/// <remarks>
/// Rent a parser for as long as you read what it parsed, then return it. Two parsers rented together give two documents
/// that are both valid at once, to compare them for instance. A parser that is not returned is simply collected.
/// </remarks>
public sealed class SimdJsonParserPool
{
    private readonly SimdJsonParser?[] _parsers;
    private readonly long _maxRetainedBytes;

    /// <summary>Creates a pool.</summary>
    /// <param name="maxRetainedBytes">The most a kept parser may hold (<see cref="SimdJsonParser.RetainedBytes"/>).</param>
    /// <param name="size">How many parsers the pool keeps: one per thread that parses at the same time is enough.</param>
    public SimdJsonParserPool(long maxRetainedBytes = 16 << 20, int size = 0)
    {
        _maxRetainedBytes = maxRetainedBytes;
        _parsers = new SimdJsonParser?[size > 0 ? size : Environment.ProcessorCount * 2];
    }

    /// <summary>A pool shared by the whole process, with the default cap.</summary>
    public static SimdJsonParserPool Shared { get; } = new();

    /// <summary>A parser of the pool, or a new one when the pool has none left.</summary>
    public SimdJsonParser Rent()
    {
        SimdJsonParser?[] parsers = _parsers;
        for (int i = 0; i < parsers.Length; i++)
        {
            SimdJsonParser? parser = parsers[i];
            if (parser is not null && Interlocked.CompareExchange(ref parsers[i], null, parser) == parser)
            {
                return parser;
            }
        }
        return new SimdJsonParser();
    }

    /// <summary>Gives a parser back: the pool keeps it if it holds at most the cap and the pool has room.</summary>
    /// <remarks>What the parser parsed must not be read afterwards: the next renter's parse overwrites it.</remarks>
    public void Return(SimdJsonParser parser)
    {
        if (parser.RetainedBytes > _maxRetainedBytes)
        {
            return;
        }
        SimdJsonParser?[] parsers = _parsers;
        for (int i = 0; i < parsers.Length; i++)
        {
            if (parsers[i] is null && Interlocked.CompareExchange(ref parsers[i], parser, null) is null)
            {
                return;
            }
        }
    }
}
