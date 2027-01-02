using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Evariops.Formats.Shared;

namespace Evariops.Formats.Parquet.Encodings;

/// <summary>
/// DELTA_BINARY_PACKED, read and written: a header of the block size, the miniblocks per block, the
/// value count and the first value, then blocks of a zigzag minimum delta, a width per miniblock,
/// and the miniblocks' deltas less that minimum, bit-packed at their width.
/// </summary>
/// <remarks>
/// <para>
/// Arithmetic is two's complement and wraps, as the standard asks, so that any sequence of the type
/// round-trips. A block's miniblocks are unpacked by <see cref="BitPacking"/>'s kernels, then summed;
/// the bytes of the last miniblock are the full miniblock's, padding included, and a block's
/// miniblocks past the last value have no bytes at all.
/// </para>
/// <para>
/// The writer cuts blocks of 128 values in four miniblocks of 32, their deltas taken and their widths
/// found a vector at a time, and prices an encoding exactly: <see cref="Size32"/> and
/// <see cref="Size64"/> walk the same blocks <see cref="Encode32"/> and <see cref="Encode64"/> write, and
/// a writer that expects to keep the encoding writes it into room for <see cref="MaxSize32"/> instead.
/// </para>
/// </remarks>
[SkipLocalsInit]
public static class DeltaBinaryPacked
{
    /// <summary>The values of a block the writer cuts.</summary>
    public const int BlockValues = 128;

    /// <summary>The miniblocks of a block the writer cuts.</summary>
    public const int MiniblocksPerBlock = 4;

    private const int MiniblockValues = BlockValues / MiniblocksPerBlock;

    /// <summary>The largest miniblock a reader decodes: a forged one is refused before it sizes a buffer.</summary>
    private const int MaxMiniblockValues = 1 << 16;

    /// <summary>An encoding's header.</summary>
    /// <param name="BlockValues">Values per block.</param>
    /// <param name="Miniblocks">Miniblocks per block.</param>
    /// <param name="Count">The values encoded.</param>
    /// <param name="First">The first value.</param>
    /// <param name="Length">The header's bytes.</param>
    internal readonly record struct Header(int BlockValues, int Miniblocks, int Count, long First, int Length);

    /// <summary>Reads an encoding's header, checking the shape the standard requires of its blocks.</summary>
    internal static Header ReadHeader(ReadOnlySpan<byte> data)
    {
        int position = 0;
        uint block = Varint.Read32<Errors>(data, ref position);
        uint miniblocks = Varint.Read32<Errors>(data, ref position);
        uint count = Varint.Read32<Errors>(data, ref position);
        long first = Varint.ZigZagDecode64(Varint.Read64<Errors>(data, ref position));
        if (block == 0 || block > int.MaxValue || block % 128 != 0 || miniblocks == 0 || block % miniblocks != 0
            || (block / miniblocks) % 32 != 0 || block / miniblocks > MaxMiniblockValues)
        {
            ParquetThrow.Format($"A DELTA_BINARY_PACKED header declares blocks of {block} values in {miniblocks} miniblocks, which the standard does not allow.");
        }

        if (count > int.MaxValue)
        {
            ParquetThrow.Format($"A DELTA_BINARY_PACKED header declares {count} values.");
        }

        return new Header((int)block, (int)miniblocks, (int)count, first, position);
    }

