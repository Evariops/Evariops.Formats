using System.Numerics;
using System.Runtime.CompilerServices;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

// Arrays of numbers: series, vectors, coordinates. Their length is known before they are read, with or without a tape, and
// one loop reads them, where the general code moves the reader and tests its token for each number.
public ref partial struct SimdJsonReader
{
    /// <summary>Where the numbers go: an array or a list. A type argument, for a loop of its own without calls.</summary>
    private interface INumbers<in T>
    {
        void Add(T number);
    }

    private struct NewArray<T>(int length) : INumbers<T>
    {
        public readonly T[] Array = length == 0 ? [] : new T[length];
        private int _count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(T number) => Array[_count++] = number;
    }

    private readonly struct NewList<T>(int length) : INumbers<T>
    {
        public readonly List<T> List = new(length);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(T number) => List.Add(number);
    }

    /// <summary>
    /// Reads the current array of numbers, up to its end, into a new array; <c>null</c> for a JSON <c>null</c>.
    /// </summary>
    /// <typeparam name="T">
    /// <see cref="byte"/>, <see cref="sbyte"/>, <see cref="short"/>, <see cref="ushort"/>, <see cref="int"/>, <see cref="uint"/>,
    /// <see cref="long"/>, <see cref="ulong"/>, <see cref="float"/>, <see cref="double"/> or <see cref="decimal"/>, each number read as
    /// the <c>TryGet</c> method of the type reads it.
    /// </typeparam>
    /// <param name="arrayType">The name of the array's type, for the error of a value that is not an array.</param>
    /// <param name="numberType">The name of the numbers' type, for the error of an element.</param>
    /// <param name="value">The numbers.</param>
    /// <returns>true on success; false after <see cref="Fail(SimdJsonValueKind, string)"/>: return false in turn.</returns>
    public bool TryReadNumbers<T>(string arrayType, string numberType, out T[]? value)
        where T : struct, INumber<T>
    {
        value = null;
        if (_tokenType != SimdJsonTokenType.StartArray)
        {
            return _tokenType == SimdJsonTokenType.Null || Fail(SimdJsonValueKind.Array, arrayType);
        }
        int count = CountNumbers();
        var numbers = new NewArray<T>(count);
        if (!TryReadNumbers<T, NewArray<T>>(ref numbers, count, numberType))
        {
            return false;
        }
        value = numbers.Array;
        return true;
    }

    /// <summary><see cref="TryReadNumbers{T}(string, string, out T[])"/> into a new list.</summary>
    /// <typeparam name="T">The type of the numbers.</typeparam>
    /// <param name="arrayType">The name of the list's type, for the error of a value that is not an array.</param>
    /// <param name="numberType">The name of the numbers' type, for the error of an element.</param>
    /// <param name="value">The numbers.</param>
    /// <returns>true on success; false after <see cref="Fail(SimdJsonValueKind, string)"/>: return false in turn.</returns>
    public bool TryReadNumbers<T>(string arrayType, string numberType, out List<T>? value)
        where T : struct, INumber<T>
    {
        value = null;
        if (_tokenType != SimdJsonTokenType.StartArray)
        {
            return _tokenType == SimdJsonTokenType.Null || Fail(SimdJsonValueKind.Array, arrayType);
        }
        int count = CountNumbers();
        var numbers = new NewList<T>(count);
        if (!TryReadNumbers<T, NewList<T>>(ref numbers, count, numberType))
        {
            return false;
        }
        value = numbers.List;
        return true;
    }

    /// <summary>The elements of the current array, if they are numbers: one structural each, and one for what follows it.</summary>
    private readonly int CountNumbers()
    {
        uint[]? index = _index;
        if (index is null)
        {
            CheckGeneration();
            return SimdJsonElement.ContainerCount(_doc.Tape, _current, _word);
        }
        int first = _position + 1;
        ReadOnlySpan<uint> rest = index.AsSpan(first, _count - first);
        if (rest.IsEmpty || _input[(int)rest[0]] == (byte)']')
        {
            return 0;
        }
        int next = 1;
        while (next < rest.Length && _input[(int)rest[next]] == (byte)',')
        {
            next += 2;
        }
        return (next + 1) / 2;
    }

    private bool TryReadNumbers<T, TNumbers>(ref TNumbers numbers, int count, string numberType)
        where T : struct, INumber<T>
        where TNumbers : struct, INumbers<T>
    {
        if (_index is null)
        {
            // The words of the numbers, two each, up to the first element that is not a number of the type.
            _next = _current + 1 + Convert<T, TNumbers>(_tape.Slice(_current + 1), ref numbers);
        }
        else if (_numbers is not null && count >= NumberScratch.Worthwhile && typeof(T) != typeof(decimal) && !TryReadBatches<T, TNumbers>(ref numbers, count))
        {
            return false;
        }
        while (ReadElement())
        {
            if (!TryGetNumberAs(out T number))
            {
                return Fail(SimdJsonValueKind.Number, numberType);
            }
            numbers.Add(number);
        }
        return _tokenType == SimdJsonTokenType.EndArray;
    }

    /// <summary>
    /// Reads the <paramref name="count"/> numbers of the current array without a tape, <see cref="NumberScratch.Capacity"/> at
    /// a time, and stops on the last one.
    /// </summary>
    private bool TryReadBatches<T, TNumbers>(ref TNumbers numbers, int count)
        where T : struct, INumber<T>
        where TNumbers : struct, INumbers<T>
    {
        if (!Enter())
        {
            return false;
        }
        int first = _position + 1;
        for (int left = count; left > 0;)
        {
            int some = Math.Min(left, NumberScratch.Capacity);
            ReadOnlySpan<uint> index = _index.AsSpan(first, 2 * some - 1);
            if (!_numbers!.TryParse(_input, index, out ReadOnlySpan<ulong> words))
            {
                return Stop();
            }
            _tokenType = SimdJsonTokenType.Number;
            for (int at = 0; (at += Convert<T, TNumbers>(words.Slice(at), ref numbers)) < words.Length; at += 2)
            {
                // Not one that is of the type as it is: its getter knows.
                _position = first + at;
                _at = (int)index[at];
                if (!TryGetNumberAs(out T number))
                {
                    return Stop();
                }
                numbers.Add(number);
            }
            _position = first + 2 * some - 2;
            _at = (int)index[^1];
            first += 2 * some;
            left -= some;
        }
        return true;
    }

    /// <summary>
    /// Adds the numbers of <paramref name="words"/>, two words each, up to the first element that is not a number of the type
    /// as it is. Returns the words read.
    /// </summary>
    private static int Convert<T, TNumbers>(ReadOnlySpan<ulong> words, ref TNumbers numbers)
        where T : struct, INumber<T>
        where TNumbers : struct, INumbers<T>
    {
        int at = 0;
        while (at + 1 < words.Length && TryConvert(SimdJsonElement.TypeOf(words[at]), words[at + 1], out T number))
        {
            numbers.Add(number);
            at += 2;
        }
        return at;
    }

    /// <summary>A number of the tape that is of the type <typeparamref name="T"/> as it is: the others go through the getters.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryConvert<T>(byte type, ulong raw, out T value)
        where T : struct, INumber<T>
    {
        if (typeof(T) == typeof(double))
        {
            value = (T)(object)BitConverter.UInt64BitsToDouble(raw);
            return type == TapeType.Double;
        }
        if (typeof(T) == typeof(float))
        {
            value = (T)(object)(float)BitConverter.UInt64BitsToDouble(raw);
            return type == TapeType.Double && !MayRoundTwice(raw);
        }
        if (typeof(T) == typeof(decimal))
        {
            value = default;
            return false; // from its text, which has its scale
        }
        long integer = (long)raw;
        value = T.CreateTruncating(integer);
        return type == TapeType.Int64 && long.CreateTruncating(value) == integer && T.IsNegative(value) == (integer < 0);
    }

    /// <summary>The current number as a <typeparamref name="T"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly bool TryGetNumberAs<T>(out T value)
        where T : struct, INumber<T>
    {
        bool ok;
        if (typeof(T) == typeof(double)) { ok = TryGetDouble(out double number); value = (T)(object)number; }
        else if (typeof(T) == typeof(float)) { ok = TryGetSingle(out float number); value = (T)(object)number; }
        else if (typeof(T) == typeof(int)) { ok = TryGetInt32(out int number); value = (T)(object)number; }
        else if (typeof(T) == typeof(long)) { ok = TryGetInt64(out long number); value = (T)(object)number; }
        else if (typeof(T) == typeof(decimal)) { ok = TryGetDecimal(out decimal number); value = (T)(object)number; }
        else if (typeof(T) == typeof(uint)) { ok = TryGetUInt32(out uint number); value = (T)(object)number; }
        else if (typeof(T) == typeof(ulong)) { ok = TryGetUInt64(out ulong number); value = (T)(object)number; }
        else if (typeof(T) == typeof(short)) { ok = TryGetInt16(out short number); value = (T)(object)number; }
        else if (typeof(T) == typeof(ushort)) { ok = TryGetUInt16(out ushort number); value = (T)(object)number; }
        else if (typeof(T) == typeof(byte)) { ok = TryGetByte(out byte number); value = (T)(object)number; }
        else if (typeof(T) == typeof(sbyte)) { ok = TryGetSByte(out sbyte number); value = (T)(object)number; }
        else { throw new NotSupportedException($"{typeof(T)} is not a number type of JSON reads."); }
        return ok;
    }
}
