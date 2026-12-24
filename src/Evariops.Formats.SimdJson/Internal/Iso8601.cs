using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// ISO 8601 dates and times, read and written as System.Text.Json does, so that both libraries accept the same strings
/// and produce the same values.
/// </summary>
/// <remarks>
/// Accepted (ISO 8601-1:2019 extended format, a subset; TZD is <c>Z</c>, <c>±hh</c> or <c>±hh:mm</c>):
/// <c>YYYY-MM-DD</c>, <c>YYYY-MM-DDThh:mm</c>, <c>YYYY-MM-DDThh:mm:ss</c>, <c>YYYY-MM-DDThh:mm:ss.s</c> (1 to 16 fraction
/// digits, the first 7 kept), each of the last three optionally followed by a TZD. No spaces, a capital <c>T</c>.
/// </remarks>
internal static class Iso8601
{
    private const int MaxFractionDigits = 16; // read
    private const int KeptFractionDigits = 7; // DateTime resolution
    private const int MaxOffsetHours = 14;

    /// <summary>
    /// Whether 24:00 (ISO 8601's end of the day, nothing after the hour) reads as midnight of the next day, as
    /// System.Text.Json reads it from version 11; version 10 rejects hour 24. The rule follows the runtime that runs the
    /// code, whose System.Text.Json a build for .NET 10 also meets when it runs on .NET 11.
    /// </summary>
#if NET11_0_OR_GREATER
    private const bool EndOfDayIsNextMidnight = true;
#else
    private static readonly bool EndOfDayIsNextMidnight = Environment.Version.Major >= 11;
#endif

    private struct Parts
    {
        public int Year, Month, Day, Hour, Minute, Second, Fraction, OffsetHours, OffsetMinutes;
        public byte OffsetToken; // 0, 'Z', '+' or '-'
        public bool DateOnly;
    }

    /// <summary>
    /// Drops the trailing zeros of the 7-digit fraction of a round-trip ("O") date (and the period if they are all zeros),
    /// keeping the offset after it. Returns the new length.
    /// </summary>
    public static int TrimFraction(Span<byte> text)
    {
        // yyyy-MM-ddTHH:mm:ss.fffffff[Z|+hh:mm]: the period at 19, the fraction at 20..26.
        const int Period = 19;
        const int FractionEnd = Period + 1 + KeptFractionDigits;
        if (text.Length < FractionEnd || text[Period] != (byte)'.')
        {
            return text.Length;
        }
        int end = FractionEnd;
        while (end > Period + 1 && text[end - 1] == (byte)'0')
        {
            end--;
        }
        if (end == Period + 1)
        {
            end = Period;
        }
        Span<byte> suffix = text.Slice(FractionEnd);
        suffix.CopyTo(text.Slice(end));
        return end + suffix.Length;
    }

    public static bool TryParse(ReadOnlySpan<byte> source, out DateTime value)
    {
        if (TryParseUsual(source, out long ticks, out byte token, out _) && token is 0 or (byte)'Z')
        {
            value = new DateTime(ticks, token == 0 ? DateTimeKind.Unspecified : DateTimeKind.Utc);
            return true;
        }
        if (!TryParseParts(source, out Parts parts))
        {
            value = default;
            return false;
        }
        if (parts.OffsetToken == (byte)'Z')
        {
            return TryCreateDateTime(parts, DateTimeKind.Utc, out value);
        }
        if (parts.OffsetToken != 0)
        {
            if (!TryCreateDateTimeOffset(parts, out DateTimeOffset offset))
            {
                value = default;
                return false;
            }
            value = offset.LocalDateTime;
            return true;
        }
        return TryCreateDateTime(parts, DateTimeKind.Unspecified, out value);
    }