    /// <summary>
    /// The values of a block: each of <paramref name="deltas"/> and <paramref name="minimum"/> added to the value before,
    /// from <paramref name="last"/>, into <paramref name="destination"/>, the deltas' own place or another; the last value.
    /// Eight a vector where vectors are the machine's, their prefix sums in three shifted adds.
    /// </summary>
    /// <remarks>
    /// A vector's own sum is taken before the values before it are added, and added to them apart: from one vector to the
    /// next the chain is one add, not an add and the shuffle that spreads the last lane.
    /// </remarks>
    internal static uint RunningSums(ReadOnlySpan<uint> deltas, uint minimum, uint last, Span<int> destination)
    {
        int i = 0;
        ref uint delta = ref MemoryMarshal.GetReference(deltas);
        ref int into = ref MemoryMarshal.GetReference(destination[..deltas.Length]);
        if (Avx2.IsSupported && deltas.Length >= Vector256<uint>.Count)
        {
            Vector256<uint> carry = Vector256.Create(last);
            Vector256<uint> step = Vector256.Create(minimum);
            Vector256<int> seventh = Vector256.Create(7);
            for (; i <= deltas.Length - Vector256<uint>.Count; i += Vector256<uint>.Count)
            {
                // Each half summed by shifts within it, then the lower one's sum added to the upper's lanes.
                Vector256<uint> x = Vector256.LoadUnsafe(ref delta, (nuint)i) + step;
                x += Avx2.ShiftLeftLogical128BitLane(x, 4);
                x += Avx2.ShiftLeftLogical128BitLane(x, 8);
                Vector256<uint> halves = Avx2.Shuffle(x, 0b11_11_11_11);
                x += Avx2.Permute2x128(halves, halves, 0x08);
                (x + carry).AsInt32().StoreUnsafe(ref into, (nuint)i);
                carry += Avx2.PermuteVar8x32(x.AsInt32(), seventh).AsUInt32();
            }

            last = carry.ToScalar();
        }
        else if (Vector128.IsHardwareAccelerated && deltas.Length >= Vector128<uint>.Count)
        {
            // Four a vector, as ARM64's are.
            Vector128<uint> carry = Vector128.Create(last);
            Vector128<uint> step = Vector128.Create(minimum);
            Vector128<uint> one = Vector128.Create(0u, ~0u, ~0u, ~0u);
            Vector128<uint> two = Vector128.Create(0u, 0u, ~0u, ~0u);
            for (; i <= deltas.Length - Vector128<uint>.Count; i += Vector128<uint>.Count)
            {
                Vector128<uint> x = Vector128.LoadUnsafe(ref delta, (nuint)i) + step;
                x += Vector128.Shuffle(x, Vector128.Create(0u, 0, 1, 2)) & one;
                x += Vector128.Shuffle(x, Vector128.Create(0u, 0, 0, 1)) & two;
                (x + carry).AsInt32().StoreUnsafe(ref into, (nuint)i);
                carry += Vector128.Shuffle(x, Vector128.Create(3u));
            }

            last = carry.ToScalar();
        }

        for (; i < deltas.Length; i++)
        {
            last += minimum + Unsafe.Add(ref delta, i);
            Unsafe.Add(ref into, i) = (int)last;
        }

        return last;
    }

    /// <summary>
    /// <see cref="RunningSums(ReadOnlySpan{uint}, uint, uint, Span{int})"/> of 64-bit values, eight a vector where AVX-512 is
    /// the machine's, four under AVX2.
    /// </summary>
    internal static ulong RunningSums(ReadOnlySpan<ulong> deltas, ulong minimum, ulong last, Span<long> destination)
    {
        int i = 0;
        ref ulong delta = ref MemoryMarshal.GetReference(deltas);
        ref long into = ref MemoryMarshal.GetReference(destination[..deltas.Length]);
        if (Vector512.IsHardwareAccelerated && Avx512F.IsSupported && deltas.Length >= Vector512<ulong>.Count)
        {
            Vector512<ulong> carry = Vector512.Create(last);
            Vector512<ulong> step = Vector512.Create(minimum);
            Vector512<ulong> zero = Vector512<ulong>.Zero;
            for (; i <= deltas.Length - Vector512<ulong>.Count; i += Vector512<ulong>.Count)
            {
                // Shifted by one lane, two, then four, zeros behind.
                Vector512<ulong> x = Vector512.LoadUnsafe(ref delta, (nuint)i) + step;
                x += Avx512F.AlignRight64(x, zero, 7);
                x += Avx512F.AlignRight64(x, zero, 6);
                x += Avx512F.AlignRight64(x, zero, 4);
                (x + carry).AsInt64().StoreUnsafe(ref into, (nuint)i);
                carry += Vector512.Shuffle(x, Vector512.Create(7UL));
            }

            last = carry.ToScalar();
        }

        if (Avx2.IsSupported && deltas.Length - i >= Vector256<ulong>.Count)
        {
            Vector256<ulong> carry = Vector256.Create(last);
            Vector256<ulong> step = Vector256.Create(minimum);
            for (; i <= deltas.Length - Vector256<ulong>.Count; i += Vector256<ulong>.Count)
            {
                Vector256<ulong> x = Vector256.LoadUnsafe(ref delta, (nuint)i) + step;
                x += Avx2.ShiftLeftLogical128BitLane(x, 8);
                Vector256<ulong> halves = Avx2.UnpackHigh(x, x);
                x += Avx2.Permute2x128(halves, halves, 0x08);
                (x + carry).AsInt64().StoreUnsafe(ref into, (nuint)i);
                carry += Avx2.Permute4x64(x, 0b11_11_11_11);
            }

            last = carry.ToScalar();
        }

        for (; i < deltas.Length; i++)
        {
            last += minimum + Unsafe.Add(ref delta, i);
            Unsafe.Add(ref into, i) = (long)last;
        }

        return last;
    }

