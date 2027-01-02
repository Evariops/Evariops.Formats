using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.Shared;

/// <summary>Ranges of bits, least significant bit first: bit i lies in byte i / 8, at place i % 8.</summary>
internal static class Bitmaps
{
    /// <summary>
    /// Counts the set bits of <paramref name="count"/> bits from <paramref name="start"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Eight bytes at a time, with the two partial ends masked once before the loop rather than
    /// tested on every byte: both ends are known before the loop starts.
    /// </para>
    /// <para>
    /// The single-byte case is separate because a range inside one byte has both masks on the same
    /// byte, and the two-sided form would count it twice.
    /// </para>
    /// </remarks>
    /// <param name="bits">The bitmap; the caller has established it covers the range.</param>
    /// <param name="start">First bit.</param>
    /// <param name="count">How many bits; zero and negative count as none.</param>
    /// <returns>How many of those bits are set.</returns>
    internal static int CountSet(ReadOnlySpan<byte> bits, int start, int count)
    {
        if (count <= 0)
        {
            return 0;
        }

        int firstByte = start >> 3;
        long endExclusive = (long)start + count;
        int lastByte = (int)((endExclusive - 1) >> 3);
        int lo = start & 7;
        int hi = (int)((endExclusive - 1) & 7) + 1;

        if (firstByte == lastByte)
        {
            uint only = (uint)(bits[firstByte] & (0xFF << lo) & (0xFF >> (8 - hi)));
            return BitOperations.PopCount(only);
        }

        int total = BitOperations.PopCount((uint)(bits[firstByte] & (0xFF << lo)) & 0xFF)
            + BitOperations.PopCount((uint)(bits[lastByte] & (0xFF >> (8 - hi))));

        ReadOnlySpan<byte> middle = bits[(firstByte + 1)..lastByte];
        if (AdvSimd.Arm64.IsSupported && middle.Length >= CountBlock)
        {
            total += CountBlocks(middle, out int counted);
            middle = middle[counted..];
        }
        else if ((Avx512BW.IsSupported && middle.Length >= 128) || (Avx2.IsSupported && middle.Length >= 64))
        {
            total += CountNibbles(middle, out int counted);
            middle = middle[counted..];
        }

        // Four sums, so that no count waits on the one before: one sum chains every popcount to the
        // last and holds the loop to a word a cycle.
        ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(middle);
        int w = 0;
        int s0 = 0;
        int s1 = 0;
        int s2 = 0;
        int s3 = 0;
        for (; w + 4 <= words.Length; w += 4)
        {
            s0 += BitOperations.PopCount(words[w]);
            s1 += BitOperations.PopCount(words[w + 1]);
            s2 += BitOperations.PopCount(words[w + 2]);
            s3 += BitOperations.PopCount(words[w + 3]);
        }

        total += (s0 + s1) + (s2 + s3);
        for (; w < words.Length; w++)
        {
            total += BitOperations.PopCount(words[w]);
        }

        for (int i = words.Length * sizeof(ulong); i < middle.Length; i++)
        {
            total += BitOperations.PopCount((uint)middle[i]);
        }

        return total;
    }

