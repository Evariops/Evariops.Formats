using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Evariops.Formats.SimdJson.AspNetCore.Internal;

/// <summary>Reads whole request bodies with SimdJson, over the pipes of ASP.NET Core.</summary>
internal static class RequestBodies
{
    /// <summary>One of the parser's <c>TryDeserialize</c> methods: the exception says what went wrong, and is not thrown.</summary>
    internal delegate void Reader<T>(SimdJsonParser parser, ReadOnlySpan<byte> utf8Json, out T? value, out SimdJsonException? exception);

    /// <summary>
    /// Reads the whole body, then the value it holds: SimdJson needs the whole document. The server's limit on the size
    /// of a request body bounds what is kept (Kestrel answers 413 beyond it).
    /// </summary>
    /// <exception cref="BadHttpRequestException">
    /// 415 for a body that is not JSON or whose charset is unknown, 400 for JSON that does not read.
    /// </exception>
    public static async ValueTask<T?> ReadAsync<T>(HttpRequest request, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
    {
        if (!request.HasJsonContentType())
        {
            throw new BadHttpRequestException($"The request body is not JSON (Content-Type: {request.ContentType}).", StatusCodes.Status415UnsupportedMediaType);
        }
        (T? value, SimdJsonException? exception) = await TryReadAsync<T>(request, ReadValue, cancellationToken).ConfigureAwait(false);
        if (exception is not null)
        {
            throw new BadHttpRequestException("The request body does not read as JSON of the expected type: " + exception.Message,
                StatusCodes.Status400BadRequest, exception);
        }
        return value;
    }

    /// <summary>Reads a value (a <see cref="Reader{T}"/>).</summary>
    public static void ReadValue<T>(SimdJsonParser parser, ReadOnlySpan<byte> utf8Json, out T? value, out SimdJsonException? exception)
        where T : ISimdJsonSerializable<T>
        => parser.TryDeserialize(utf8Json, out value, out exception);

    /// <summary>Reads the whole body, then what it holds, or what went wrong without throwing.</summary>
    /// <exception cref="BadHttpRequestException">415 for a charset that .NET does not know.</exception>
    public static async ValueTask<(T? Value, SimdJsonException? Exception)> TryReadAsync<T>(HttpRequest request, Reader<T> reader, CancellationToken cancellationToken)
    {
        PipeReader body = OpenUtf8(request, out bool transcoded);
        try
        {
            while (true)
            {
                ReadResult result = await body.ReadAsync(cancellationToken).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;
                if (result.IsCompleted)
                {
                    try
                    {
                        SimdJsonException? exception = Read(buffer, reader, out T? value);
                        return (value, exception);
                    }
                    finally
                    {
                        body.AdvanceTo(buffer.End);
                    }
                }
                body.AdvanceTo(buffer.Start, buffer.End);   // keep it all, and wait for more
            }
        }
        finally
        {
            if (transcoded)
            {
                await body.CompleteAsync().ConfigureAwait(false);
            }
        }
    }

    private static SimdJsonException? Read<T>(ReadOnlySequence<byte> utf8Json, Reader<T> reader, out T? value)
    {
        if (utf8Json.IsSingleSegment)
        {
            return Read(utf8Json.FirstSpan, reader, out value);
        }
        int length = checked((int)utf8Json.Length);
        byte[] copy = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            utf8Json.CopyTo(copy);
            return Read(copy.AsSpan(0, length), reader, out value);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copy);
        }
    }

    // Bodies come from anyone, and are often invalid: the parser reports a failure without throwing.
    private static SimdJsonException? Read<T>(ReadOnlySpan<byte> utf8Json, Reader<T> reader, out T? value)
    {
        SimdJsonParser parser = ParserPool.Shared.Rent();
        try
        {
            reader(parser, utf8Json, out value, out SimdJsonException? exception);
            return exception;
        }
        finally
        {
            ParserPool.Shared.Return(parser);
        }
    }

    // ------------------------------------------------------------------ charset

    /// <summary>
    /// The body as UTF-8: the request's own pipe, which belongs to the server, or one that transcodes it when the
    /// Content-Type names another charset, as System.Text.Json's binding does. That one is for the caller to complete.
    /// </summary>
    /// <exception cref="BadHttpRequestException">415 for a charset that .NET does not know.</exception>
    public static PipeReader OpenUtf8(HttpRequest request, out bool transcoded)
    {
        if (!TryGetEncoding(request.ContentType, out Encoding? encoding))
        {
            throw new BadHttpRequestException($"The charset of the request body is not known (Content-Type: {request.ContentType}).", StatusCodes.Status415UnsupportedMediaType);
        }
        transcoded = encoding is not null;
        return encoding is null
            ? request.BodyReader
            : PipeReader.Create(Encoding.CreateTranscodingStream(request.Body, encoding, Encoding.UTF8, leaveOpen: true));
    }

    /// <summary>The encoding that a Content-Type names; null for UTF-8, named or not. False for one .NET does not know.</summary>
    public static bool TryGetEncoding(string? contentType, out Encoding? encoding)
    {
        encoding = null;
        // Nearly every request stops here, without parsing the header: "application/json", with or without "; charset=utf-8".
        if (contentType is null || !contentType.Contains("charset", StringComparison.OrdinalIgnoreCase)
            || contentType.EndsWith("; charset=utf-8", StringComparison.OrdinalIgnoreCase)
            || !MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? parsed))
        {
            return true;
        }
        StringSegment charset = HeaderUtilities.RemoveQuotes(parsed.Charset);
        if (StringSegment.IsNullOrEmpty(charset) || charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        try
        {
            Encoding named = Encoding.GetEncoding(charset.ToString());
            encoding = named.CodePage == Encoding.UTF8.CodePage ? null : named;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