    /// <summary>Decodes INT32 values into all of <paramref name="destination"/>; the bytes the encoding took.</summary>
    /// <exception cref="ParquetFormatException">The encoding is malformed, or holds another number of values.</exception>
    public static int Decode32(ReadOnlySpan<byte> data, Span<int> destination) => Decode(data, destination);

    /// <summary>Decodes INT64 values into all of <paramref name="destination"/>; the bytes the encoding took.</summary>
    /// <exception cref="ParquetFormatException">The encoding is malformed, or holds another number of values.</exception>
    public static int Decode64(ReadOnlySpan<byte> data, Span<long> destination) => Decode(data, destination);

    /// <summary><see cref="Decode32"/> and <see cref="Decode64"/>.</summary>
    /// <remarks>
    /// A block's deltas are unpacked where its values go, each run of miniblocks of one width by one call of the kernel, then
    /// summed in place by another: what a call takes to start is paid a block, not a miniblock of 32 values.
    /// </remarks>
    private static int Decode<T>(ReadOnlySpan<byte> data, Span<T> destination)
        where T : unmanaged, IBinaryInteger<T>
    {
        Header header = ReadHeader(data);
        RequireCount(header, destination.Length);
        if (header.Count == 0)
        {
            return header.Length;
        }

        int position = header.Length;
        T last = T.CreateTruncating(header.First);
        destination[0] = last;
        Span<T> values = destination[1..];
        while (!values.IsEmpty)
        {
            T minimum = T.CreateTruncating(Varint.ZigZagDecode64(Varint.Read64<Errors>(data, ref position)));
            ReadOnlySpan<byte> widths = Take(data, ref position, header.Miniblocks);
            Span<T> block = values[..Math.Min(header.BlockValues, values.Length)];
            values = values[block.Length..];
            if (!widths.ContainsAnyExcept((byte)0))
            {
                // Every delta of the block is its minimum: a progression, written at once.
                Progression.Fill(block, unchecked(last + minimum), minimum);
                last = block[^1];
                continue;
            }

            Span<T> deltas = block;
            for (int m = 0; !deltas.IsEmpty;)
            {
                int width = widths[m];
                if (width > Unsafe.SizeOf<T>() * 8)
                {
                    ParquetThrow.Format($"A DELTA_BINARY_PACKED miniblock of INT{Unsafe.SizeOf<T>() * 8} values is {width} bits wide.");
                }

                // The kernel is given the rest of the page, so that its wide loads stay on their fast path past the run's
                // last byte.
                int run = Run(header, widths, m, deltas.Length, data.Length - position, out int bytes);
                m += run;
                int take = (int)Math.Min((long)run * (header.BlockValues / header.Miniblocks), deltas.Length);
                BitPacking.Unpack(data[position..], width, deltas[..take]);
                position += bytes;
                deltas = deltas[take..];
            }

            last = RunningSums(block, minimum, last);
        }

        return position;
    }

    /// <summary>The running sums of <paramref name="block"/>'s deltas in their own place, by the kernel of their width; the last value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T RunningSums<T>(Span<T> block, T minimum, T last)
        where T : unmanaged, IBinaryInteger<T> =>
        Unsafe.SizeOf<T>() == sizeof(uint)
            ? T.CreateTruncating(RunningSums(MemoryMarshal.Cast<T, uint>(block), uint.CreateTruncating(minimum), uint.CreateTruncating(last), MemoryMarshal.Cast<T, int>(block)))
            : T.CreateTruncating(RunningSums(MemoryMarshal.Cast<T, ulong>(block), ulong.CreateTruncating(minimum), ulong.CreateTruncating(last), MemoryMarshal.Cast<T, long>(block)));

    /// <summary>
    /// The miniblocks from <paramref name="first"/> on of its width, those of the block's <paramref name="left"/> values left
    /// alone, which lie back to back as one packed run since a miniblock's values fill whole bytes; and their
    /// <paramref name="bytes"/>, the last one's padding included, which <paramref name="available"/> must hold.
    /// </summary>
    private static int Run(Header header, ReadOnlySpan<byte> widths, int first, int left, int available, out int bytes)
    {
        int perMiniblock = header.BlockValues / header.Miniblocks;
        int width = widths[first];
        int run = 1;
        while ((long)run * perMiniblock < left && widths[first + run] == width)
        {
            run++;
        }

        long taken = (long)run * (perMiniblock / 8) * width;
        if (taken > available)
        {
            ParquetThrow.Truncated("DELTA_BINARY_PACKED block");
        }

        bytes = (int)taken;
        return run;
    }