    /// <summary>
    /// The set bits of the whole pairs of vectors of <paramref name="bytes"/>, 512-bit on AVX-512 where the runtime takes
    /// such vectors, 256-bit on AVX2, and how many bytes those are:
    /// each byte's two nibbles counted by a table shuffle, the bytes' counts summed by eight with a sum of absolute
    /// differences, in two accumulators. A popcount a word took 1.63 us a 64 KB bitmap, 8 bytes a cycle.
    /// </summary>
    /// <remarks>
    /// Of 64 to 127 bytes on AVX-512 the 512-bit pairs count none, and the words count them all. Sending them to the
    /// 256-bit pairs instead took a hundred bytes from 6.66 to 6.29 ns, but a test of the length here took a bitmap of
    /// 1 KB from 15.7 to 23.8 ns, the loop's code laid out otherwise, and a method of its own for them cost 6 % on 1 KB
    /// and 9 to 11 % on AVX2.
    /// </remarks>
    private static int CountNibbles(ReadOnlySpan<byte> bytes, out int counted)
    {
        ref byte from = ref MemoryMarshal.GetReference(bytes);
        if (Vector512.IsHardwareAccelerated && Avx512BW.IsSupported)
        {
            Vector512<byte> table = Vector512.Create(Vector128.Create((byte)0, 1, 1, 2, 1, 2, 2, 3, 1, 2, 2, 3, 2, 3, 3, 4));
            Vector512<byte> nibble = Vector512.Create((byte)0x0F);
            Vector512<ulong> first = Vector512<ulong>.Zero;
            Vector512<ulong> second = Vector512<ulong>.Zero;
            int at = 0;
            for (; at <= bytes.Length - 128; at += 128)
            {
                Vector512<byte> a = Vector512.LoadUnsafe(ref from, (nuint)at);
                Vector512<byte> b = Vector512.LoadUnsafe(ref from, (nuint)(at + 64));
                Vector512<byte> countsA = Avx512BW.Shuffle(table, a & nibble) + Avx512BW.Shuffle(table, (a.AsUInt16() >> 4).AsByte() & nibble);
                Vector512<byte> countsB = Avx512BW.Shuffle(table, b & nibble) + Avx512BW.Shuffle(table, (b.AsUInt16() >> 4).AsByte() & nibble);
                first += Avx512BW.SumAbsoluteDifferences(countsA, Vector512<byte>.Zero).AsUInt64();
                second += Avx512BW.SumAbsoluteDifferences(countsB, Vector512<byte>.Zero).AsUInt64();
            }

            counted = at;
            return (int)Vector512.Sum(first + second);
        }

        {
            Vector256<byte> table = Vector256.Create(Vector128.Create((byte)0, 1, 1, 2, 1, 2, 2, 3, 1, 2, 2, 3, 2, 3, 3, 4));
            Vector256<byte> nibble = Vector256.Create((byte)0x0F);
            Vector256<ulong> first = Vector256<ulong>.Zero;
            Vector256<ulong> second = Vector256<ulong>.Zero;
            int at = 0;
            for (; at <= bytes.Length - 64; at += 64)
            {
                Vector256<byte> a = Vector256.LoadUnsafe(ref from, (nuint)at);
                Vector256<byte> b = Vector256.LoadUnsafe(ref from, (nuint)(at + 32));
                Vector256<byte> countsA = Avx2.Shuffle(table, a & nibble) + Avx2.Shuffle(table, (a.AsUInt16() >> 4).AsByte() & nibble);
                Vector256<byte> countsB = Avx2.Shuffle(table, b & nibble) + Avx2.Shuffle(table, (b.AsUInt16() >> 4).AsByte() & nibble);
                first += Avx2.SumAbsoluteDifferences(countsA, Vector256<byte>.Zero).AsUInt64();
                second += Avx2.SumAbsoluteDifferences(countsB, Vector256<byte>.Zero).AsUInt64();
            }

            counted = at;
            return (int)Vector256.Sum(first + second);
        }
    }

    /// <summary>Bytes <see cref="CountBlocks"/> counts at a time: four vectors.</summary>
    private const int CountBlock = 4 * 16;

    /// <summary>
    /// The set bits of the whole <see cref="CountBlock"/>-byte blocks of <paramref name="bytes"/>,
    /// and how many bytes those blocks are.
    /// </summary>
    /// <remarks>
    /// On arm64 a scalar population count moves each word into a vector register and back; this
    /// counts sixteen bytes to an instruction and folds the counts into halfword lanes, in four
    /// accumulators so that no fold waits on the one before. A lane gains at most sixteen a block,
    /// so the lanes are summed every 4 096 blocks, before one could overflow.
    /// </remarks>
    private static int CountBlocks(ReadOnlySpan<byte> bytes, out int counted)
    {
        ref byte start = ref MemoryMarshal.GetReference(bytes);
        int blocks = bytes.Length / CountBlock;
        long total = 0;
        int block = 0;
        while (block < blocks)
        {
            int stop = Math.Min(blocks, block + 4_096);
            Vector128<ushort> a = Vector128<ushort>.Zero;
            Vector128<ushort> b = Vector128<ushort>.Zero;
            Vector128<ushort> c = Vector128<ushort>.Zero;
            Vector128<ushort> d = Vector128<ushort>.Zero;
            for (; block < stop; block++)
            {
                nuint at = (nuint)(block * CountBlock);
                a = AdvSimd.AddPairwiseWideningAndAdd(a, AdvSimd.PopCount(Vector128.LoadUnsafe(ref start, at)));
                b = AdvSimd.AddPairwiseWideningAndAdd(b, AdvSimd.PopCount(Vector128.LoadUnsafe(ref start, at + 16)));
                c = AdvSimd.AddPairwiseWideningAndAdd(c, AdvSimd.PopCount(Vector128.LoadUnsafe(ref start, at + 32)));
                d = AdvSimd.AddPairwiseWideningAndAdd(d, AdvSimd.PopCount(Vector128.LoadUnsafe(ref start, at + 48)));
            }

            total += AdvSimd.Arm64.AddAcrossWidening(a).ToScalar() + AdvSimd.Arm64.AddAcrossWidening(b).ToScalar()
                + AdvSimd.Arm64.AddAcrossWidening(c).ToScalar() + AdvSimd.Arm64.AddAcrossWidening(d).ToScalar();
        }

        counted = blocks * CountBlock;
        return (int)total;
    }

