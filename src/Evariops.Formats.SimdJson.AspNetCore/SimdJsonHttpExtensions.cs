using Evariops.Formats.SimdJson.AspNetCore.Internal;
using Microsoft.AspNetCore.Http;

namespace Evariops.Formats.SimdJson.AspNetCore;

/// <summary>Reads requests and writes responses with SimdJson, where a handler works on the <see cref="HttpContext"/>.</summary>
public static class SimdJsonHttpExtensions
{
    /// <summary>Reads the whole request body, then the value it holds (see <see cref="SimdJsonBody{T}"/>).</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the wait for the body.</param>
    /// <returns>The value; <c>null</c> for a body that reads <c>null</c>.</returns>
    /// <exception cref="BadHttpRequestException">415 for a body that is not JSON, 400 for JSON that does not read.</exception>
    public static ValueTask<T?> ReadFromSimdJsonAsync<T>(this HttpRequest request, CancellationToken cancellationToken = default)
        where T : ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(request);
        return Bodies.ReadAsync<T>(request, cancellationToken);
    }

    /// <summary>
    /// Reads a request body of newline-delimited JSON (NDJSON, JSON Lines) as it arrives: the lines received so far are
    /// parsed together, in one SIMD pass, and the body is never held whole. For bulk uploads.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="maxLineBytes">The longest line accepted, 1 MiB by default: past it, the read fails with 413.</param>
    /// <param name="cancellationToken">Cancels the wait for more lines.</param>
    /// <returns>The values, one per line; lines that read <c>null</c> are skipped.</returns>
    /// <exception cref="BadHttpRequestException">400 for a line that does not read, 413 for a line too long.</exception>
    public static IAsyncEnumerable<T> ReadSimdJsonLinesAsync<T>(this HttpRequest request, int maxLineBytes = 1 << 20,
        CancellationToken cancellationToken = default)
        where T : class, ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLineBytes, 1);
        return Bodies.ReadLinesAsync<T>(request, maxLineBytes, cancellationToken);
    }

    /// <summary>Writes <paramref name="value"/> as the response body, straight into the response's memory.</summary>
    /// <param name="response">The response.</param>
    /// <param name="value">The value.</param>
    /// <param name="cancellationToken">Cancels the sending.</param>
    /// <returns>The writing.</returns>
    public static Task WriteAsSimdJsonAsync<T>(this HttpResponse response, T? value, CancellationToken cancellationToken = default)
        where T : ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(response);
        return Bodies.WriteAsync(response, value, cancellationToken);
    }

    /// <summary>Writes <paramref name="values"/> as a JSON array, sent every 64 KB as it is written.</summary>
    /// <param name="response">The response.</param>
    /// <param name="values">The values.</param>
    /// <param name="cancellationToken">Cancels the sending.</param>
    /// <returns>The writing.</returns>
    public static Task WriteAsSimdJsonArrayAsync<T>(this HttpResponse response, IAsyncEnumerable<T?> values, CancellationToken cancellationToken = default)
        where T : ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(values);
        return Bodies.WriteArrayAsync(response, values, cancellationToken);
    }
}
