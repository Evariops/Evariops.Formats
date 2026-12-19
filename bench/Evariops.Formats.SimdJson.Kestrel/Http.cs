using System.Buffers.Text;
using System.IO.Pipelines;
using Evariops.Formats.SimdJson.Recipes;
using Microsoft.AspNetCore.Http;

namespace Evariops.Formats.SimdJson.Kestrel;

/// <summary>
/// A request body read with SimdJson, as a parameter of a minimal API: what a <c>[FromBody] T</c> parameter does with
/// System.Text.Json. Invalid JSON is a 400, as there.
/// </summary>
public sealed class SimdJsonBody<T>
    where T : ISimdJsonSerializable<T>
{
    private const long MaxBytes = 8 << 20;

    private SimdJsonBody(T? value) => Value = value;

    /// <summary>The value the body holds.</summary>
    public T? Value { get; }

    /// <summary>Reads the body: the minimal API calls this for a parameter of this type.</summary>
    public static async ValueTask<SimdJsonBody<T>?> BindAsync(HttpContext context)
    {
        try
        {
            return new SimdJsonBody<T>(await JsonBodies.ReadAsync<T>(context.Request.BodyReader, MaxBytes, context.RequestAborted).ConfigureAwait(false));
        }
        catch (SimdJsonException exception)
        {
            throw new BadHttpRequestException("The request body does not read: " + exception.Message, StatusCodes.Status400BadRequest, exception);
        }
        catch (InvalidDataException exception)
        {
            throw new BadHttpRequestException(exception.Message, StatusCodes.Status413PayloadTooLarge, exception);
        }
    }
}

/// <summary>A response written with SimdJson, as <c>TypedResults.Ok(value)</c> writes one with System.Text.Json.</summary>
public sealed class SimdJsonResult<T>(T? value) : IResult
    where T : ISimdJsonSerializable<T>
{
    /// <inheritdoc/>
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.ContentType = "application/json; charset=utf-8";
        await JsonBodies.WriteAsync(httpContext.Response.BodyWriter, value, httpContext.RequestAborted).ConfigureAwait(false);
    }
}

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
