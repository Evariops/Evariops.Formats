using System.Runtime.CompilerServices;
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
    /// <exception cref="BadHttpRequestException">415 for a body that is not JSON or whose charset is unknown, 400 for JSON that does not read.</exception>
    public static ValueTask<T?> ReadFromSimdJsonAsync<T>(this HttpRequest request, CancellationToken cancellationToken = default)
        where T : ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(request);
        return RequestBodies.ReadAsync<T>(request, cancellationToken);
    }

    /// <summary>
    /// Reads a request body of newline-delimited JSON (NDJSON, JSON Lines) as it arrives: the lines received so far are
    /// parsed together, in one SIMD pass, and the body is never held whole. For bulk uploads.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="maxLineBytes">The longest line accepted, 1 MiB by default, its newline not counted: past it, the read fails with 413.</param>
    /// <param name="cancellationToken">Cancels the wait for more lines.</param>
    /// <returns>The values, one per line; lines that read <c>null</c> are skipped.</returns>
    /// <remarks>
    /// The values of the lines before one at fault are given first, then the exception, whose message has the number of the
    /// line: what the handler sees does not depend on how the network has cut the body. A value stands on one line.
    /// </remarks>
    /// <exception cref="BadHttpRequestException">
    /// 400 for a line that does not read, 413 for a line too long, 415 for a charset that .NET does not know.
    /// </exception>
    public static IAsyncEnumerable<T> ReadSimdJsonLinesAsync<T>(this HttpRequest request, int maxLineBytes = 1 << 20,
        CancellationToken cancellationToken = default)
        where T : class, ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLineBytes, 1);
        return RequestLines.ReadAsync<T>(request, maxLineBytes, cancellationToken);
    }

    /// <summary>Writes <paramref name="value"/> as the response body, straight into the response's memory.</summary>
    /// <param name="response">The response.</param>
    /// <param name="value">The value.</param>
    /// <param name="cancellationToken">Cancels the sending.</param>
    /// <returns>The writing.</returns>
    /// <remarks>
    /// When the value fails to write (a property that throws) after its first kilobytes, the connection is aborted: they
    /// are in the response, which cannot take them back.
    /// </remarks>
    public static Task WriteAsSimdJsonAsync<T>(this HttpResponse response, T? value, CancellationToken cancellationToken = default)
        where T : ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(response);
        return ResponseBodies.WriteAsync(response, value, cancellationToken);
    }

    /// <summary>Writes <paramref name="values"/> as a JSON array, sent every 64 KB as it is written.</summary>
    /// <param name="response">The response.</param>
    /// <param name="values">The values.</param>
    /// <param name="cancellationToken">Cancels the sending.</param>
    /// <returns>The writing.</returns>
    /// <remarks>
    /// When an item fails to write after others are in the response, the connection is aborted: the client gets a broken
    /// response rather than an array that looks complete.
    /// </remarks>
#pragma warning disable RS0026 // Two overloads with an optional parameter: the same one, and never ambiguous (see the priority below).
    public static Task WriteAsSimdJsonArrayAsync<T>(this HttpResponse response, IEnumerable<T?> values, CancellationToken cancellationToken = default)
#pragma warning restore RS0026
        where T : ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(values);
        return ResponseBodies.WriteArrayAsync(response, values, cancellationToken);
    }

    /// <summary>
    /// Writes <paramref name="values"/> as a JSON array, sent every 64 KB as it is written, and whenever the next value is
    /// not there yet: the client gets each value when there is one.
    /// </summary>
    /// <inheritdoc cref="WriteAsSimdJsonArrayAsync{T}(HttpResponse, IEnumerable{T}, CancellationToken)"/>
    [OverloadResolutionPriority(1)]   // for a sequence that is both: it is there to be awaited
    public static Task WriteAsSimdJsonArrayAsync<T>(this HttpResponse response, IAsyncEnumerable<T?> values, CancellationToken cancellationToken = default)
        where T : ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(values);
        return ResponseBodies.WriteArrayAsync(response, values, cancellationToken);
    }
}
