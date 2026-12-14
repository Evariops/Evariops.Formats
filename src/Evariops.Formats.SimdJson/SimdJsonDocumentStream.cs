using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

/// <summary>
/// The documents of an input that holds a sequence of JSON documents (NDJSON, JSON Lines, concatenated JSON), from
/// <see cref="SimdJsonParser.ParseMany"/>: each <see cref="MoveNext"/> parses the next one. Allocation-free with
/// <c>foreach</c>.
/// </summary>
/// <remarks>
/// The current document is valid until the stream moves on, or its parser parses anything else. The stream reads the
/// input: keep it unchanged while enumerating.
/// </remarks>
public ref struct SimdJsonDocumentStream
{
    private readonly SimdJsonParser? _parser;
    private readonly ReadOnlySpan<byte> _utf8Json;
    private readonly int _version;
    private readonly int _count;   // structurals of the input
    private readonly int _bound;   // structurals up to the last closing bracket
    private int _next;             // next structural
    private SimdJsonError _error;  // a stage 1 error before the first document, then the error that ended the stream
    private bool _done;
    // The current document, in parts (see Current): the parser's document, its root (tape index 1) and its generation;
    // null, 0 and 0 without one, which make default.
    private SimdJsonDocument? _current;
    private int _root;
    private int _generation;
    private int _offset;
    private bool _keepNumberOffsets; // for typed reads (see INumberOffsets)

    internal SimdJsonDocumentStream(SimdJsonParser parser, ReadOnlySpan<byte> utf8Json, int version, int count, int bound, SimdJsonError error)
    {
        _parser = parser;
        _utf8Json = utf8Json;
        _version = version;
        _count = count;
        _bound = bound;
        _error = error;
    }

    /// <summary>The input, after its byte order mark: where the offsets of the documents' numbers point.</summary>
    internal readonly ReadOnlySpan<byte> Input => _utf8Json;

    /// <summary>Makes the next documents keep the input offsets of their numbers, for typed reads.</summary>
    internal void KeepNumberOffsets() => _keepNumberOffsets = true;

    /// <summary>The current document's tape, generation and root, for a typed read.</summary>
    internal readonly SimdJsonDocument? CurrentDocument => _current;

    /// <summary>The current document.</summary>
    /// <remarks>
    /// Made here from its parts rather than kept whole: a caller that passes it to a method copies it, and a 16-byte
    /// copy of an element written field by field waits for those writes to reach the cache (the CPU cannot forward
    /// them to a wider read): 7 ns per document of D. Lemire's compressed-JSON demo, a quarter of its query.
    /// </remarks>
    public readonly SimdJsonElement Current => new(_current!, _root, _generation);

    /// <summary>
    /// The offset in the input of the first byte of the current document; after an error, of the invalid document (0 for
    /// the errors of the whole input: invalid UTF-8, a control character in a string, an unclosed string, a too large
    /// input).
    /// </summary>
    public readonly int CurrentOffset => _offset;

    /// <summary>Returns this stream (enables <c>foreach</c>).</summary>
    public readonly SimdJsonDocumentStream GetEnumerator() => this;

    /// <summary>Parses the next document.</summary>
    /// <returns>true when <see cref="Current"/> is the next document, false at the end of the input.</returns>
    /// <exception cref="SimdJsonException">The next document, or the input, is not valid JSON.</exception>
    /// <exception cref="InvalidOperationException">The parser has parsed another input since this stream was created.</exception>
    public bool MoveNext()
    {
        if (TryMoveNext(out SimdJsonError error))
        {
            return true;
        }
        if (error != SimdJsonError.None)
        {
            throw new SimdJsonException(error);
        }
        return false;
    }

    /// <summary>Parses the next document without throwing on invalid JSON.</summary>
    /// <param name="error">
    /// <see cref="SimdJsonError.None"/> on success and at the end of the input; otherwise the error of the document at
    /// <see cref="CurrentOffset"/>, which ends the stream (the next calls return false with the same error).
    /// </param>
    /// <returns>true when <see cref="Current"/> is the next document; false at the end of the input or on an error.</returns>
    /// <exception cref="InvalidOperationException">The parser has parsed another input since this stream was created.</exception>
    public bool TryMoveNext(out SimdJsonError error)
    {
        _current = null;
        _root = 0;
        _generation = 0;
        if (_error != SimdJsonError.None || _done || _parser is null)
        {
            _done = true;
            error = _error;
            return false;
        }
        if (_next >= _count)
        {
            _done = true;
            error = SimdJsonError.None;
            return false;
        }

        int start = _next;
        error = _keepNumberOffsets
            ? _parser.ParseNext<KeepNumberOffsets>(_utf8Json, _version, ref _next, _count, _bound)
            : _parser.ParseNext<NoNumberOffsets>(_utf8Json, _version, ref _next, _count, _bound);
        _offset = _parser.StructuralOffset(start);
        if (error != SimdJsonError.None)
        {
            _error = error;
            _done = true;
            return false;
        }
        SimdJsonDocument document = _parser.Document;
        _current = document;
        _root = 1;
        _generation = document.Generation;
        return true;
    }
}
