using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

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
