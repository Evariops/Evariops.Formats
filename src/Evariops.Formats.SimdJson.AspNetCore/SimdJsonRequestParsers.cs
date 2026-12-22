using Evariops.Formats.SimdJson.AspNetCore.Internal;

namespace Evariops.Formats.SimdJson.AspNetCore;

/// <summary>
/// The parsers that read request bodies, kept from one request to the next so that steady traffic allocates no parser
/// buffers. The whole process shares them.
/// </summary>
/// <remarks>
/// A parser holds about ten times the largest body it has read, thirteen times at worst and up to half more when bodies
/// grow little by little (<see cref="SimdJsonParser.RetainedBytes"/>). One that does not fit in what is left of
/// <see cref="MaxRetainedBytes"/> is dropped after its request, and the next request of that size allocates it again: raise
/// the budget when large bodies are your ordinary traffic. It bounds what stays between requests, not what the requests in
/// progress take: for that, limit the size of the bodies.
/// </remarks>
public static class SimdJsonRequestParsers
{
    /// <summary>
    /// What the parsers kept may hold, all together: 128 MiB by default, 0 to keep none. Set it when the application starts;
    /// lowered later, it drops the parsers beyond it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public static long MaxRetainedBytes
    {
        get => ParserPool.Shared.MaxRetainedBytes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ParserPool.Shared.MaxRetainedBytes = value;
        }
    }

    /// <summary>What the parsers kept hold now, all together.</summary>
    public static long RetainedBytes => ParserPool.Shared.RetainedBytes;
}