    /// <summary>
    /// Copies <paramref name="count"/> bits from <paramref name="source"/> at
    /// <paramref name="sourceStart"/> to <paramref name="destination"/> at
    /// <paramref name="destinationStart"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The destination is written a byte at a time, not a bit. Once the destination is byte
    /// aligned -- which costs at most seven bits of head -- each output byte is eight source bits
    /// read as one unaligned pair and shifted into place, whatever the source's own alignment.
    /// The destination byte is assigned rather than or-ed into, so the caller need not hand over a
    /// cleared buffer.
    /// </para>
    /// <para>
    /// The second source byte of a pair is read only when the shift needs it, and when it does,
    /// the caller's promise that <paramref name="count"/> bits are readable is exactly what puts
    /// it in range: the last whole output byte ends at source bit
    /// <c>sourceStart + 8 * wholeBytes - 1</c>, whose byte index is the one the pair's high half
    /// reads.
    /// </para>
    /// </remarks>
    /// <param name="source">The source bitmap.</param>
    /// <param name="sourceStart">First source bit.</param>
    /// <param name="destination">The destination bitmap.</param>
    /// <param name="destinationStart">First destination bit.</param>
    /// <param name="count">How many bits; zero and negative are no-ops.</param>
    internal static void CopyRange(
        ReadOnlySpan<byte> source, int sourceStart, Span<byte> destination, int destinationStart,
        int count)
    {
        if (count <= 0)
        {
            return;
        }

        // The head, bit by bit, until the destination lands on a byte boundary.
        int copied = 0;
        while (copied < count && ((destinationStart + copied) & 7) != 0)
        {
            CopyOne(source, sourceStart + copied, destination, destinationStart + copied);
            copied++;
        }

        int wholeBytes = (count - copied) >> 3;
        if (wholeBytes > 0)
        {
            int destinationByte = (destinationStart + copied) >> 3;
            int sourceBit = sourceStart + copied;
            int sourceByte = sourceBit >> 3;
            int shift = sourceBit & 7;

            if (shift == 0)
            {
                source.Slice(sourceByte, wholeBytes).CopyTo(destination.Slice(destinationByte, wholeBytes));
            }
            else
            {
                // Thirty-two output bytes a step where vectors are the machine's: four words of source
                // shifted, each with the word after it, loaded eight bytes on, for the bits the shift
                // brings in; its reads end eight bytes short of the last byte the pairs below read.
                int b = 0;
                if (Vector256.IsHardwareAccelerated && wholeBytes >= 40)
                {
                    ref byte from = ref Unsafe.Add(ref MemoryMarshal.GetReference(source), sourceByte);
                    ref byte to = ref Unsafe.Add(ref MemoryMarshal.GetReference(destination), destinationByte);
                    if ((uint)(sourceByte + wholeBytes) >= (uint)source.Length || (uint)(destinationByte + wholeBytes) > (uint)destination.Length)
                    {
                        ThrowShortBitmap(destination.Length, count);
                    }

                    for (; b + 40 <= wholeBytes; b += 32)
                    {
                        Vector256<ulong> words = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, b)).AsUInt64();
                        Vector256<ulong> after = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, b + 8)).AsUInt64();
                        ((words >> shift) | (after << (64 - shift))).AsByte().StoreUnsafe(ref Unsafe.Add(ref to, b));
                    }
                }

                // Eight output bytes at a time: the next eight source bytes as a word, shifted, and
                // the byte after them for the bits the shift brings in. The last word reads the
                // byte the last pair below would, so the reads end where the bytes' did.
                for (; b + 8 <= wholeBytes; b += 8)
                {
                    ulong word = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(sourceByte + b, 8));
                    ulong next = source[sourceByte + b + 8];
                    BinaryPrimitives.WriteUInt64LittleEndian(
                        destination.Slice(destinationByte + b, 8), (word >> shift) | (next << (64 - shift)));
                }

                for (; b < wholeBytes; b++)
                {
                    int pair = source[sourceByte + b] | (source[sourceByte + b + 1] << 8);
                    destination[destinationByte + b] = (byte)(pair >> shift);
                }
            }

            copied += wholeBytes << 3;
        }

        // The tail, bit by bit again: fewer than eight of them by construction.
        for (; copied < count; copied++)
        {
            CopyOne(source, sourceStart + copied, destination, destinationStart + copied);
        }
    }

    /// <summary>Copies one bit, setting or clearing the destination to match.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyOne(
        ReadOnlySpan<byte> source, int sourceBit, Span<byte> destination, int destinationBit)
    {
        int bit = (source[sourceBit >> 3] >> (sourceBit & 7)) & 1;
        int at = destinationBit >> 3;
        int mask = 1 << (destinationBit & 7);
        destination[at] = (byte)((destination[at] & ~mask) | (bit == 0 ? 0 : mask));
    }

    /// <summary>Sets <paramref name="count"/> bits from <paramref name="start"/>.</summary>
    /// <param name="bits">The bitmap; the caller has sized it.</param>
    /// <param name="start">First bit.</param>
    /// <param name="count">How many bits; zero and negative are no-ops.</param>
    internal static void SetRange(Span<byte> bits, int start, int count)
    {
        if (count <= 0)
        {
            return;
        }

        int firstByte = start >> 3;
        int lastBit = start + count - 1;
        int lastByte = lastBit >> 3;
        byte firstMask = (byte)(0xFF << (start & 7));
        byte lastMask = (byte)(0xFF >> (7 - (lastBit & 7)));

        if (firstByte == lastByte)
        {
            bits[firstByte] |= (byte)(firstMask & lastMask);
            return;
        }

        bits[firstByte] |= firstMask;
        if (lastByte > firstByte + 1)
        {
            bits.Slice(firstByte + 1, lastByte - firstByte - 1).Fill(0xFF);
        }

        bits[lastByte] |= lastMask;
    }

    /// <summary>Clears <paramref name="count"/> bits from <paramref name="start"/>.</summary>
    /// <param name="bits">The bitmap; the caller has sized it.</param>
    /// <param name="start">First bit.</param>
    /// <param name="count">How many bits; zero and negative are no-ops.</param>
    internal static void ClearRange(Span<byte> bits, int start, int count)
    {
        if (count <= 0)
        {
            return;
        }

        int firstByte = start >> 3;
        int lastBit = start + count - 1;
        int lastByte = lastBit >> 3;
        byte firstMask = (byte)(0xFF << (start & 7));
        byte lastMask = (byte)(0xFF >> (7 - (lastBit & 7)));

        if (firstByte == lastByte)
        {
            bits[firstByte] &= (byte)~(firstMask & lastMask);
            return;
        }

        bits[firstByte] &= (byte)~firstMask;
        if (lastByte > firstByte + 1)
        {
            bits.Slice(firstByte + 1, lastByte - firstByte - 1).Clear();
        }

        bits[lastByte] &= (byte)~lastMask;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowShortBitmap(int bytes, int values) =>
        throw new ArgumentException($"A bitmap of {bytes} bytes cannot hold {values} values.");

    /// <summary>Sets or clears <paramref name="count"/> bits from <paramref name="start"/>.</summary>
    /// <param name="bits">The bitmap.</param>
    /// <param name="start">First bit.</param>
    /// <param name="count">How many bits.</param>
    /// <param name="value">What to write.</param>
    internal static void FillRange(Span<byte> bits, int start, int count, bool value)
    {
        if (value)
        {
            SetRange(bits, start, count);
        }
        else
        {
            ClearRange(bits, start, count);
        }
    }
}
