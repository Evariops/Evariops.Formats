using System.Globalization;

namespace SimdJson.Internal;

/// <summary>Writes a finite double in the shortest form that parses back to it, byte for byte as <c>double.TryFormat</c>.</summary>
internal static class DoubleFormatter
{
    /// <summary>Longest output: <c>-1.7976931348623157E+308</c> is 24 bytes.</summary>
    public const int MaxLength = 32;

    /// <summary>Formats <paramref name="value"/> (finite) into <paramref name="destination"/> (at least <see cref="MaxLength"/> bytes).</summary>
    /// <returns>The bytes written.</returns>
    public static int Format(double value, Span<byte> destination)
    {
        value.TryFormat(destination, out int written, default, CultureInfo.InvariantCulture);
        return written;
    }
}