    /// <summary>The most bytes <see cref="Encode32"/> writes for <paramref name="count"/> values: every miniblock 32 bits wide.</summary>
    public static int MaxSize32(int count) => MaxSize(count, sizeof(int));

    /// <summary>The most bytes <see cref="Encode64"/> writes for <paramref name="count"/> values: every miniblock 64 bits wide.</summary>
    public static int MaxSize64(int count) => MaxSize(count, sizeof(long));

    /// <summary>The bytes <see cref="Encode32"/> writes for <paramref name="values"/>.</summary>
    public static int Size32(ReadOnlySpan<int> values) => Size(values);

    /// <summary>Encodes <paramref name="values"/> into <paramref name="destination"/>, which holds <see cref="Size32"/>; the bytes written.</summary>
    public static int Encode32(ReadOnlySpan<int> values, Span<byte> destination) => Encode(values, destination);

    /// <summary>The bytes <see cref="Encode64"/> writes for <paramref name="values"/>.</summary>
    public static int Size64(ReadOnlySpan<long> values) => Size(values);

    /// <summary>Encodes <paramref name="values"/> into <paramref name="destination"/>, which holds <see cref="Size64"/>; the bytes written.</summary>
    public static int Encode64(ReadOnlySpan<long> values, Span<byte> destination) => Encode(values, destination);