    public static bool TryParse(ReadOnlySpan<byte> source, out DateTimeOffset value)
    {
        if (TryParseUsual(source, out long ticks, out byte token, out int offset) && token != 0)
        {
            return TryCreate(ticks, new TimeSpan(offset * TimeSpan.TicksPerMinute), out value);
        }
        if (!TryParseParts(source, out Parts parts))
        {
            value = default;
            return false;
        }
        if (parts.OffsetToken != 0)
        {
            return TryCreateDateTimeOffset(parts, out value);
        }
        // No offset: local time.
        if (!TryCreateDateTime(parts, DateTimeKind.Local, out DateTime local))
        {
            value = default;
            return false;
        }
        return TryCreate(local.Ticks, TimeZoneInfo.Local.GetUtcOffset(local), out value);
    }

    /// <summary><c>new DateTimeOffset(ticks, offset)</c> without its exception when the UTC time is out of range.</summary>
    private static bool TryCreate(long ticks, TimeSpan offset, out DateTimeOffset value)
    {
        long utc = ticks - offset.Ticks;
        if ((ulong)utc > (ulong)DateTime.MaxValue.Ticks)
        {
            value = default;
            return false;
        }
        value = new DateTimeOffset(ticks, offset);
        return true;
    }

    public static bool TryParse(ReadOnlySpan<byte> source, out DateOnly value)
    {
        if (source.Length == 10)
        {
            // The digits become their values and the separators zero: a byte that is not what it must be has a bit of the mask.
            ulong digits = BinaryPrimitives.ReadUInt64LittleEndian(source) ^ 0x2D30302D30303030;   // 0000-00-
            uint last = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(8)) ^ 0x3030u;
            if (((digits | (digits + 0x0006060006060606)) & 0xFFF0F0FFF0F0F0F0) == 0 && ((last | (last + 0x0606)) & 0xFFFFF0F0) == 0)
            {
                ulong pairs = (digits * 10) + (digits >> 8);   // the number of two digits that starts at each byte
                int year = ((int)(pairs & 0xFF) * 100) + (int)((pairs >> 16) & 0xFF), month = (int)((pairs >> 40) & 0xFF);
                int day = (int)(((last & 0xFF) * 10) + (last >> 8));
                if (IsDate(year, month, day))
                {
                    value = DateOnly.FromDayNumber(DayNumber(year, month, day));
                    return true;
                }
            }
        }
        if (TryParseParts(source, out Parts parts) && parts.DateOnly && TryCreateDateTime(parts, DateTimeKind.Unspecified, out DateTime date))
        {
            value = DateOnly.FromDateTime(date);
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>
    /// Parses the usual forms: <c>YYYY-MM-DDThh:mm:ss</c>, then 1 to 7 fraction digits or none, then <c>Z</c>, <c>±hh:mm</c> or
    /// nothing.
    /// </summary>
    /// <param name="source">The text.</param>
    /// <param name="ticks">The date and time, as written.</param>
    /// <param name="token">0, 'Z', '+' or '-'.</param>
    /// <param name="offset">The offset in minutes, with its sign.</param>
    /// <returns>false for any other text, valid or not: <see cref="TryParseParts"/> tells.</returns>
    private static bool TryParseUsual(ReadOnlySpan<byte> source, out long ticks, out byte token, out int offset)
    {
        ticks = 0;
        token = 0;
        offset = 0;
        if (!Ssse3.IsSupported || source.Length < 19)   // not measured on ARM64
        {
            return false;
        }
        // The digits become their values and the separators zero, in the first 16 bytes and in the last 16 of the 19: a byte
        // that is not what it must be is above its limit.
        Vector128<byte> first = Vector128.Create(source) ^ Vector128.Create("0000-00-00T00:00"u8);
        Vector128<byte> last = Vector128.Create(source.Slice(3)) ^ Vector128.Create("0-00-00T00:00:00"u8);
        if ((Vector128.LessThanOrEqual(first, Vector128.Create((byte)9, 9, 9, 9, 0, 9, 9, 0, 9, 9, 0, 9, 9, 0, 9, 9))
            & Vector128.LessThanOrEqual(last, Vector128.Create((byte)9, 0, 9, 9, 0, 9, 9, 0, 9, 9, 0, 9, 9, 0, 9, 9))) != Vector128<byte>.AllBitsSet)
        {
            return false;
        }
        const byte None = 0xFF;   // no byte: a zero
        Vector128<ushort> digits = (Vector128.Shuffle(first, Vector128.Create(0, 1, 2, 3, 5, 6, 8, 9, 11, 12, 14, 15, None, None, None, None))
            | Vector128.Shuffle(last, Vector128.Create(None, None, None, None, None, None, None, None, None, None, None, None, 14, 15, None, None))).AsUInt16();
        Vector128<ulong> pairs = (((digits & Vector128.Create((ushort)0xFF)) * Vector128.Create((ushort)10)) + (digits >> 8)).AsUInt64();
        ulong date = pairs.ToScalar(), time = pairs.GetElement(1);
        int year = ((int)(date & 0xFF) * 100) + (int)((date >> 16) & 0xFF), month = (int)((date >> 32) & 0xFF), day = (int)(date >> 48);
        uint hour = (uint)(time & 0xFF), minute = (uint)((time >> 16) & 0xFF), second = (uint)(time >> 32);
        if (!IsDate(year, month, day) || hour > 23 || minute > 59 || second > 59)
        {
            return false;
        }

        int end = source.Length;
        if (source[end - 1] == (byte)'Z')
        {
            token = (byte)'Z';
            end--;
        }
        else if (end >= 25 && ((source[end - 6] - '+') & ~('-' - '+')) == 0 && source[end - 3] == (byte)':')
        {
            if (!TwoDigits(source, end - 5, out int hours) || !TwoDigits(source, end - 2, out int minutes) || minutes > 59
                || (hours * 60) + minutes > MaxOffsetHours * 60)
            {
                return false;
            }
            end -= 6;
            token = source[end];
            int negative = -((token >> 2) & 1);   // of '+' and '-'; without a branch, since the sign looks random
            offset = (((hours * 60) + minutes) ^ negative) - negative;
        }

        uint fraction = 0;
        if (end != 19 && !TryParseFraction(source, 19, end, out fraction))
        {
            return false;
        }
        ticks = (DayNumber(year, month, day) * TimeSpan.TicksPerDay) + (((hour * 3600) + (minute * 60) + second) * TimeSpan.TicksPerSecond) + fraction;
        return true;
    }

    /// <summary>Parses the usual forms of a time: <c>hh:mm:ss</c>, less than a day, then 1 to 7 fraction digits or none.</summary>
    /// <returns>false for any other text, valid or not.</returns>
    public static bool TryParseUsualTime(ReadOnlySpan<byte> source, out long ticks)
    {
        ticks = 0;
        if (source.Length < 8)
        {
            return false;
        }
        ulong digits = BinaryPrimitives.ReadUInt64LittleEndian(source) ^ 0x30303A30303A3030;   // 00:00:00, as for a DateOnly
        ulong pairs = (digits * 10) + (digits >> 8);
        uint hour = (uint)(pairs & 0xFF), minute = (uint)(pairs >> 24) & 0xFF, second = (uint)(pairs >> 48) & 0xFF, fraction = 0;
        if (((digits | (digits + 0x0606000606000606)) & 0xF0F0FFF0F0FFF0F0) != 0 || hour > 23 || minute > 59 || second > 59
            || (source.Length != 8 && !TryParseFraction(source, 8, source.Length, out fraction)))
        {
            return false;
        }
        ticks = (((hour * 3600) + (minute * 60) + second) * TimeSpan.TicksPerSecond) + fraction;
        return true;
    }

    /// <summary>Parses a period and 1 to 7 digits, in ticks, from <paramref name="start"/> (at least 8) to <paramref name="end"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryParseFraction(ReadOnlySpan<byte> source, int start, int end, out uint fraction)
    {
        int count = end - start - 1;
        fraction = 0;
        if ((uint)(count - 1) >= KeptFractionDigits || source[start] != (byte)'.')
        {
            return false;
        }
        // The last bytes of the 8 that end with the fraction; the others make zeros.
        ulong text = (BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(end - 8)) ^ 0x3030303030303030) & (ulong.MaxValue << (64 - (8 * count)));
        if (((text | (text + 0x0606060606060606)) & 0xF0F0F0F0F0F0F0F0) != 0)
        {
            return false;
        }
        fraction = NumberParser.ParseEightDigits(text) * PowersOfTen[KeptFractionDigits - count];
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDate(int year, int month, int day)
        => year != 0 && (uint)(month - 1) < 12 && ((uint)(day - 1) < 28 || (uint)(day - 1) < DateTime.DaysInMonth(year, month));

    /// <summary>The days from 0001-01-01 to a date that <see cref="IsDate"/> accepts.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DayNumber(int year, int month, int day)
    {
        // Years start in March, so that the leap day ends them: 0001-01-01 is the day 306 of the year 0. (979m - 2919) / 32 gives
        // the days before each month from March, 3, to February, 14 (C. Neri, L. Schneider, Euclidean affine functions, 2022).
        int early = month < 3 ? 1 : 0;
        uint years = (uint)(year - early), months = (uint)(month + (12 * early)), centuries = years / 100;
        return (int)((1461 * years / 4) - centuries + (centuries / 4) + (((979 * months) - 2919) / 32)) + day - 307;
    }

    private static ReadOnlySpan<uint> PowersOfTen => [1, 10, 100, 1000, 10_000, 100_000, 1_000_000];

    private static bool TryParseParts(ReadOnlySpan<byte> source, out Parts parts)
    {
        parts = default;
        if (source.Length < 10 || source.Length > 42)
        {
            return false;
        }

        // YYYY-MM-DD
        uint y0 = source[0] - (uint)'0', y1 = source[1] - (uint)'0', y2 = source[2] - (uint)'0', y3 = source[3] - (uint)'0';
        if (y0 > 9 || y1 > 9 || y2 > 9 || y3 > 9)
        {
            return false;
        }
        parts.Year = (int)((y0 * 1000) + (y1 * 100) + (y2 * 10) + y3);
        if (source[4] != (byte)'-' || !TwoDigits(source, 5, out parts.Month) || source[7] != (byte)'-' || !TwoDigits(source, 8, out parts.Day))
        {
            return false;
        }
        if (source.Length == 10)
        {
            parts.DateOnly = true;
            return true;
        }

        // Thh:mm
        if (source.Length < 16 || source[10] != (byte)'T' || source[13] != (byte)':'
            || !TwoDigits(source, 11, out parts.Hour) || !TwoDigits(source, 14, out parts.Minute))
        {
            return false;
        }
        if (source.Length == 16)
        {
            return true;
        }

        // A TZD or :ss
        switch (source[16])
        {
            case (byte)'Z':
                parts.OffsetToken = (byte)'Z';
                return source.Length == 17;
            case (byte)'+':
            case (byte)'-':
                parts.OffsetToken = source[16];
                return ParseOffset(ref parts, source.Slice(17));
            case (byte)':':
                break;
            default:
                return false;
        }
        if (source.Length < 19 || !TwoDigits(source, 17, out parts.Second))
        {
            return false;
        }
        if (source.Length == 19)
        {
            return true;
        }

        // A TZD or .s
        switch (source[19])
        {
            case (byte)'Z':
                parts.OffsetToken = (byte)'Z';
                return source.Length == 20;
            case (byte)'+':
            case (byte)'-':
                parts.OffsetToken = source[19];
                return ParseOffset(ref parts, source.Slice(20));
            case (byte)'.':
                break;
            default:
                return false;
        }
        if (source.Length < 21)
        {
            return false;
        }

        int index = 20;
        int digits = 0;
        int fractionEnd = Math.Min(index + MaxFractionDigits, source.Length);
        byte c;
        while (index < fractionEnd && (uint)((c = source[index]) - '0') <= 9)
        {
            if (digits < KeptFractionDigits)
            {
                parts.Fraction = (parts.Fraction * 10) + (c - '0');
                digits++;
            }
            index++;
        }
        if (parts.Fraction != 0)
        {
            while (digits < KeptFractionDigits)
            {
                parts.Fraction *= 10;
                digits++;
            }
        }
        if (index == source.Length)
        {
            return true;
        }

        // A TZD
        c = source[index++];
        switch (c)
        {
            case (byte)'Z':
                parts.OffsetToken = (byte)'Z';
                return index == source.Length;
            case (byte)'+':
            case (byte)'-':
                parts.OffsetToken = c;
                return ParseOffset(ref parts, source.Slice(index));
            default:
                return false;
        }
    }

    private static bool ParseOffset(ref Parts parts, ReadOnlySpan<byte> offset)
    {
        if (offset.Length < 2 || !TwoDigits(offset, 0, out parts.OffsetHours))
        {
            return false;
        }
        if (offset.Length == 2)
        {
            return true;
        }
        return offset.Length == 5 && offset[2] == (byte)':' && TwoDigits(offset, 3, out parts.OffsetMinutes);
    }

    private static bool TwoDigits(ReadOnlySpan<byte> source, int at, out int value)
    {
        uint d0 = source[at] - (uint)'0', d1 = source[at + 1] - (uint)'0';
        value = (int)((d0 * 10) + d1);
        return d0 <= 9 && d1 <= 9;
    }

    private static bool TryCreateDateTime(in Parts parts, DateTimeKind kind, out DateTime value)
    {
        value = default;
        if (!IsDate(parts.Year, parts.Month, parts.Day))
        {
            return false;
        }
        int hour = parts.Hour;
        bool endOfDay = EndOfDayIsNextMidnight && hour == 24 && parts.Minute == 0 && parts.Second == 0 && parts.Fraction == 0;
        if (endOfDay)
        {
            hour = 0;
        }
        if ((uint)hour > 23 || (uint)parts.Minute > 59 || (uint)parts.Second > 59)
        {
            return false;
        }
        int totalDays = DayNumber(parts.Year, parts.Month, parts.Day);
        if (endOfDay)
        {
            totalDays++;
        }
        long ticks = totalDays * TimeSpan.TicksPerDay;
        int totalSeconds = (hour * 3600) + (parts.Minute * 60) + parts.Second;
        ticks += totalSeconds * TimeSpan.TicksPerSecond;
        ticks += parts.Fraction;
        if (ticks > DateTime.MaxValue.Ticks)
        {
            return false;
        }
        value = new DateTime(ticks, kind);
        return true;
    }

    private static bool TryCreateDateTimeOffset(in Parts parts, out DateTimeOffset value)
    {
        value = default;
        if (!TryCreateDateTime(parts, DateTimeKind.Unspecified, out DateTime dateTime))
        {
            return false;
        }
        if ((uint)parts.OffsetHours > MaxOffsetHours || (uint)parts.OffsetMinutes > 59
            || (parts.OffsetHours == MaxOffsetHours && parts.OffsetMinutes != 0))
        {
            return false;
        }
        long offsetTicks = ((parts.OffsetHours * 3600L) + (parts.OffsetMinutes * 60L)) * TimeSpan.TicksPerSecond;
        if (parts.OffsetToken == (byte)'-')
        {
            offsetTicks = -offsetTicks;
        }
        return TryCreate(dateTime.Ticks, new TimeSpan(offsetTicks), out value);
    }
}
