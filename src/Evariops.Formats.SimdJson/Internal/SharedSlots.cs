using System.Numerics;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// A few instances kept for reuse by any thread, for calls too short to share a counter: about two per processor, taken
/// with one interlocked operation and put back with none. The caller bounds what an instance holds.
/// </summary>
/// <remarks>
/// A search starts at the slot of the current processor, so that processors do not all fight for the first one. That is a
/// hint and nothing more: the thread may move at any time, and any thread takes what another has put.
/// </remarks>
/// <param name="size">How many instances to keep at most: a power of two.</param>
internal sealed class SharedSlots<T>(int size)
    where T : class
{
    private const int Stride = 16;   // 128 bytes: two slots in use never share a cache line, nor its neighbour

    // The first slot comes after a stride of its own: every access reads the array's length, which must not move with it.
    private readonly Slot[] _slots = new Slot[(size + 1) * Stride];

    public SharedSlots()
        : this((int)BitOperations.RoundUpToPowerOf2((uint)Environment.ProcessorCount * 2))
    {
    }

    /// <summary>An instance taken out of its slot, or <c>null</c> when none is left.</summary>
    /// <param name="home">Where the search started: <see cref="Put"/> starts there too.</param>
    public T? Take(out int home)
    {
        home = Thread.GetCurrentProcessorId();
        for (int i = 0; i < size; i++)
        {
            ref T? slot = ref At(home + i);
            T? instance = slot;
            if (instance is not null && Interlocked.CompareExchange(ref slot, null, instance) == instance)
            {
                return instance;
            }
        }
        return null;
    }

    /// <summary>Keeps an instance for the next caller, or drops it when every slot is taken.</summary>
    public void Put(T instance, int home)
    {
        for (int i = 0; i < size; i++)
        {
            ref T? slot = ref At(home + i);
            if (slot is null)
            {
                // Two threads may put theirs here at the same time: one of them is dropped, which is cheaper than to prevent it.
                Volatile.Write(ref slot, instance);
                return;
            }
        }
    }

    private ref T? At(int slot) => ref _slots[((slot & (size - 1)) + 1) * Stride].Instance;

    /// <summary>Spares the type check that writing to an array of references costs.</summary>
    private struct Slot
    {
        public T? Instance;
    }
}
