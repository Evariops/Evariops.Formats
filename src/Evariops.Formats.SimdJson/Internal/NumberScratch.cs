using System.Runtime.CompilerServices;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// The buffers of <see cref="NumberBatch"/> for the arrays of numbers that a typed read meets without a tape: a parser with
/// batches has them, and its readers fill them some numbers at a time.
/// </summary>
internal sealed class NumberScratch(bool avx512)
{
    /// <summary>The numbers of a fill at most. Enough for the setup of a fill to be nothing, and in the L1 cache.</summary>
    public const int Capacity = 128;

    /// <summary>The numbers from which a fill is faster than parsing them one by one, when many are of more than 16 bytes.</summary>
    public const int Worthwhile = 48;

    private uint[] _records = []; // both allocated by the first fill
    private ulong[] _words = [];

    public int Bytes => _records.Length * sizeof(uint) + _words.Length * sizeof(ulong);

    /// <summary>Parses the numbers of an array.</summary>
    /// <param name="input">The text.</param>
    /// <param name="index">
    /// The structurals from a number on: numbers and commas in turn, up to the last number (an odd length), at most
    /// <see cref="Capacity"/> numbers.
    /// </param>
    /// <param name="words">Two words for each number, as on a tape: its type, then its value.</param>
    /// <returns>false when a value is not a number, or is an invalid one.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool TryParse(ReadOnlySpan<byte> input, ReadOnlySpan<uint> index, out ReadOnlySpan<ulong> words)
    {
        words = default;
        if (_records.Length == 0)
        {
            _records = new uint[2 * Capacity];
            _words = new ulong[2 * Capacity];
        }
        Span<uint> records = _records;
        uint others = 0;
        int at = 0;
        for (; at < index.Length && at + 1 < records.Length; at += 2)
        {
            uint offset = index[at];
            byte c = input[(int)offset];
            others |= (uint)(c - '0') <= 9 | c == (byte)'-' ? 0u : 1u;
            records[at] = (uint)at;
            records[at + 1] = offset;
        }
        ReadOnlySpan<uint> found = records.Slice(0, at);
        if (others != 0 || (avx512 ? NumberBatch.Parse<NoNumberOffsets>(input, found, _words) : NumberBatchAvx2.Parse<NoNumberOffsets>(input, found, _words)) != SimdJsonError.None)
        {
            return false;
        }
        words = _words.AsSpan(0, at);
        return true;
    }
}
