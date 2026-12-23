using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// The usual decimals and dates, written eight digits at a time: the same bytes as Utf8Formatter and
/// <c>DateTime.TryFormat("O")</c>, which write all the others.
/// </summary>
internal static class ValueFormatter
{
    /// <summary>The room that both methods need: they write whole registers, past the end of the value.</summary>
    public const int Room = 40;

    /// <summary>Writes a decimal with its scale.</summary>
    /// <returns>The bytes written, 0 for a value to write another way: zero, more than 64 bits of digits, or more than 8 decimals.</returns>
    public static int TryWrite(decimal value, Span<byte> destination)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        ulong digits = (uint)bits[0] | ((ulong)(uint)bits[1] << 32);
        int scale = (bits[3] >> 16) & 0xFF;
        if (bits[2] != 0 || digits == 0 || scale > 8)
        {
            return 0;
        }
        destination[0] = (byte)'-';
        int position = (int)((uint)bits[3] >> 31);   // the sign bit: keeps the '-', or writes over it
        ulong unit = DoubleFormatter.PowersOfTen[scale];
        ulong whole = digits / unit;
        position += WriteInteger(whole, destination.Slice(position));
        if (scale != 0)
        {
            ulong fraction = DoubleFormatter.EightDigits((uint)(digits - (whole * unit))) >> (8 * (8 - scale));
            destination[position] = (byte)'.';
            BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(position + 1), fraction);
            position += scale + 1;
        }
        return position;
    }

    /// <summary>Writes a date in ISO 8601, without the trailing zeros of its fraction, with a Z when it is in UTC.</summary>
    /// <param name="value">The date, not <see cref="DateTimeKind.Local"/>, whose offset is not written.</param>
    /// <param name="destination">Where to write it.</param>
    /// <returns>The bytes written.</returns>
    public static int Write(DateTime value, Span<byte> destination)
    {
        Span<byte> text = destination.Slice(0, Room);
        value.Deconstruct(out int year, out int month, out int day);
        ulong ticks = (ulong)value.Ticks % TimeSpan.TicksPerDay;
        uint seconds = (uint)(ticks / TimeSpan.TicksPerSecond);
        uint fraction = (uint)(ticks - (seconds * (ulong)TimeSpan.TicksPerSecond));
        uint minutes = seconds / 60, hours = minutes / 60;

        // yyyyMMdd and HHmmss00, eight digits each, spread around their separators.
        ulong date = DoubleFormatter.EightDigits((uint)((year * 10_000) + (month * 100) + day));
        ulong time = DoubleFormatter.EightDigits((hours * 1_000_000) + ((minutes - (hours * 60)) * 10_000) + ((seconds - (minutes * 60)) * 100));
        BinaryPrimitives.WriteUInt32LittleEndian(text, (uint)date);
        BinaryPrimitives.WriteUInt32LittleEndian(text.Slice(4), '-' | (((uint)(date >> 32) & 0xFFFF) << 8) | ((uint)'-' << 24));
        BinaryPrimitives.WriteUInt32LittleEndian(text.Slice(8), (uint)(date >> 48) | ((uint)'T' << 16));
        BinaryPrimitives.WriteUInt32LittleEndian(text.Slice(11), (uint)(time & 0xFFFF) | ((uint)':' << 16));
        BinaryPrimitives.WriteUInt32LittleEndian(text.Slice(14), (uint)((time >> 16) & 0xFFFF) | ((uint)':' << 16));
        BinaryPrimitives.WriteUInt16LittleEndian(text.Slice(17), (ushort)(time >> 32));
        int length = 19;
        if (fraction != 0)
        {
            // Seven digits and a zero: the bytes above the last digit that is not '0' are the zeros to drop.
            ulong digits = DoubleFormatter.EightDigits(fraction * 10);
            text[19] = (byte)'.';
            BinaryPrimitives.WriteUInt64LittleEndian(text.Slice(20), digits);
            length = 28 - (BitOperations.LeadingZeroCount(digits ^ 0x3030303030303030UL) >> 3);
        }
        text[length] = (byte)'Z';
        return length + (value.Kind == DateTimeKind.Utc ? 1 : 0);
    }

    /// <summary>Writes an integer, and up to 7 bytes past the end it returns.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteInteger(ulong value, Span<byte> destination)
    {
        if (value >= 100_000_000)
        {
            return WriteLongInteger(value, destination);
        }
        // Its eight digits in a register, the leading zeros shifted out: no loop, no branch on the length.
        int count = DoubleFormatter.DigitCount(value | 1);
        BinaryPrimitives.WriteUInt64LittleEndian(destination, DoubleFormatter.EightDigits((uint)value) >> (8 * (8 - count)));
        return count;
    }

    private static int WriteLongInteger(ulong value, Span<byte> destination)
    {
        ulong high = value / 100_000_000;
        int count = WriteInteger(high, destination);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(count), DoubleFormatter.EightDigits((uint)(value - (high * 100_000_000))));
        return count + 8;
    }
}
