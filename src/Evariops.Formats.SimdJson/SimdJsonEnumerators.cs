using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

/// <summary>A property of a JSON object: name and value.</summary>
public readonly struct SimdJsonProperty
{
    private readonly SimdJsonDocument _doc;
    private readonly int _keyIndex;
    private readonly int _generation;

    internal SimdJsonProperty(SimdJsonDocument doc, int keyIndex, int generation)
    {
        _doc = doc;
        _keyIndex = keyIndex;
        _generation = generation;
    }

    /// <summary>The unescaped UTF-8 name (points into the document, overwritten by the next parse).</summary>
    public ReadOnlySpan<byte> Utf8Name
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            CheckGeneration();
            return SimdJsonElement.StringAt(_doc, SimdJsonElement.Word(_doc, _keyIndex));
        }
    }

    /// <summary>The name as a new <see cref="string"/> (allocates).</summary>
    public string Name
    {
        get
        {
            ReadOnlySpan<byte> name = Utf8Name;
            return name.IsEmpty ? string.Empty : System.Text.Encoding.UTF8.GetString(name);
        }
    }

    /// <summary>The value of the property.</summary>
    public SimdJsonElement Value
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_doc, _keyIndex + 1, _generation);
    }

    /// <summary>Whether the name equals <paramref name="utf8Text"/>.</summary>
    public bool NameEquals(ReadOnlySpan<byte> utf8Text) => Utf8Name.SequenceEqual(utf8Text);

    /// <summary>Whether the name equals <paramref name="text"/> (compared without allocating).</summary>
    public bool NameEquals(ReadOnlySpan<char> text) => TextHelpers.Utf8EqualsUtf16(Utf8Name, text);

    /// <summary>Deconstructs into UTF-8 name and value.</summary>
    public void Deconstruct(out ReadOnlySpan<byte> utf8Name, out SimdJsonElement value)
    {
        utf8Name = Utf8Name;
        value = Value;
    }

    /// <inheritdoc/>
    public override string ToString() => $"\"{Name}\": {Value.ToJsonString()}";

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CheckGeneration()
    {
        if (_doc is null || _doc.Generation != _generation)
        {
            ThrowStale();
        }
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowStale() => throw new InvalidOperationException("The property belongs to a document that has been replaced by a newer parse.");
}

/// <summary>Enumerates the elements of a JSON array. Allocation-free with <c>foreach</c>.</summary>
public struct SimdJsonArrayEnumerator : IEnumerable<SimdJsonElement>, IEnumerator<SimdJsonElement>
{
    private readonly SimdJsonDocument _doc;
    private readonly int _start;
    private readonly int _end;
    private readonly int _generation;
    private int _current;
    private int _next;

    internal SimdJsonArrayEnumerator(SimdJsonDocument doc, int start, int end, int generation)
    {
        _doc = doc;
        _start = start;
        _end = end;
        _generation = generation;
        _current = -1;
        _next = start;
    }

    /// <summary>The current element.</summary>
    public readonly SimdJsonElement Current
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_doc, _current, _generation);
    }

    readonly object IEnumerator.Current => Current;

    /// <summary>Advances to the next element.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        if (_doc.Generation != _generation)
        {
            ThrowStale();
        }
        int next = _next;
        if (next >= _end)
        {
            return false;
        }
        _current = next;
        _next = SimdJsonElement.NextIndex(_doc, next);
        return true;
    }

    /// <summary>Returns this enumerator (enables <c>foreach</c>).</summary>
    public readonly SimdJsonArrayEnumerator GetEnumerator() => this;

    readonly IEnumerator<SimdJsonElement> IEnumerable<SimdJsonElement>.GetEnumerator() => this;

    readonly IEnumerator IEnumerable.GetEnumerator() => this;

    /// <summary>Restarts the enumeration.</summary>
    public void Reset()
    {
        _current = -1;
        _next = _start;
    }

    /// <inheritdoc/>
    public readonly void Dispose()
    {
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowStale() => throw new InvalidOperationException("The array belongs to a document that has been replaced by a newer parse.");
}

/// <summary>Enumerates the properties of a JSON object. Allocation-free with <c>foreach</c>.</summary>
public struct SimdJsonObjectEnumerator : IEnumerable<SimdJsonProperty>, IEnumerator<SimdJsonProperty>
{
    private readonly SimdJsonDocument _doc;
    private readonly int _start;
    private readonly int _end;
    private readonly int _generation;
    private int _current;
    private int _next;

    internal SimdJsonObjectEnumerator(SimdJsonDocument doc, int start, int end, int generation)
    {
        _doc = doc;
        _start = start;
        _end = end;
        _generation = generation;
        _current = -1;
        _next = start;
    }

    /// <summary>The current property.</summary>
    public readonly SimdJsonProperty Current
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_doc, _current, _generation);
    }

    readonly object IEnumerator.Current => Current;

    /// <summary>Advances to the next property.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        if (_doc.Generation != _generation)
        {
            ThrowStale();
        }
        int next = _next;
        if (next >= _end)
        {
            return false;
        }
        _current = next;
        _next = SimdJsonElement.NextIndex(_doc, next + 1);
        return true;
    }

    /// <summary>Returns this enumerator (enables <c>foreach</c>).</summary>
    public readonly SimdJsonObjectEnumerator GetEnumerator() => this;

    readonly IEnumerator<SimdJsonProperty> IEnumerable<SimdJsonProperty>.GetEnumerator() => this;

    readonly IEnumerator IEnumerable.GetEnumerator() => this;

    /// <summary>Restarts the enumeration.</summary>
    public void Reset()
    {
        _current = -1;
        _next = _start;
    }

    /// <inheritdoc/>
    public readonly void Dispose()
    {
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowStale() => throw new InvalidOperationException("The object belongs to a document that has been replaced by a newer parse.");
}
