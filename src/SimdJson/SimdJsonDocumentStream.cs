namespace SimdJson;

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
    private SimdJsonElement _current;
    private int _offset;

    internal SimdJsonDocumentStream(SimdJsonParser parser, ReadOnlySpan<byte> utf8Json, int version, int count, int bound, SimdJsonError error)
    {
        _parser = parser;
        _utf8Json = utf8Json;
        _version = version;
        _count = count;
        _bound = bound;
        _error = error;
    }

    /// <summary>The current document.</summary>
    public readonly SimdJsonElement Current => _current;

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
        _current = default;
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
        error = _parser.ParseNext(_utf8Json, _version, ref _next, _count, _bound, out _current);
        _offset = _parser.StructuralOffset(start);
        if (error != SimdJsonError.None)
        {
            _error = error;
            _done = true;
            return false;
        }
        return true;
    }
}