    private static int Size<T>(ReadOnlySpan<T> values)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        Sizer sizer = default;
        Write(values, ref sizer);
        return sizer.Bytes;
    }

    private static int Encode<T>(ReadOnlySpan<T> values, Span<byte> destination)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        Writer writer = new(destination);
        Write(values, ref writer);
        return writer.Written;
    }

    /// <summary>
    /// A header of four varints, the first value's of ten bytes at most, then per block a minimum of
    /// ten, a width a miniblock, and every delta at the type's full width.
    /// </summary>
    private static int MaxSize(int count, int width)
    {
        int blocks = (Math.Max(count - 1, 0) + BlockValues - 1) / BlockValues;
        return 5 + 5 + 5 + 10 + (blocks * (10 + MiniblocksPerBlock + (BlockValues * width)));
    }

    /// <summary>The blocks of <paramref name="values"/>, told to <paramref name="sink"/>, which prices them or writes them.</summary>
    private static void Write<T, TSink>(ReadOnlySpan<T> values, ref TSink sink)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
        where TSink : struct, IBlockSink, allows ref struct
    {
        sink.Number(BlockValues);
        sink.Number(MiniblocksPerBlock);
        sink.Number((uint)values.Length);
        sink.Number(Varint.ZigZagEncode64(values.IsEmpty ? 0 : long.CreateTruncating(values[0])));
        Span<T> deltas = stackalloc T[BlockValues];
        Span<byte> widths = stackalloc byte[MiniblocksPerBlock];
        for (int start = 1; start < values.Length; start += BlockValues)
        {
            int count = Math.Min(BlockValues, values.Length - start);

            // The deltas wrap, and so does their distance from the least of them.
            T minimum = Deltas(values.Slice(start - 1, count + 1), deltas);
            sink.Number(Varint.ZigZagEncode64(long.CreateTruncating(minimum)));
            Widths(deltas, count, minimum, widths);
            sink.Widths(widths);
            for (int m = 0; m * MiniblockValues < count; m++)
            {
                // A short last miniblock is padded with zeroes to its full length.
                Span<T> block = deltas.Slice(m * MiniblockValues, MiniblockValues);
                block[Math.Min(MiniblockValues, count - (m * MiniblockValues))..].Clear();
                sink.Miniblock<T>(block, widths[m]);
            }
        }
    }

    /// <summary>
    /// The deltas of <paramref name="values"/>, each from the one before it and wrapping, into
    /// <paramref name="deltas"/>, one fewer than the values; the least of them. A vector of values
    /// less the same vector loaded a value earlier, the minimum by lanes.
    /// </summary>
    private static T Deltas<T>(ReadOnlySpan<T> values, Span<T> deltas)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        int count = values.Length - 1;
        T minimum = T.MaxValue;
        int i = 0;
        ref T value = ref MemoryMarshal.GetReference(values);
        ref T delta = ref MemoryMarshal.GetReference(deltas);
        if (Vector.IsHardwareAccelerated && count >= Vector<T>.Count)
        {
            Vector<T> least = new(T.MaxValue);
            for (; i <= count - Vector<T>.Count; i += Vector<T>.Count)
            {
                Vector<T> step = Vector.LoadUnsafe(ref value, (nuint)(i + 1)) - Vector.LoadUnsafe(ref value, (nuint)i);
                step.StoreUnsafe(ref delta, (nuint)i);
                least = Vector.Min(least, step);
            }

            for (int lane = 0; lane < Vector<T>.Count; lane++)
            {
                minimum = T.Min(minimum, least[lane]);
            }
        }

        for (; i < count; i++)
        {
            T step = unchecked(values[i + 1] - values[i]);
            deltas[i] = step;
            minimum = T.Min(minimum, step);
        }

        return minimum;
    }

    /// <summary>
    /// Takes <paramref name="minimum"/> from each of a block's <paramref name="count"/> deltas, and
    /// the bits each miniblock's widest then needs into <paramref name="widths"/>: an OR of its lanes,
    /// then a leading-zero count.
    /// </summary>
    private static void Widths<T>(Span<T> deltas, int count, T minimum, Span<byte> widths)
        where T : unmanaged, IBinaryInteger<T>
    {
        ref T delta = ref MemoryMarshal.GetReference(deltas);
        for (int m = 0; m < MiniblocksPerBlock; m++)
        {
            int i = m * MiniblockValues;
            int end = Math.Min(count, i + MiniblockValues);
            T bits = T.Zero;
            if (Vector.IsHardwareAccelerated && end - i >= Vector<T>.Count)
            {
                Vector<T> least = new(minimum);
                Vector<T> any = Vector<T>.Zero;
                for (; i <= end - Vector<T>.Count; i += Vector<T>.Count)
                {
                    Vector<T> less = Vector.LoadUnsafe(ref delta, (nuint)i) - least;
                    less.StoreUnsafe(ref delta, (nuint)i);
                    any |= less;
                }

                for (int lane = 0; lane < Vector<T>.Count; lane++)
                {
                    bits |= any[lane];
                }
            }

            for (; i < end; i++)
            {
                deltas[i] = unchecked(deltas[i] - minimum);
                bits |= deltas[i];
            }

            widths[m] = (byte)((Unsafe.SizeOf<T>() * 8) - int.CreateTruncating(T.LeadingZeroCount(bits)));
        }
    }

    private static void RequireCount(Header header, int expected)
    {
        if (header.Count != expected)
        {
            ParquetThrow.Format($"A DELTA_BINARY_PACKED run declares {header.Count} values where its page holds {expected}.");
        }
    }

    private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> data, ref int position, int count)
    {
        if (count > data.Length - position)
        {
            ParquetThrow.Truncated("DELTA_BINARY_PACKED block");
        }

        ReadOnlySpan<byte> taken = data.Slice(position, count);
        position += count;
        return taken;
    }

    /// <summary>What an encoding is told to, so that a price and a write walk the same blocks.</summary>
    private interface IBlockSink
    {
        /// <summary>A varint: a count, a first value or a minimum.</summary>
        void Number(ulong value);

        /// <summary>The widths of a block's miniblocks, a byte each.</summary>
        void Widths(scoped ReadOnlySpan<byte> widths);

        /// <summary>A miniblock of <paramref name="values"/>, each of <paramref name="width"/> bits.</summary>
        void Miniblock<T>(scoped ReadOnlySpan<T> values, int width)
            where T : unmanaged;
    }

    private struct Sizer : IBlockSink
    {
        internal int Bytes;

        public void Number(ulong value) => Bytes += Varint.Size(value);

        public void Widths(scoped ReadOnlySpan<byte> widths) => Bytes += widths.Length;

        public void Miniblock<T>(scoped ReadOnlySpan<T> values, int width)
            where T : unmanaged => Bytes += values.Length / 8 * width;
    }

    private ref struct Writer(Span<byte> destination) : IBlockSink
    {
        private readonly Span<byte> _destination = destination;
        internal int Written;

        public void Number(ulong value) => Written += Varint.Write(_destination[Written..], value);

        public void Widths(scoped ReadOnlySpan<byte> widths)
        {
            widths.CopyTo(_destination[Written..]);
            Written += widths.Length;
        }

        public void Miniblock<T>(scoped ReadOnlySpan<T> values, int width)
            where T : unmanaged
        {
            BitPacking.Pack(values, width, _destination[Written..]);
            Written += values.Length / 8 * width;
        }
    }

    /// <summary>The encoding's refusals of a varint.</summary>
    private readonly struct Errors : IVarintErrors
    {
        public static ulong Truncated(int position) => ParquetThrow.Format<ulong>("A DELTA_BINARY_PACKED varint runs past its page.");

        public static ulong Malformed(int position, byte value) => ParquetThrow.Format<ulong>("A DELTA_BINARY_PACKED varint holds more bits than its type.");
    }
}
