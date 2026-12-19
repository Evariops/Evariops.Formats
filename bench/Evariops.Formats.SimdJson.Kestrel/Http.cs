using System.Buffers.Text;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Http;

namespace Evariops.Formats.SimdJson.Kestrel;

/// <summary>The answer to a read, the same bytes whichever library read: <c>{"count":N}</c>.</summary>
public sealed class CountResult(int count) : IResult
{
    /// <inheritdoc/>
    public Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.ContentType = "application/json; charset=utf-8";
        PipeWriter body = httpContext.Response.BodyWriter;
        Span<byte> span = body.GetSpan(32);
        "{\"count\":"u8.CopyTo(span);
        Utf8Formatter.TryFormat(count, span[9..], out int written);
        span[9 + written] = (byte)'}';
        body.Advance(10 + written);
        return Task.CompletedTask;
    }
}
