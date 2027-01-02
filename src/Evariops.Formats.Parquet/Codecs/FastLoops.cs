namespace Evariops.Formats.Parquet.Codecs;

/// <summary>Where a codec's loop that checks no length of its own stops: while it starts before the limit of its input and of its output, what it reads and writes ahead is there.</summary>
internal static class FastLoops
{
    /// <summary>
    /// The first position of a buffer of <paramref name="length"/> bytes from <paramref name="start"/>
    /// with fewer than <paramref name="room"/> bytes from it to the end; the start itself where the
    /// buffer is shorter. Never a limit taken off a shorter buffer's end: an empty one is a null
    /// pointer, which the subtraction would wrap past every other.
    /// </summary>
    internal static unsafe byte* Limit(byte* start, int length, int room) => length >= room ? start + (length - room + 1) : start;
}
