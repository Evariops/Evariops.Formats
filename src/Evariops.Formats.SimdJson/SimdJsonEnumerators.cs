using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

/// <summary>A property of a JSON object: name and value.</summary>
public readonly struct SimdJsonProperty
{
    private readonly SimdJsonDocument _doc;
    private readonly int _keyIndex;
    private readonly int _generation;
    private readonly ulong _keyWord; // the tape word of the name, read by the enumerator with the value's

    internal SimdJsonProperty(SimdJsonDocument doc, int keyIndex, int generation, ulong keyWord)
    {
        _doc = doc;
        _keyIndex = keyIndex;
        _generation = generation;
        _keyWord = keyWord;
    }

    /// <summary>The unescaped UTF-8 name (points into the document, overwritten by the next parse).</summary>
    public ReadOnlySpan<byte> Utf8Name
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            CheckGeneration();
            return SimdJsonElement.StringAt(_doc.Strings, _keyWord);
        }
    }

    /// <summary>The name as a new <see cref="string"/> (allocates).</summary>
    public string Name
    {
        get => _doc.NewString(Utf8Name);
    }

    /// <summary>The value of the property.</summary>
    public SimdJsonElement Value
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_doc, _keyIndex + 1, _generation);
    }

    /// <summary>Whether the name equals <paramref name="utf8Text"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool NameEquals(ReadOnlySpan<byte> utf8Text)
    {
        // The length first, from the name's word: a name of another length is not read.
        CheckGeneration();
        return SimdJsonElement.StringEquals(_doc.Strings, _keyWord, utf8Text);
    }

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
            ThrowStale(_doc);
        }
    }

    [DoesNotReturn]
    private static void ThrowStale(SimdJsonDocument? doc) => throw new InvalidOperationException(doc is null
        ? "The property is not initialized."
        : "The property belongs to a document that has been replaced by a newer parse.");
}

/// <summary>
/// Enumerates the elements of a JSON array. Allocation-free with <c>foreach</c>; a <c>default</c> enumerator is empty.
/// </summary>
public struct SimdJsonArrayEnumerator : IEnumerable<SimdJsonElement>, IEnumerator<SimdJsonElement>
{
    private readonly SimdJsonDocument _doc;
    private readonly int _start;
    private readonly int _end;
    private readonly int _generation;
    private int _current;
    private int _next;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
        SimdJsonDocument doc = _doc;
        if (doc is null || doc.Generation != _generation)
        {
            if (doc is null)
            {
                return false; // a default enumerator is empty
            }
            ThrowStale();
        }
        int next = _next;
        if (next >= _end)
        {
            return false;
        }
        _current = next;
        _next = SimdJsonElement.NextIndex(doc, next);
        return true;
    }

    /// <summary>A copy of this enumerator, before the first item (enables <c>foreach</c>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly SimdJsonArrayEnumerator GetEnumerator()
    {
        SimdJsonArrayEnumerator enumerator = this;
        enumerator.Reset();
        return enumerator;
    }

    readonly IEnumerator<SimdJsonElement> IEnumerable<SimdJsonElement>.GetEnumerator() => GetEnumerator();

    readonly IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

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
    private static void ThrowStale() => throw new InvalidOperationException("The array belongs to a document that has been replaced by a newer parse.");
}

/// <summary>
/// Enumerates the properties of a JSON object. Allocation-free with <c>foreach</c>; a <c>default</c> enumerator is empty.
/// </summary>
public struct SimdJsonObjectEnumerator : IEnumerable<SimdJsonProperty>, IEnumerator<SimdJsonProperty>
{
    private readonly SimdJsonDocument _doc;
    private readonly int _start;
    private readonly int _end;
    private readonly int _generation;
    private int _current;
    private int _next;
    private ulong _keyWord;

    // Inlined, as is GetEnumerator: where objects are rare, the JIT makes calls of them, and the enumerator stays in memory.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
        get => new(_doc, _current, _generation, _keyWord);
    }

    readonly object IEnumerator.Current => Current;

    /// <summary>Advances to the next property.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        SimdJsonDocument doc = _doc;
        if (doc is null || doc.Generation != _generation)
        {
            if (doc is null)
            {
                return false; // a default enumerator is empty
            }
            ThrowStale();
        }
        int next = _next;
        if (next >= _end)
        {
            return false;
        }
        // The name's word, kept for Current, and the value's, for the next property.
        // The array's indexer rather than a span of the two words: the value's accessors (GetBoolean...) read the same
        // word, and the JIT then reuses this read.
        ulong[] tape = doc.Tape;
        _keyWord = tape[next];
        _current = next;
        _next = SimdJsonElement.NextIndex(tape[next + 1], next + 1);
        return true;
    }

    /// <summary>A copy of this enumerator, before the first item (enables <c>foreach</c>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly SimdJsonObjectEnumerator GetEnumerator()
    {
        SimdJsonObjectEnumerator enumerator = this;
        enumerator.Reset();
        return enumerator;
    }

    readonly IEnumerator<SimdJsonProperty> IEnumerable<SimdJsonProperty>.GetEnumerator() => GetEnumerator();

    readonly IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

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
    private static void ThrowStale() => throw new InvalidOperationException("The object belongs to a document that has been replaced by a newer parse.");
}
