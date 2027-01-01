using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// The arrays whose items are written in another order than that of the document, from the outermost to the one being written: the items of
/// each, and what follows it.
/// </summary>
/// <typeparam name="TOrder">What gives the order.</typeparam>
internal ref struct ArrangedItems<TOrder>
    where TOrder : struct, ISimdJsonItemOrder
{
    // Each array has a part of the buffer, behind that of the array around it: where it ends, and what is left of the one around it; where each
    // of its items starts on the tape; then the positions of its items, as many, in the order in which they are written.
    private const int Frame = 4;

    private const int SmallestBuffer = 512;

    private TOrder _order;
    private int[] _buffer = [];
    private int _first; // of the positions of the array being written, or 0: there is none
    private int _next;
    private int _end;

    public ArrangedItems(TOrder order) => _order = order;

    /// <summary>Starts the array at <paramref name="index"/>, of two items at least.</summary>
    /// <param name="tape">The tape.</param>
    /// <param name="index">The array.</param>
    /// <param name="end">The end of what is being written, which holds the array.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Open(ulong[] tape, int index, int end)
    {
        int after = SimdJsonElement.NextIndex(tape, index);
        int[] buffer = _buffer;
        int starts = _end + Frame;
        int at = starts;
        for (int item = index + 1; item < after - 1; item = SimdJsonElement.NextIndex(tape, item))
        {
            if (at >= buffer.Length)
            {
                buffer = Grow(at, 1);
            }
            buffer[at++] = item;
        }
        int count = at - starts;
        if (buffer.Length - at < count)
        {
            buffer = Grow(at, count);
        }
        buffer[starts - 4] = after;
        buffer[starts - 3] = end;
        buffer[starts - 2] = _next;
        buffer[starts - 1] = _first;
        (_first, _next, _end) = (at, at, at + count);
        Span<int> positions = buffer.AsSpan(at, count);
        for (int i = 0; i < positions.Length; i++)
        {
            positions[i] = i;
        }
        _order.Arrange(positions);
        foreach (int position in positions)
        {
            if ((uint)position >= (uint)count)
            {
                ThrowNoItem(position, count);
            }
        }
    }

    /// <summary>Goes to the next item, or to the closing bracket when there is none left.</summary>
    /// <param name="tape">The tape.</param>
    /// <param name="index">Where to go on.</param>
    /// <param name="end">Until where.</param>
    /// <returns>Whether there is something left to write.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryNext(ulong[] tape, ref int index, ref int end)
    {
        if (_next < _end)
        {
            index = _buffer[Starts + _buffer[_next++]];
            end = SimdJsonElement.NextIndex(tape, index);
            return true;
        }
        if (_first == 0)
        {
            return false;
        }
        Close(out index, out end);
        return true;
    }

    /// <summary>Where each item of the array being written starts: before their positions, as many.</summary>
    private readonly int Starts => _first - (_end - _first);

    private void Close(out int index, out int end)
    {
        int starts = Starts;
        ReadOnlySpan<int> frame = _buffer.AsSpan(starts - Frame, Frame);
        index = frame[0] - 1;
        end = frame[1];
        (_end, _next, _first) = (starts - Frame, frame[2], frame[3]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int[] Grow(int used, int more)
    {
        int[] larger = ArrayPool<int>.Shared.Rent(Math.Max(SmallestBuffer, checked(Math.Max(used + more, used * 2))));
        _buffer.AsSpan(0, Math.Min(used, _buffer.Length)).CopyTo(larger);
        Dispose();
        return _buffer = larger;
    }

    /// <summary>Gives the buffer back.</summary>
    public void Dispose()
    {
        if (_buffer.Length > 0)
        {
            ArrayPool<int>.Shared.Return(_buffer);
            _buffer = [];
        }
    }

    [DoesNotReturn]
    private static void ThrowNoItem(int position, int count) =>
        throw new InvalidOperationException($"The order has an item at {position}, in an array of {count}.");
}
