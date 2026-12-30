using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>Arrays of doubles inside another collection. The structs that implement it are inlined where they are used.</summary>
internal interface INumberArrays
{
    /// <summary>The number of arrays.</summary>
    int Count { get; }

    /// <summary>Whether an array has two numbers.</summary>
    bool IsPair(int index);

    /// <summary>The next four arrays, two in each vector, if they are there and have two numbers each.</summary>
    bool TryGetPairs(int start, out Vector256<double> two, out Vector256<double> next);

    /// <summary>One array, if it is there and has two numbers: for the CPUs that take them one at a time.</summary>
    bool TryGetPair(int index, out double first, out double second);

    /// <summary>Writes one of the arrays, or <c>null</c>.</summary>
    void Write(ref SimdJsonWriter writer, int index);
}

/// <summary><c>double[][]</c>.</summary>
internal readonly struct ArrayOfArrays(double[]?[] arrays) : INumberArrays
{
    public int Count => arrays.Length;

    public bool IsPair(int index) => arrays[index] is { Length: 2 };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetPairs(int start, out Vector256<double> two, out Vector256<double> next)
    {
        ReadOnlySpan<double[]?> some = arrays.AsSpan(start);
        if (some.Length >= 4 && some[0] is { Length: 2 } a && some[1] is { Length: 2 } b && some[2] is { Length: 2 } c && some[3] is { Length: 2 } d)
        {
            two = Vector256.Create(Vector128.Create(a), Vector128.Create(b));
            next = Vector256.Create(Vector128.Create(c), Vector128.Create(d));
            return true;
        }
        two = next = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetPair(int index, out double first, out double second)
    {
        if (index < arrays.Length && arrays[index] is { Length: 2 } pair)
        {
            first = pair[0];
            second = pair[1];
            return true;
        }
        first = second = 0;
        return false;
    }

    public void Write(ref SimdJsonWriter writer, int index) => writer.WriteNumbersOrNull(arrays[index]);
}

/// <summary><c>List&lt;double[]&gt;</c>.</summary>
internal readonly struct ListOfArrays(List<double[]?> arrays) : INumberArrays
{
    public int Count => arrays.Count;

    public bool IsPair(int index) => arrays[index] is { Length: 2 };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetPairs(int start, out Vector256<double> two, out Vector256<double> next)
    {
        if (arrays.Count - start >= 4 && arrays[start] is { Length: 2 } a && arrays[start + 1] is { Length: 2 } b && arrays[start + 2] is { Length: 2 } c && arrays[start + 3] is { Length: 2 } d)
        {
            two = Vector256.Create(Vector128.Create(a), Vector128.Create(b));
            next = Vector256.Create(Vector128.Create(c), Vector128.Create(d));
            return true;
        }
        two = next = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetPair(int index, out double first, out double second)
    {
        if (index < arrays.Count && arrays[index] is { Length: 2 } pair)
        {
            first = pair[0];
            second = pair[1];
            return true;
        }
        first = second = 0;
        return false;
    }

    public void Write(ref SimdJsonWriter writer, int index) => writer.WriteNumbersOrNull(arrays[index]);
}

/// <summary><c>List&lt;List&lt;double&gt;&gt;</c>.</summary>
internal readonly struct ListOfLists(List<List<double>?> arrays) : INumberArrays
{
    public int Count => arrays.Count;

    public bool IsPair(int index) => arrays[index] is { Count: 2 };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetPairs(int start, out Vector256<double> two, out Vector256<double> next)
    {
        if (arrays.Count - start >= 4 && arrays[start] is { Count: 2 } a && arrays[start + 1] is { Count: 2 } b && arrays[start + 2] is { Count: 2 } c && arrays[start + 3] is { Count: 2 } d)
        {
            two = Vector256.Create(a[0], a[1], b[0], b[1]);
            next = Vector256.Create(c[0], c[1], d[0], d[1]);
            return true;
        }
        two = next = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetPair(int index, out double first, out double second)
    {
        if (index < arrays.Count && arrays[index] is { Count: 2 } pair)
        {
            first = pair[0];
            second = pair[1];
            return true;
        }
        first = second = 0;
        return false;
    }

    public void Write(ref SimdJsonWriter writer, int index)
    {
        if (arrays[index] is { } numbers)
        {
            writer.WriteNumbers(numbers);
        }
        else
        {
            writer.WriteNull();
        }
    }
}

/// <summary>The arrays of two doubles that follow one another on a tape.</summary>
/// <param name="tape">The tape.</param>
/// <param name="index">The first one.</param>
internal readonly struct TapePairs(ulong[] tape, int index) : INumberArrays
{
    /// <summary>The words of a pair: two brackets, and two for each number.</summary>
    public const int Words = 6;

    public int Count => throw new NotSupportedException();

    public bool IsPair(int index) => throw new NotSupportedException();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetPair(int number, out double first, out double second)
    {
        int at = index + (number * Words);
        first = second = 0;
        if (at > tape.Length - Words)
        {
            return false;
        }
        ReadOnlySpan<ulong> words = tape.AsSpan(at, Words);
        if (words[0] != Start(at) || SimdJsonElement.TypeOf(words[1]) != TapeType.Double || SimdJsonElement.TypeOf(words[3]) != TapeType.Double)
        {
            return false;
        }
        first = BitConverter.UInt64BitsToDouble(words[2]);
        second = BitConverter.UInt64BitsToDouble(words[4]);
        // An integer needs its ".0": see SimdJsonWriter.WriteDocumentDouble.
        return Math.Truncate(first) != first && Math.Truncate(second) != second;
    }

    public void Write(ref SimdJsonWriter writer, int index) => throw new NotSupportedException();

    /// <summary>Whether there may be four pairs at <paramref name="index"/>: the first and the last one start where they would.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool MayStart(ulong[] tape, int index, int end)
        => index + (4 * Words) <= end && tape[index] == Start(index) && tape[index + (3 * Words)] == Start(index + (3 * Words));

    /// <summary>The opening bracket of an array of two elements and six words.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Start(int index) => TapeType.Make(TapeType.StartArray, (2UL << 32) | (uint)(index + Words));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetPairs(int start, out Vector256<double> two, out Vector256<double> next)
    {
        int first = index + (start * Words);
        ReadOnlySpan<ulong> words = tape.AsSpan(first);
        if (words.Length < 4 * Words || words[0] != Start(first) || words[Words] != Start(first + Words)
            || words[2 * Words] != Start(first + (2 * Words)) || words[3 * Words] != Start(first + (3 * Words)))
        {
            two = next = default;
            return false;
        }
        // Between the brackets, the type and the value of each number.
        Vector256<ulong> a = Vector256.Create(words.Slice(1, 4)), b = Vector256.Create(words.Slice(1 + Words, 4));
        Vector256<ulong> c = Vector256.Create(words.Slice(1 + (2 * Words), 4)), d = Vector256.Create(words.Slice(1 + (3 * Words), 4));
        two = Avx2.Permute4x64(Avx2.UnpackHigh(a, b), 0b11_01_10_00).AsDouble();
        next = Avx2.Permute4x64(Avx2.UnpackHigh(c, d), 0b11_01_10_00).AsDouble();
        // The low words are the types: all of doubles. An integer needs its ".0": see SimdJsonWriter.WriteDocumentDouble.
        Vector256<ulong> isDouble = Vector256.Equals(Avx2.UnpackLow(a, b) >>> 56, Vector256.Create((ulong)TapeType.Double))
            & Vector256.Equals(Avx2.UnpackLow(c, d) >>> 56, Vector256.Create((ulong)TapeType.Double));
        Vector256<double> isInteger = Vector256.Equals(Vector256.Truncate(two), two) | Vector256.Equals(Vector256.Truncate(next), next);
        return Vector256.AndNot(isDouble, isInteger.AsUInt64()) == Vector256<ulong>.AllBitsSet;
    }
}
