using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

/// <summary>
/// The documents of an input that holds a sequence of JSON documents (NDJSON, JSON Lines, concatenated JSON), from
/// <see cref="SimdJsonParser.ParseMany"/>: each <see cref="MoveNext"/> parses the next one. Allocation-free with
/// <c>foreach</c>.
/// </summary>
/// <remarks>
/// <para>
/// The current document is valid until the stream moves on, or its parser parses anything else. The stream reads the
/// input: keep it unchanged while enumerating.
/// </para>
/// <para>
/// The stream is a struct: <c>foreach</c> enumerates a copy of it, and leaves the stream itself where it was, with its
/// <see cref="CurrentOffset"/>. To go on after an error, or to stop and go on later, call <see cref="MoveNext"/> or
/// <see cref="TryMoveNext"/> yourself.
/// </para>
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
    private bool _done;            // no more documents: set at once on a stage 1 error or without a parser
    // The current document, in parts (see Current): the parser's document, its root and its generation; null, 0 and 0
    // without one, which make default.
    private SimdJsonDocument? _current;
    private int _root;
    private int _generation;
    private int _offset;
    // The documents built by one call of the tape builder (see TapeBuilder.BuildNext): the tape index of the next one's
    // root, and the structural after the last one. They are on the tape as long as the document's generation is the one
    // this stream gave it: a copy of the stream (foreach makes one) that moves on writes over them.
    private int _following;
    private int _built;
    private bool _keepNumberOffsets; // for typed reads (see INumberOffsets)

    internal SimdJsonDocumentStream(SimdJsonParser parser, ReadOnlySpan<byte> utf8Json, int version, int count, int bound, SimdJsonError error)
    {
        _parser = parser;
        _utf8Json = utf8Json;
        _version = version;
        _count = count;
        _bound = bound;
        _error = error;
        _done = error != SimdJsonError.None;
    }

    /// <summary>The input, after its byte order mark: where the offsets of the documents' numbers point.</summary>
    internal readonly ReadOnlySpan<byte> Input => _utf8Json;

    /// <summary>Makes the next documents keep the input offsets of their numbers, for typed reads.</summary>
    internal void KeepNumberOffsets()
    {
        _keepNumberOffsets = true;
        _built = _next; // the next document starts a call, which tests the mode
    }

    /// <summary>Prepares the structurals for <see cref="TryReadNext{T}"/>.</summary>
    internal readonly void EndIndex()
    {
        if (_bound > 0)
        {
            SimdJsonReader.EndIndex(_parser!.Structurals, _count, _bound - 1);
        }
    }

    /// <summary>
    /// Reads the next document straight from the text. When it cannot, for any reason, the stream has not moved:
    /// <see cref="TryMoveNext"/> parses the document, or tells why there is none.
    /// </summary>
    internal bool TryReadNext<T>(out T? value)
        where T : ISimdJsonSerializable<T>
    {
        int start = _next;
        if (_done || _parser is null || start >= _count
            || !_parser.TryReadNextWithoutTape(_utf8Json, _version, start, _count, _bound, out int end, out value))
        {
            value = default;
            return false;
        }
        _offset = _parser.StructuralOffset(start);
        _next = end;
        _built = end; // the next document starts a call of the tape builder, if it needs one
        return true;
    }

    /// <summary>Whether the current document starts and ends on the same line of the input.</summary>
    internal readonly bool IsOnOneLine
        => _utf8Json.Slice(_offset, _parser!.StructuralOffset(_next - 1) - _offset).IndexOf((byte)'\n') < 0;

    /// <summary>
    /// Where the next document starts in an input of <paramref name="length"/> bytes, byte order mark included; its end when
    /// there is none.
    /// </summary>
    internal readonly int NextOffset(int length)
        => _next < _count ? length - _utf8Json.Length + _parser!.StructuralOffset(_next) : length;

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
    /// input). A <c>foreach</c> does not move it (see the remarks of the type).
    /// </summary>
    public readonly int CurrentOffset => _offset;

    /// <summary>Returns a copy of this stream, at the same document (enables <c>foreach</c>): each moves on its own.</summary>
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
        // The common case first, in as few instructions as possible: a document that is an array or an object, built
        // by the tape builder of streams with the documents that follow it, and taken from the tape (each document of
        // NDJSON pays for this path). Within the documents of one call, only the generation needs a test: the others hold
        // from the call (the end of the input, an error, typed reads and a default stream all start a call). When it
        // differs, something else has used the tape since: another input, an error below, or another copy of this
        // stream, whose structurals are still there. This one then builds its documents again from where it is.
        int start = _next;
        SimdJsonParser? parser = _parser;
        int root = _following;
        if (start == _built || parser!.Document.Generation != _generation)
        {
            if (start >= _count || _done || parser is null || _keepNumberOffsets)
            {
                return MoveNextSlow(out error);
            }
            if (parser.InputVersion != _version)
            {
                SimdJsonParser.ThrowStreamReplaced();
            }
            SimdJsonDocument built = parser.Document;
            built.Generation++; // the call writes over the tape, whatever it returns: the documents before it end here
            ulong[] tape = built.Tape;
            int end = parser.IsInPlace
                ? parser.BuildNextInPlace(_utf8Json, start, _bound)
                : TapeBuilder.BuildNext<NoNumberOffsets>(_utf8Json, parser.Structurals, parser.Chars, tape, built.Strings, start, _bound, parser.MaxDepth);
            if (end <= 0)
            {
                // A scalar, or an error: the next call returns it, after the documents before it if any.
                int before = end < 0 ? TapeBuilder.BuiltBefore(tape, start, _bound) : start;
                if (before == start)
                {
                    _offset = parser.StructuralOffset(start);
                    return Fallback(start, end, out error);
                }
                tape[0] = TapeType.Make(TapeType.Root, (uint)tape[1] + 1); // it held the depth
                end = before;
            }
            _built = end;
            root = 1;
        }
        // The root's opening word points at its closing root word, which holds the next structural; the next
        // document's root follows it.
        SimdJsonDocument document = parser.Document;
        ulong[] words = document.Tape;
        int after = (int)(uint)words[root];
        _following = after + 1;
        _next = (int)(uint)words[after];
        _offset = (int)parser.Structurals[start];
        _current = document;
        _root = root;
        _generation = ++document.Generation; // no tape length: nothing reads it for the documents of a stream
        error = SimdJsonError.None;
        return true;
    }

    /// <summary>
    /// <see cref="TryMoveNext"/> after the tape builder of streams returned <paramref name="end"/>, not a document: an
    /// error, or a scalar document (0).
    /// </summary>
    private bool Fallback(int start, int end, out SimdJsonError error)
    {
        _current = null;
        _root = 0;
        _generation = 0;
        if (end < 0)
        {
            error = (SimdJsonError)(-end);
            _error = error;
            _done = true;
            return false;
        }
        error = _parser!.ParseScalarNext(_utf8Json, start, ref _next, _count);
        return Finish(error);
    }

    /// <summary><see cref="TryMoveNext"/> at the end of the stream, after an error, and for typed reads.</summary>
    private bool MoveNextSlow(out SimdJsonError error)
    {
        _current = null;
        _root = 0;
        _generation = 0;
        if (_done || _parser is null)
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

        // Typed reads: the documents that the fast path does not take.
        int start = _next;
        error = _parser.ParseNextKeepingNumberOffsets(_utf8Json, _version, ref _next, _count, _bound);
        _offset = _parser.StructuralOffset(start);
        return Finish(error);
    }

    /// <summary>The end of <see cref="TryMoveNext"/> once a document is parsed, or not.</summary>
    private bool Finish(SimdJsonError error)
    {
        _built = _next; // a document outside the calls of the tape builder of streams: the next one starts a call
        if (error != SimdJsonError.None)
        {
            _error = error;
            _done = true;
            return false;
        }
        SimdJsonDocument document = _parser!.Document;
        _current = document;
        _root = 1;
        _generation = document.Generation;
        return true;
    }
}
