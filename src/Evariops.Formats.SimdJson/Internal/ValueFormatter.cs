using System.Buffers.Binary;
using System.Buffers.Text;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// The usual decimals and dates, written eight digits at a time: the same bytes as Utf8Formatter and
/// <c>DateTime.TryFormat("O")</c>, which write all the others.
/// </summary>
internal static class ValueFormatter
{
    /// <summary>The room that both methods need: they write whole registers, past the end of the value.</summary>
    public const int Room = 40;

    private const uint DaysIn400Years = 146_097;
    private const uint YearMultiplier = 2_939_745;   // 2^32 / 1461, the days in 4 years, rounded up

    /// <summary>Writes a decimal with its scale.</summary>
    /// <returns>The bytes written, 0 for a value to write another way: zero, more than 64 bits of digits, or more than 8 decimals.</returns>
    public static int TryWrite(decimal value, Span<byte> destination)
    {
        var bits = default(FourInts);
        decimal.GetBits(value, bits);
        ulong digits = (uint)bits[0] | ((ulong)(uint)bits[1] << 32);
        int scale = (bits[3] >> 16) & 0xFF;
        if (bits[2] != 0 || digits == 0 || scale > 8)
        {
            return 0;
        }
        destination[0] = (byte)'-';
        int position = (int)((uint)bits[3] >> 31);   // the sign bit: keeps the '-', or writes over it
        if (digits < 100_000_000 && scale is > 0 and < 8)
        {
            // All the digits at once, with a zero at least before the point; those after it are then written again, one byte further.
            int count = Math.Max(DoubleFormatter.DigitCount(digits), scale + 1), before = count - scale;
            ulong all = DoubleFormatter.EightDigits((uint)digits) >> (8 * (8 - count));
            BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(position), all);
            BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(position + before), ((all >> (8 * before)) << 8) | '.');
            return position + count + 1;
        }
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
        // The date as DateTime computes it (Neri and Schneider's algorithm), but for its three results in registers: years start
        // in March, so that the day that some years have more is the last one.
        ulong ticks = (ulong)value.Ticks;
        uint quarters = ((uint)(ticks / (TimeSpan.TicksPerHour * 6)) | 3) + 1224, century = quarters / DaysIn400Years;
        ulong years = Math.BigMul(YearMultiplier, (quarters - (century * DaysIn400Years)) | 3);
        uint dayOfYear = (uint)years / (YearMultiplier * 4), monthAndDay = (2141 * dayOfYear) + 197913;
        uint next = dayOfYear >= 306 ? 1u : 0;   // January and February
        uint year = (100 * century) + (uint)(years >> 32) + next, month = (monthAndDay >> 16) - (12 * next), day = ((monthAndDay & 0xFFFF) / 2141) + 1;

        ticks %= TimeSpan.TicksPerDay;
        uint seconds = (uint)(ticks / TimeSpan.TicksPerSecond);
        uint fraction = (uint)(ticks - (seconds * (ulong)TimeSpan.TicksPerSecond));
        uint minutes = seconds / 60, hours = minutes / 60;
        seconds -= minutes * 60;
        minutes -= hours * 60;
        if (ByteMask.HasShuffle)
        {
            // Seven numbers of two digits: the tens, the units, then their places between the separators.
            uint hundreds = year / 100;
            Vector128<ushort> numbers = FreshVector.Create(hundreds | ((year - (hundreds * 100)) << 16) | ((ulong)(month | (day << 16)) << 32), hours | (minutes << 16) | ((ulong)seconds << 32)).AsUInt16();
            Vector128<ushort> tens = (numbers * Vector128.Create((ushort)103)) >>> 10;
            Vector128<byte> digits = (tens | ((numbers - (tens * Vector128.Create((ushort)10))) << 8)).AsByte();
            const byte None = 0x80;
            (Vector128.ShuffleNative(digits, Vector128.Create(0, 1, 2, 3, None, 4, 5, None, 6, 7, None, 8, 9, None, 10, 11)) | Vector128.Create("0000-00-00T00:00"u8)).CopyTo(text);
            BinaryPrimitives.WriteUInt32LittleEndian(text.Slice(16), ':' | ((digits.AsUInt32().GetElement(3) & 0xFFFF) << 8) | 0x303000);
        }
        else
        {
            // yyyyMMdd and HHmmss00, eight digits each, spread around their separators.
            ulong date = DoubleFormatter.EightDigits((year * 10_000) + (month * 100) + day);
            ulong time = DoubleFormatter.EightDigits((hours * 1_000_000) + (minutes * 10_000) + (seconds * 100));
            BinaryPrimitives.WriteUInt32LittleEndian(text, (uint)date);
            BinaryPrimitives.WriteUInt32LittleEndian(text.Slice(4), '-' | (((uint)(date >> 32) & 0xFFFF) << 8) | ((uint)'-' << 24));
            BinaryPrimitives.WriteUInt32LittleEndian(text.Slice(8), (uint)(date >> 48) | ((uint)'T' << 16));
            BinaryPrimitives.WriteUInt32LittleEndian(text.Slice(11), (uint)(time & 0xFFFF) | ((uint)':' << 16));
            BinaryPrimitives.WriteUInt32LittleEndian(text.Slice(14), (uint)((time >> 16) & 0xFFFF) | ((uint)':' << 16));
            BinaryPrimitives.WriteUInt16LittleEndian(text.Slice(17), (ushort)(time >> 32));
        }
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

    /// <summary>Writes a date in ISO 8601, without the trailing zeros of its fraction, with its offset.</summary>
    /// <param name="value">The date.</param>
    /// <param name="destination">Where to write it.</param>
    /// <returns>The bytes written.</returns>
    public static int Write(DateTimeOffset value, Span<byte> destination)
    {
        int length = Write(value.DateTime, destination);   // without a kind: nothing after the time
        // Without a branch on the sign, which looks random.
        int offset = value.TotalOffsetMinutes, negative = offset >> 31;
        uint minutes = (uint)((offset ^ negative) - negative), hours = minutes / 60;
        // hh0mm: the five last digits, after the sign, with a colon in place of the zero.
        ulong digits = DoubleFormatter.EightDigits((hours * 1000) + minutes - (hours * 60)) >> 24 << 8;
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(length), digits | (uint)('+' + (negative & ('-' - '+'))) | ((ulong)(':' ^ '0') << 24));
        return length + 6;
    }

    /// <summary>From 13 digits on, integers are written sixteen digits at a time; .NET is as fast for the shorter ones.</summary>
    public const ulong LongInteger = 1_000_000_000_000;

    /// <summary>Writes an integer, the fastest from <see cref="LongInteger"/> on.</summary>
    /// <param name="value">The integer.</param>
    /// <param name="destination">Where to write it: 20 bytes at least.</param>
    /// <returns>The bytes written.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int WriteLong(long value, Span<byte> destination)
    {
        ulong magnitude = value < 0 ? 0 - (ulong)value : (ulong)value;
        if (!ByteMask.HasShuffle || magnitude < LongInteger)
        {
            Utf8Formatter.TryFormat(value, destination, out int written);
            return written;
        }
        destination[0] = (byte)'-';   // written over when there is no sign
        int sign = (int)((ulong)value >> 63);
        return sign + WriteDigits(magnitude, destination.Slice(sign));
    }

    /// <summary>Writes an integer, as <see cref="WriteLong(long, Span{byte})"/> does.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int WriteLong(ulong value, Span<byte> destination)
    {
        if (!ByteMask.HasShuffle)
        {
            Utf8Formatter.TryFormat(value, destination, out int written);
            return written;
        }
        return WriteDigits(value, destination);
    }

    /// <summary>Writes an integer of 9 digits or more.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteDigits(ulong value, Span<byte> destination)
    {
        const ulong Sixteen = 10_000_000_000_000_000;
        ulong top = 0;
        if (value >= Sixteen)
        {
            top = value / Sixteen;
            value -= top * Sixteen;
        }
        ulong high = value / 100_000_000;
        Vector128<byte> digits = DoubleFormatter.SixteenDigits((uint)high, (uint)(value - (high * 100_000_000)));
        if (top != 0)
        {
            int count = WriteInteger(top, destination);
            digits.CopyTo(destination.Slice(count));
            return count + 16;
        }
        // The zeros in front are shifted out.
        int zeros = 8 - DoubleFormatter.DigitCount(high);
        Vector128.ShuffleNative(digits, Vector128<byte>.Indices + Vector128.Create((byte)zeros)).CopyTo(destination);
        return 16 - zeros;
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
