using System.Reflection;
using System.Runtime.CompilerServices;
using Evariops.Formats.SimdJson.AspNetCore.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;

namespace Evariops.Formats.SimdJson.AspNetCore;

/// <summary>Responses written by SimdJson, as <c>TypedResults.Ok(value)</c> writes them with System.Text.Json.</summary>
public static class SimdJsonResults
{
    /// <summary>A response that holds <paramref name="value"/> as JSON.</summary>
    /// <param name="value">The value, with code generated for its type.</param>
    /// <param name="statusCode">
    /// The status code, 200 by default. OpenAPI announces 200, whatever it is: it reads the types, not the calls. Use
    /// <see cref="Created{T}"/> for 201, and add <c>.Produces&lt;T&gt;(statusCode)</c> to the endpoint for another one.
    /// </param>
    /// <returns>The response.</returns>
    /// <remarks>
    /// The value is written straight into the response's memory, whole, then sent: for a long sequence,
    /// <see cref="Array{T}(IEnumerable{T})"/> sends as it writes.
    /// </remarks>
    public static SimdJsonResult<T> Json<T>(T? value, int statusCode = StatusCodes.Status200OK)
        where T : ISimdJsonSerializable<T>
        => new(value, statusCode);

    /// <summary>A 201 response that holds <paramref name="value"/> as JSON, as <c>TypedResults.Created(uri, value)</c>.</summary>
    /// <param name="uri">Where the new resource is, for the <c>Location</c> header; null to leave it out.</param>
    /// <param name="value">The value, with code generated for its type.</param>
    /// <returns>The response.</returns>
    public static SimdJsonCreatedResult<T> Created<T>(string? uri, T? value)
        where T : ISimdJsonSerializable<T>
        => new(uri, value);

    /// <summary>
    /// A response that holds <paramref name="values"/> as a JSON array, sent every 64 KB as it is written: the response
    /// holds little memory however long the sequence, and the client reads it as it comes. An <c>IAsyncEnumerable</c> is
    /// also sent whenever its next value is not there yet.
    /// </summary>
    /// <param name="values">The values.</param>
    /// <returns>The response.</returns>
    public static SimdJsonArrayResult<T> Array<T>(IEnumerable<T?> values)
        where T : ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(values);
        return new SimdJsonArrayResult<T>(values, null);
    }

    /// <inheritdoc cref="Array{T}(IEnumerable{T})"/>
    [OverloadResolutionPriority(1)]   // for a sequence that is both: it is there to be awaited
    public static SimdJsonArrayResult<T> Array<T>(IAsyncEnumerable<T?> values)
        where T : ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(values);
        return new SimdJsonArrayResult<T>(null, values);
    }

    /// <summary>OpenAPI's view of a JSON response.</summary>
    internal sealed class ProducesJson(Type type, int statusCode) : IProducesResponseTypeMetadata
    {
        public Type? Type => type;

        public int StatusCode => statusCode;

        public string? Description => null;

        public IEnumerable<string> ContentTypes { get; } = ["application/json"];
    }
}

/// <summary>A response that holds a value as JSON, written by SimdJson (<see cref="SimdJsonResults.Json{T}"/>).</summary>
/// <typeparam name="T">The type of the value.</typeparam>
public sealed class SimdJsonResult<T> : IResult, IStatusCodeHttpResult, IValueHttpResult, IValueHttpResult<T>, IEndpointMetadataProvider
    where T : ISimdJsonSerializable<T>
{
    internal SimdJsonResult(T? value, int statusCode)
    {
        Value = value;
        StatusCode = statusCode;
    }

    /// <summary>The value.</summary>
    public T? Value { get; }

    /// <summary>The status code.</summary>
    public int StatusCode { get; }

    int? IStatusCodeHttpResult.StatusCode => StatusCode;

    object? IValueHttpResult.Value => Value;

    /// <inheritdoc/>
    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        httpContext.Response.StatusCode = StatusCode;
        return ResponseBodies.WriteAsync(httpContext.Response, Value, httpContext.RequestAborted);
    }

    /// <summary>Says that the endpoint answers JSON of type <typeparamref name="T"/>, for OpenAPI.</summary>
    /// <param name="method">The endpoint's method.</param>
    /// <param name="builder">The endpoint.</param>
    public static void PopulateMetadata(MethodInfo method, EndpointBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Metadata.Add(new SimdJsonResults.ProducesJson(typeof(T), StatusCodes.Status200OK));
    }
}

/// <summary>A 201 response that holds a value as JSON, written by SimdJson (<see cref="SimdJsonResults.Created{T}"/>).</summary>
/// <typeparam name="T">The type of the value.</typeparam>
public sealed class SimdJsonCreatedResult<T> : IResult, IStatusCodeHttpResult, IValueHttpResult, IValueHttpResult<T>, IEndpointMetadataProvider
    where T : ISimdJsonSerializable<T>
{
    internal SimdJsonCreatedResult(string? location, T? value)
    {
        Location = location;
        Value = value;
    }

    /// <summary>The value.</summary>
    public T? Value { get; }

    /// <summary>The <c>Location</c> header, null for none.</summary>
    public string? Location { get; }

    /// <summary>The status code, 201.</summary>
    public int StatusCode => StatusCodes.Status201Created;

    int? IStatusCodeHttpResult.StatusCode => StatusCode;

    object? IValueHttpResult.Value => Value;

    /// <inheritdoc/>
    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        httpContext.Response.StatusCode = StatusCode;
        if (Location is not null)
        {
            httpContext.Response.Headers.Location = Location;
        }
        return ResponseBodies.WriteAsync(httpContext.Response, Value, httpContext.RequestAborted);
    }

    /// <summary>Says that the endpoint answers 201 with JSON of type <typeparamref name="T"/>, for OpenAPI.</summary>
    /// <param name="method">The endpoint's method.</param>
    /// <param name="builder">The endpoint.</param>
    public static void PopulateMetadata(MethodInfo method, EndpointBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Metadata.Add(new SimdJsonResults.ProducesJson(typeof(T), StatusCodes.Status201Created));
    }
}

/// <summary>A response that holds a sequence as a JSON array, written by SimdJson as it goes (<see cref="SimdJsonResults.Array{T}(IEnumerable{T})"/>).</summary>
/// <typeparam name="T">The type of the values.</typeparam>
public sealed class SimdJsonArrayResult<T> : IResult, IEndpointMetadataProvider
    where T : ISimdJsonSerializable<T>
{
    private readonly IEnumerable<T?>? _values;
    private readonly IAsyncEnumerable<T?>? _asyncValues;

    internal SimdJsonArrayResult(IEnumerable<T?>? values, IAsyncEnumerable<T?>? asyncValues)
    {
        _values = values;
        _asyncValues = asyncValues;
    }

    /// <inheritdoc/>
    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        return _values is not null
            ? ResponseBodies.WriteArrayAsync(httpContext.Response, _values, httpContext.RequestAborted)
            : ResponseBodies.WriteArrayAsync(httpContext.Response, _asyncValues!, httpContext.RequestAborted);
    }

    /// <summary>Says that the endpoint answers a JSON array of <typeparamref name="T"/>, for OpenAPI.</summary>
    /// <param name="method">The endpoint's method.</param>
    /// <param name="builder">The endpoint.</param>
    public static void PopulateMetadata(MethodInfo method, EndpointBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Metadata.Add(new SimdJsonResults.ProducesJson(typeof(T[]), StatusCodes.Status200OK));
    }
}
