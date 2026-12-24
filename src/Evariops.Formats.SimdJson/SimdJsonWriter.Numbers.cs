using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

public ref partial struct SimdJsonWriter
{
    /// <summary>The numbers of a list copied at a time.</summary>
    private const int CopiedNumbers = 64;

    /// <summary>
    /// Writes an array of numbers: the text that a call to <c>WriteNumber</c> for each of them gives, written eight at a time where
    /// the CPU can.
    /// </summary>
    /// <typeparam name="T">
    /// <see cref="byte"/>, <see cref="sbyte"/>, <see cref="short"/>, <see cref="ushort"/>, <see cref="int"/>, <see cref="uint"/>,
    /// <see cref="long"/>, <see cref="ulong"/>, <see cref="float"/>, <see cref="double"/> or <see cref="decimal"/>.
    /// </typeparam>
    /// <param name="values">The numbers.</param>
    /// <exception cref="ArgumentException">A number is NaN or infinite, which JSON cannot represent.</exception>
    /// <exception cref="SimdJsonException">The depth of the array exceeds the maximum (<see cref="SimdJsonError.DepthExceeded"/>).</exception>
    [MethodImpl(MethodImplOptions.NoInlining)] // inlined, its loop would be left with calls
    public void WriteNumbers<T>(scoped ReadOnlySpan<T> values)
        where T : unmanaged, INumber<T>
    {
        if (values.IsEmpty)
        {
            WriteEmptyArray();
            return;
        }
        WriteStartArray();
        if (values.Length >= NumberArrayFormatter.Smallest<T>())
        {
            WriteBatches(values, isFirst: true);
        }
        else
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (i != 0)
                {
                    WriteByte((byte)',');
                }
                WriteNumberAs(values[i]);
            }
        }
        WriteEndArray();
    }

    /// <summary>
    /// Writes an array of arrays of numbers, such as the coordinates of GeoJSON: the text that <c>WriteNumbers</c> gives for each of
    /// them, four pairs at a time where the CPU can.
    /// </summary>
    /// <param name="values">The arrays; a null one is written as <c>null</c>.</param>
    /// <exception cref="ArgumentException">A number is NaN or infinite, which JSON cannot represent.</exception>
    /// <exception cref="SimdJsonException">The depth of the arrays exceeds the maximum (<see cref="SimdJsonError.DepthExceeded"/>).</exception>
    public void WriteNumberArrays(double[]?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        WriteArrays(new ArrayOfArrays(values));
    }

    /// <summary><see cref="WriteNumberArrays(double[][])"/> for a list of arrays.</summary>
    /// <param name="values">The arrays.</param>
    /// <exception cref="ArgumentException">A number is NaN or infinite, which JSON cannot represent.</exception>
    /// <exception cref="SimdJsonException">The depth of the arrays exceeds the maximum (<see cref="SimdJsonError.DepthExceeded"/>).</exception>
    public void WriteNumberArrays(List<double[]?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        WriteArrays(new ListOfArrays(values));
    }

    /// <summary><see cref="WriteNumberArrays(double[][])"/> for a list of lists.</summary>
    /// <param name="values">The lists.</param>
    /// <exception cref="ArgumentException">A number is NaN or infinite, which JSON cannot represent.</exception>
    /// <exception cref="SimdJsonException">The depth of the arrays exceeds the maximum (<see cref="SimdJsonError.DepthExceeded"/>).</exception>
    public void WriteNumberArrays(List<List<double>?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        WriteArrays(new ListOfLists(values));
    }

    internal void WriteNumbersOrNull(double[]? values)
    {
        if (values is null)
        {
            WriteNull();
        }
        else
        {
            WriteNumbers<double>(values);
        }
    }

    private void WriteArrays<TArrays>(TArrays arrays)
        where TArrays : struct, INumberArrays
    {
        int count = arrays.Count;
        if (count == 0)
        {
            WriteEmptyArray();
            return;
        }
        WriteStartArray();
        int next = 0;
        while (true)
        {
            if (NumberArrayFormatter.IsSupported && count - next >= 4 && arrays.IsPair(next))
            {
                int length = NumberArrayFormatter.FormatPairs(arrays, next, Reserve(NumberArrayFormatter.Room), out int read);
                if (length < 0)
                {
                    ThrowNotFinite("values");
                }
                if (read != 0)
                {
                    CheckOneMoreLevel();
                    _position += length;
                    next += read;
                    if (next == count)
                    {
                        _position--; // no comma after the last one
                        break;
                    }
                    continue;
                }
            }
            arrays.Write(ref this, next++);
            if (next == count)
            {
                break;
            }
            WriteByte((byte)',');
        }
        WriteEndArray();
    }

    /// <summary><see cref="WriteNumbers{T}(ReadOnlySpan{T})"/> for the numbers of a list.</summary>
    /// <typeparam name="T">The type of the numbers.</typeparam>
    /// <param name="values">The numbers.</param>
    /// <exception cref="ArgumentException">A number is NaN or infinite, which JSON cannot represent.</exception>
    /// <exception cref="SimdJsonException">The depth of the array exceeds the maximum (<see cref="SimdJsonError.DepthExceeded"/>).</exception>
    [MethodImpl(MethodImplOptions.NoInlining)] // inlined, its loop would be left with calls
    public void WriteNumbers<T>(List<T> values)
        where T : unmanaged, INumber<T>
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            WriteEmptyArray();
            return;
        }
        WriteStartArray();
        if (values.Count >= NumberArrayFormatter.Smallest<T>())
        {
            WriteCopies(values);
        }
        else
        {
            for (int i = 0; i < values.Count; i++)
            {
                if (i != 0)
                {
                    WriteByte((byte)',');
                }
                WriteNumberAs(values[i]);
            }
        }
        WriteEndArray();
    }

    /// <summary>The numbers of a list, a few at a time: nothing gives its array in verifiable code.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteCopies<T>(List<T> values)
        where T : unmanaged, INumber<T>
    {
        Span<T> copies = stackalloc T[CopiedNumbers];
        for (int start = 0; start < values.Count; start += CopiedNumbers)
        {
            Span<T> some = copies.Slice(0, Math.Min(values.Count - start, CopiedNumbers));
            for (int i = 0; i < some.Length; i++)
            {
                some[i] = values[start + i];
            }
            WriteBatches<T>(some, isFirst: start == 0);
        }
    }

    /// <summary>The numbers of a type that <see cref="NumberArrayFormatter"/> writes, with a comma before each but the very first one.</summary>
    private void WriteBatches<T>(scoped ReadOnlySpan<T> values, bool isFirst)
        where T : unmanaged, INumber<T>
    {
        if (isFirst)
        {
            _position--;    // each number comes after a comma: the first one is where the bracket is
        }
        while (!values.IsEmpty)
        {
            Span<byte> span = Reserve(NumberArrayFormatter.Room);
            int count = NumberArrayFormatter.CountInRoom(values.Length, span.Length);
            int length = NumberArrayFormatter.Format(values.Slice(0, count), span);
            if (length < 0)
            {
                ThrowNotFinite(nameof(values));
            }
            if (isFirst)
            {
                span[0] = (byte)'[';
                isFirst = false;
            }
            _position += length;
            values = values.Slice(count);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteNumberAs<T>(T value)
        where T : unmanaged, INumber<T>
    {
        if (typeof(T) == typeof(double))
        {
            WriteNumber((double)(object)value);
        }
        else if (typeof(T) == typeof(float))
        {
            WriteNumber((float)(object)value);
        }
        else if (typeof(T) == typeof(decimal))
        {
            WriteNumber((decimal)(object)value);
        }
        else if (typeof(T) == typeof(long))
        {
            WriteNumber((long)(object)value);
        }
        else if (typeof(T) == typeof(ulong))
        {
            WriteNumber((ulong)(object)value);
        }
        else if (typeof(T) == typeof(int) || typeof(T) == typeof(short) || typeof(T) == typeof(ushort) || typeof(T) == typeof(byte) || typeof(T) == typeof(sbyte))
        {
            WriteNumber(int.CreateTruncating(value));
        }
        else if (typeof(T) == typeof(uint))
        {
            WriteNumber((uint)(object)value);
        }
        else
        {
            ThrowNotSupported(typeof(T));
        }
    }

    /// <summary>As opening an array inside the current one, then closing it.</summary>
    private void CheckOneMoreLevel()
    {
        if (++_depth > _checkDepth)
        {
            CheckDepth();
        }
        _depth--;
    }

    [DoesNotReturn]
    private static void ThrowNotSupported(Type type) => throw new NotSupportedException($"{type} is not a number type of JSON writes.");
}
