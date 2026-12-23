using System.Runtime.ExceptionServices;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>Some whole lines of an input, and their rank among its blocks.</summary>
internal readonly record struct LineBlock(int Index, int Start, int End);

/// <summary>What <see cref="SimdJsonLines"/> does with the documents of some lines.</summary>
internal interface ILineDocuments
{
    /// <summary>Reads the documents of <paramref name="lines"/> in one pass, and gives them to whoever wants them.</summary>
    /// <param name="parser">The parser, for this call alone.</param>
    /// <param name="lines">Whole lines.</param>
    /// <param name="exception">Why the document at the offset returned cannot be read, if the parser says so.</param>
    /// <param name="cancellationToken">Ends the read between two documents.</param>
    /// <returns>
    /// The length of <paramref name="lines"/> when all of them are read; otherwise where the first document that was not
    /// given starts: it cannot be read, it is not on one line, or the read was cancelled.
    /// </returns>
    int Read(SimdJsonParser parser, ReadOnlySpan<byte> lines, out SimdJsonException? exception, CancellationToken cancellationToken);
}

/// <summary>Gives the values read from lines to a delegate.</summary>
internal sealed class LineValues<T>(Action<T?> body) : ILineDocuments
    where T : ISimdJsonSerializable<T>
{
    public int Read(SimdJsonParser parser, ReadOnlySpan<byte> lines, out SimdJsonException? exception, CancellationToken cancellationToken)
    {
        exception = null;
        SimdJsonDocumentStream<T> values = parser.DeserializeMany<T>(lines);
        int start = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!values.TryMoveNextOrExplain(out exception))
            {
                return exception is null ? lines.Length : start;
            }
            if (!values.Documents.IsOnOneLine)
            {
                return start;
            }
            body(values.Current);
            start = values.Documents.NextOffset(lines.Length);
        }
        return start;
    }
}

/// <summary>Gives the documents parsed from lines to a delegate.</summary>
internal sealed class LineElements(Action<SimdJsonElement> body) : ILineDocuments
{
    public int Read(SimdJsonParser parser, ReadOnlySpan<byte> lines, out SimdJsonException? exception, CancellationToken cancellationToken)
    {
        exception = null;
        SimdJsonDocumentStream documents = parser.ParseMany(lines);
        int start = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!documents.TryMoveNext(out SimdJsonError error))
            {
                exception = error == SimdJsonError.None ? null : new SimdJsonException(error);
                return exception is null ? lines.Length : start;
            }
            if (!documents.IsOnOneLine)
            {
                return start;
            }
            body(documents.Current);
            start = documents.NextOffset(lines.Length);
        }
        return start;
    }
}

/// <summary>
/// An input cut at its newlines, for tasks that take its blocks in order and read them side by side. Keeps the first
/// failure, in the order of the lines and not of time, and the parsers between two blocks.
/// </summary>
internal sealed class LineBlocks(ReadOnlyMemory<byte> utf8Lines, int blockSize)
{
    private readonly Lock _lock = new();
    private readonly Stack<SimdJsonParser> _parsers = new();
    private int _next;
    private int _index;
    private bool _interrupted;
    private volatile bool _failed;
    private int _failedIndex;
    private ExceptionDispatchInfo? _failure;

    /// <summary>The number of blocks, or more: each has the size asked for at least, but the last one.</summary>
    public int CountAtMost => utf8Lines.IsEmpty ? 0 : (utf8Lines.Length - 1) / blockSize + 1;

    /// <summary>The next block; false after the last one, or once a block has failed: the ones before it are all taken.</summary>
    public bool TryTake(out LineBlock block)
    {
        lock (_lock)
        {
            ReadOnlySpan<byte> rest = utf8Lines.Span.Slice(_next);
            if (rest.IsEmpty || _failed)
            {
                block = default;
                return false;
            }
            int length = rest.Length;
            if (length > blockSize)
            {
                int newline = rest.Slice(blockSize - 1).IndexOf((byte)'\n');
                length = newline < 0 ? length : blockSize + newline;
            }
            block = new LineBlock(_index++, _next, _next + length);
            _next += length;
            return true;
        }
    }

    /// <summary>Reads a block. Does not throw: what goes wrong is kept for <see cref="ThrowIfFailed"/>.</summary>
    /// <remarks>
    /// In one pass, then one line at a time from the first one at fault: the parser checks the whole of its input before it
    /// gives a document, so that an invalid character in the last line would hide the lines before it. A document over
    /// several lines is refused in the same way: a cut could have come in the middle of it.
    /// </remarks>
    public void Read(LineBlock block, SimdJsonParser parser, ILineDocuments documents, CancellationToken cancellationToken)
    {
        try
        {
            ReadOnlySpan<byte> lines = utf8Lines.Span.Slice(0, block.End);
            int start = block.Start;
            int end = block.End;
            bool together = true;
            while (start < block.End)
            {
                // A byte order mark is skipped at the start of the input, and not in a line: with the newline before it, it
                // is not at the start of what is read.
                int from = start > 0 && lines.Slice(start).StartsWith("\uFEFF"u8) ? start - 1 : start;
                int read = from + documents.Read(parser, lines.Slice(from, end - from), out SimdJsonException? exception, cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                {
                    lock (_lock)
                    {
                        _interrupted = true;
                    }
                    return;
                }
                start = Math.Max(read, start);
                if (start != end && !together)
                {
                    int line = lines.Slice(0, start).Count((byte)'\n') + 1;
                    throw new SimdJsonException(exception!.Error, exception.Path, $"Line {line}: {exception.Message}");
                }
                together = false;
                int newline = lines.Slice(start).IndexOf((byte)'\n');
                end = newline < 0 ? block.End : start + newline + 1;
            }
        }
        catch (Exception exception)
        {
            lock (_lock)
            {
                if (!_failed || block.Index < _failedIndex)
                {
                    _failedIndex = block.Index;
                    _failure = ExceptionDispatchInfo.Capture(exception);
                    _failed = true;
                }
            }
        }
    }

    /// <summary>Throws what the block of rank <paramref name="index"/>, or one before it, has failed on. All of them have been read.</summary>
    public void ThrowIfFailed(int index)
    {
        if (!_failed)
        {
            return;
        }
        lock (_lock)
        {
            if (_failedIndex <= index)
            {
                _failure!.Throw();
            }
        }
    }

    /// <summary>Whether no block is left, and none was given up.</summary>
    public bool AreAllRead
    {
        get
        {
            lock (_lock)
            {
                return _next == utf8Lines.Length && !_interrupted;
            }
        }
    }

    /// <summary>A parser that another task has done with, or one of those that the static methods share.</summary>
    public SimdJsonParser RentParser()
    {
        lock (_lock)
        {
            if (_parsers.TryPop(out SimdJsonParser? parser))
            {
                return parser;
            }
        }
        return SimdJsonSerializer.RentLargeParser();
    }

    /// <summary>Keeps a parser for the next blocks.</summary>
    public void ReturnParser(SimdJsonParser parser)
    {
        lock (_lock)
        {
            _parsers.Push(parser);
        }
    }

    /// <summary>Gives the parsers back to the static methods, once no task reads.</summary>
    public void ReleaseParsers()
    {
        lock (_lock)
        {
            while (_parsers.TryPop(out SimdJsonParser? parser))
            {
                SimdJsonSerializer.ReturnLargeParser(parser);
            }
        }
    }
}
