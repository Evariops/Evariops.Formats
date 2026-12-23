namespace Evariops.Formats.SimdJson;

/// <summary>
/// The documents of an input that holds a sequence of JSON documents, read as values of type <typeparamref name="T"/>,
/// from <see cref="SimdJsonParser.DeserializeMany{T}"/>: each <see cref="MoveNext"/> parses and reads the next one.
/// Enumerate it with <c>foreach</c>.
/// </summary>
/// <remarks>
/// <para>
/// Invalid JSON ends the stream, as with <see cref="SimdJsonParser.ParseMany"/>. A document that is valid JSON but does
/// not fit <typeparamref name="T"/> does not: <see cref="TryMoveNext"/> reports it, and the next call reads the
/// document after it, so that one bad record does not stop an ingest.
/// </para>
/// <para>
/// The stream reads the input: keep it unchanged while enumerating. It is a struct: <c>foreach</c> enumerates a copy of it,
/// and leaves the stream itself where it was, with its <see cref="CurrentOffset"/>. To go on after a document that does not
/// fit, call <see cref="TryMoveNext"/> yourself.
/// </para>
/// </remarks>
public ref struct SimdJsonDocumentStream<T>
    where T : ISimdJsonSerializable<T>
{
    private SimdJsonDocumentStream _documents;
    private T? _current;

    internal SimdJsonDocumentStream(SimdJsonDocumentStream documents)
    {
        _documents = documents;
    }

    /// <summary>The current value.</summary>
    public readonly T? Current => _current;

    /// <summary>
    /// The offset in the input of the first byte of the current document; after an error, of the document at fault (see
    /// <see cref="SimdJsonDocumentStream.CurrentOffset"/>).
    /// </summary>
    public readonly int CurrentOffset => _documents.CurrentOffset;

    /// <summary>Returns a copy of this stream, at the same document (enables <c>foreach</c>): each moves on its own.</summary>
    public readonly SimdJsonDocumentStream<T> GetEnumerator() => this;

    /// <summary>Reads the next document.</summary>
    /// <returns>true when <see cref="Current"/> is the next value, false at the end of the input.</returns>
    /// <exception cref="SimdJsonException">
    /// The next document is not valid JSON (the stream ends), or it does not fit <typeparamref name="T"/> (the next call
    /// reads the document after it); <see cref="SimdJsonException.Path"/> tells where in the document.
    /// </exception>
    /// <exception cref="InvalidOperationException">The parser has parsed another input since this stream was created.</exception>
    public bool MoveNext()
    {
        if (_documents.TryReadNext(out _current))
        {
            return true;
        }
        return TryMoveNextFromTape(out SimdJsonException? exception) || (exception is null ? false : throw exception);
    }

    /// <summary><see cref="MoveNext"/> without throwing its exception.</summary>
    internal bool TryMoveNextOrExplain(out SimdJsonException? exception)
    {
        exception = null;
        return _documents.TryReadNext(out _current) || TryMoveNextFromTape(out exception);
    }

    private bool TryMoveNextFromTape(out SimdJsonException? exception)
    {
        if (!_documents.TryMoveNext(out SimdJsonError error))
        {
            exception = error == SimdJsonError.None ? null : new SimdJsonException(error);
            return false;
        }
        SimdJsonReader reader = DocumentReader();
        reader.Read();
        if (!T.TryReadJson(ref reader, out _current))
        {
            _current = default;
            exception = reader.CreateException();
            return false;
        }
        exception = null;
        return true;
    }

    /// <summary>Reads the next document without throwing on invalid JSON or on a document that does not fit.</summary>
    /// <param name="error">
    /// <see cref="SimdJsonError.None"/> on success and at the end of the input; otherwise the error of the document at
    /// <see cref="CurrentOffset"/>. Invalid JSON ends the stream; a document that does not fit <typeparamref name="T"/>
    /// does not, and the next call reads the document after it.
    /// </param>
    /// <returns>true when <see cref="Current"/> is the next value; false at the end of the input or on an error.</returns>
    /// <exception cref="InvalidOperationException">The parser has parsed another input since this stream was created.</exception>
    public bool TryMoveNext(out SimdJsonError error)
    {
        if (_documents.TryReadNext(out _current))
        {
            error = SimdJsonError.None;
            return true;
        }
        if (!_documents.TryMoveNext(out error))
        {
            return false;
        }
        SimdJsonReader reader = DocumentReader();
        reader.Read();
        if (T.TryReadJson(ref reader, out _current))
        {
            return true;
        }
        _current = default;
        error = reader.Error == SimdJsonError.None ? SimdJsonError.InvalidValue : reader.Error;
        return false;
    }

    /// <summary>The documents that the values are read from.</summary>
    internal readonly SimdJsonDocumentStream Documents => _documents;

    private readonly SimdJsonReader DocumentReader()
    {
        SimdJsonDocument document = _documents.CurrentDocument!;
        return new SimdJsonReader(document, 1, SimdJsonElement.NextIndex(document.Tape, 1), document.Generation, _documents.Input, _documents.CurrentOffset);
    }
}
