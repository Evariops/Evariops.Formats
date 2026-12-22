using System.Reflection;
using Evariops.Formats.SimdJson.AspNetCore.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;

namespace Evariops.Formats.SimdJson.AspNetCore;

/// <summary>
/// A request body read by SimdJson, as a parameter of a minimal API: what <c>[FromBody] T</c> does with System.Text.Json.
/// </summary>
/// <typeparam name="T">The type the body holds, with code generated for it (<see cref="SimdJsonSerializableAttribute"/>).</typeparam>
/// <remarks>
/// <para>
/// <c>app.MapPost("/orders", (SimdJsonBody&lt;Order&gt; body) =&gt; ...)</c> reads the whole body, then parses it in one
/// go. A body that is not JSON is answered 415, JSON that does not fit <typeparamref name="T"/> 400, with the JSON path
/// of the value at fault in the message, as System.Text.Json's binding answers. The server's limit on the size of a
/// request body applies (Kestrel answers 413 beyond it, 30 MB by default): SimdJson takes about ten times a body's size
/// while it reads it, so give each endpoint the limit it needs, with
/// <c>.WithMetadata(new RequestSizeLimitAttribute(bytes))</c>.
/// </para>
/// <para>
/// A body in another charset than UTF-8, named by its Content-Type, is transcoded first; one that .NET does not know is
/// answered 415.
/// </para>
/// <para>OpenAPI sees the parameter as a JSON body of type <typeparamref name="T"/>.</para>
/// </remarks>
public sealed class SimdJsonBody<T> : IEndpointParameterMetadataProvider
    where T : ISimdJsonSerializable<T>
{
    /// <summary>Creates a body that holds <paramref name="value"/>, to call a handler without a request: in its tests.</summary>
    /// <param name="value">The value.</param>
    public SimdJsonBody(T? value) => Value = value;

    /// <summary>The value the body holds; <c>null</c> for a body that reads <c>null</c>.</summary>
    public T? Value { get; }

    /// <summary>Reads the body: minimal APIs call this for a parameter of this type.</summary>
    /// <param name="context">The request.</param>
    /// <returns>The body.</returns>
    /// <exception cref="BadHttpRequestException">415 for a body that is not JSON or whose charset is unknown, 400 for JSON that does not read.</exception>
    public static async ValueTask<SimdJsonBody<T>?> BindAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new SimdJsonBody<T>(await RequestBodies.ReadAsync<T>(context.Request, context.RequestAborted).ConfigureAwait(false));
    }

    /// <summary>Says that the endpoint accepts a JSON body of type <typeparamref name="T"/>, for OpenAPI.</summary>
    /// <param name="parameter">The parameter.</param>
    /// <param name="builder">The endpoint.</param>
    public static void PopulateMetadata(ParameterInfo parameter, EndpointBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Metadata.Add(new AcceptsJson(typeof(T)));
    }

    private sealed class AcceptsJson(Type type) : IAcceptsMetadata
    {
        public IReadOnlyList<string> ContentTypes { get; } = ["application/json"];

        public Type? RequestType => type;

        public bool IsOptional => false;
    }
}
