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
        else if (_numbers is not null && count >= NumberScratch.Worthwhile && typeof(T) != typeof(decimal) && HasLongNumbers(count))
        {
            if (!TryReadBatches<T, TNumbers>(ref numbers, count))
            {
                return false;
            }
        }
        else if (count != 0 && !TryReadOneByOne<T, TNumbers>(ref numbers, count))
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
    /// Whether numbers beyond the vector of <see cref="NumberParser.TryParseShort"/> are two at least of eight, taken along the
    /// <paramref name="count"/> of the current array: batches read those faster, and all the others slower.
    /// </summary>
    private readonly bool HasLongNumbers(int count)
    {
        ReadOnlySpan<uint> index = _index.AsSpan(_position + 1, 2 * count);
        int longer = 0;
        for (int i = 0; i < 8; i++)
        {
            int at = 2 * (int)((long)count * i / 8);
            longer += index[at + 1] - index[at] > 16 ? 1 : 0;
        }
        return longer >= 2;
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
            for (int at = 0; (at += Convert<T, TNumbers>(words.Slice(at), ref numbers)) < words.Length; at += 2)
            {
                // Not one that is of the type as it is: its getter knows.
                if (!TryGetNumberAt(first + at, (int)index[at], out T number))
                {
                    return Stop();
                }
                numbers.Add(number);
            }
            _position = first + 2 * some - 2;
            _at = (int)index[^1];
            _tokenType = SimdJsonTokenType.Number;
            first += 2 * some;
            left -= some;
        }
        return true;
    }

    /// <summary>Reads the <paramref name="count"/> numbers of the current array without a tape, and stops on the last one.</summary>
    /// <remarks>
    /// The text, the index and the place of the numbers are in local variables, and the reader does not move from a number to
    /// the next: in the general loop, each number reads and writes its fields some twenty times.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryReadOneByOne<T, TNumbers>(ref TNumbers numbers, int count)
        where T : struct, INumber<T>
        where TNumbers : struct, INumbers<T>
    {
        if (!Enter())
        {
            return false;
        }
        int first = _position + 1;
        TNumbers to = numbers;
        ReadOnlySpan<byte> input = _input;
        ReadOnlySpan<uint> index = _index.AsSpan(first, 2 * count);   // each number, and what follows it
        for (int i = 0; i + 1 < index.Length; i += 2)
        {
            int at = (int)index[i], next = (int)index[i + 1];
            if (typeof(T) == typeof(decimal))
            {
                if (NumberParser.TryParseShortDecimal(input, at, next, out decimal value))
                {
                    to.Add((T)(object)value);
                    continue;
                }
            }
            else if (typeof(T) == typeof(double))
            {
                if (NumberParser.TryParseShortDouble(input, at, next, out double value))
                {
                    to.Add((T)(object)value);
                    continue;
                }
            }
            else if (typeof(T) == typeof(float))
            {
                // Of so few digits, the number is in the range of a float: only halfway between two would it be rounded twice.
                if (NumberParser.TryParseShortDouble(input, at, next, out double value) && !IsHalfway(value))
                {
                    to.Add((T)(object)(float)value);
                    continue;
                }
            }
            else if (NumberParser.TryParseShortInteger(input, at, next, out long integer) && TryConvert(TapeType.Int64, (ulong)integer, out T number))
            {
                to.Add(number);
                continue;
            }
            if (typeof(T) != typeof(decimal) && NumberParser.TryParseLong(input, at, next, out ulong word, out ulong raw) && TryConvert(SimdJsonElement.TypeOf(word), raw, out T longer))
            {
                to.Add(longer);
                continue;
            }
            if (!TryGetNumberAt(first + i, at, out T other))
            {
                return Stop();
            }
            to.Add(other);
        }
        numbers = to;
        _position = first + index.Length - 2;
        _at = (int)index[^2];
        _tokenType = SimdJsonTokenType.Number;
        return true;
    }

    /// <summary>Whether a double in the range of a float is halfway between two.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHalfway(double value) => (uint)BitConverter.DoubleToUInt64Bits(value) << 3 == 0x80000000;

    /// <summary>
    /// The number at structural <paramref name="position"/> as its getter reads it: for the others, a longer number or one that is
    /// not of the type as it is. Out of line: in the loop, it would take the registers of the usual ones.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryGetNumberAt<T>(int position, int at, out T number)
        where T : struct, INumber<T>
    {
        _position = position;
        _at = at;
        _tokenType = SimdJsonTokenType.Number;
        return TryGetNumberAs(out number);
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
