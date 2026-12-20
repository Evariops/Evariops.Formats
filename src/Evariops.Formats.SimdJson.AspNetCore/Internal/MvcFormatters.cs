using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.Net.Http.Headers;

namespace Evariops.Formats.SimdJson.AspNetCore.Internal;

/// <summary>
/// What MVC needs from SimdJson for one type, which it knows only at run time: the generic methods of
/// <see cref="Bodies"/>, made for that type once and kept.
/// </summary>
[RequiresDynamicCode(Messages.Mvc)]
internal sealed class TypeCodec
{
    private static readonly ConcurrentDictionary<Type, TypeCodec?> s_codecs = new();

    private TypeCodec(Func<HttpRequest, CancellationToken, ValueTask<(object?, SimdJsonException?)>> read, Func<HttpResponse, object?, CancellationToken, Task> write)
    {
        Read = read;
        Write = write;
    }

    public Func<HttpRequest, CancellationToken, ValueTask<(object? Value, SimdJsonException? Exception)>> Read { get; }

    public Func<HttpResponse, object?, CancellationToken, Task> Write { get; }

    /// <summary>The codec of <paramref name="type"/>; null unless it implements <c>ISimdJsonSerializable</c> of itself.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2060", Justification = "The type arguments are the model types MVC hands over, which the application keeps.")]
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "The type arguments are the model types MVC hands over, which the application keeps.")]
    public static TypeCodec? For(Type type) => s_codecs.GetOrAdd(type, static type =>
    {
        bool serializable = type.GetInterfaces().Any(i => i.IsGenericType
            && i.GetGenericTypeDefinition() == typeof(ISimdJsonSerializable<>) && i.GetGenericArguments()[0] == type);
        if (!serializable)
        {
            return null;
        }
        MethodInfo read = typeof(TypeCodec).GetMethod(nameof(ReadAsync), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(type);
        MethodInfo write = typeof(TypeCodec).GetMethod(nameof(WriteAsync), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(type);
        return new TypeCodec(
            read.CreateDelegate<Func<HttpRequest, CancellationToken, ValueTask<(object?, SimdJsonException?)>>>(),
            write.CreateDelegate<Func<HttpResponse, object?, CancellationToken, Task>>());
    });

    private static async ValueTask<(object?, SimdJsonException?)> ReadAsync<T>(HttpRequest request, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
    {
        (T? value, SimdJsonException? exception) = await Bodies.TryReadAsync<T>(request, cancellationToken).ConfigureAwait(false);
        return (value, exception);
    }

    private static Task WriteAsync<T>(HttpResponse response, object? value, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
        => Bodies.WriteAsync(response, (T?)value, cancellationToken);
}

/// <summary>Reads the bodies of MVC actions whose model type has SimdJson code; the other types go to the next formatter.</summary>
[RequiresDynamicCode(Messages.Mvc)]
internal sealed class SimdJsonInputFormatter : InputFormatter
{
    public SimdJsonInputFormatter()
    {
        SupportedMediaTypes.Add(MediaTypeHeaderValue.Parse("application/json"));
        SupportedMediaTypes.Add(MediaTypeHeaderValue.Parse("text/json"));
        SupportedMediaTypes.Add(MediaTypeHeaderValue.Parse("application/*+json"));
    }

    protected override bool CanReadType(Type type) => TypeCodec.For(type) is not null;

    public override async Task<InputFormatterResult> ReadRequestBodyAsync(InputFormatterContext context)
    {
        TypeCodec codec = TypeCodec.For(context.ModelType)!;
        HttpContext http = context.HttpContext;
        (object? value, SimdJsonException? exception) = await codec.Read(http.Request, http.RequestAborted).ConfigureAwait(false);
        if (exception is not null)
        {
            // As System.Text.Json's formatter: the error under the JSON path of the value at fault ($.items[3].id).
            context.ModelState.TryAddModelError(exception.Path ?? "$", exception.Message);
            return await InputFormatterResult.FailureAsync().ConfigureAwait(false);
        }
        return value is null && !context.TreatEmptyInputAsDefaultValue
            ? await InputFormatterResult.NoValueAsync().ConfigureAwait(false)
            : await InputFormatterResult.SuccessAsync(value).ConfigureAwait(false);
    }
}

/// <summary>Writes the results of MVC actions whose type has SimdJson code; the other types go to the next formatter.</summary>
[RequiresDynamicCode(Messages.Mvc)]
internal sealed class SimdJsonOutputFormatter : OutputFormatter
{
    public SimdJsonOutputFormatter()
    {
        SupportedMediaTypes.Add(MediaTypeHeaderValue.Parse("application/json"));
        SupportedMediaTypes.Add(MediaTypeHeaderValue.Parse("text/json"));
        SupportedMediaTypes.Add(MediaTypeHeaderValue.Parse("application/*+json"));
    }

    protected override bool CanWriteType(Type? type) => type is not null && TypeCodec.For(type) is not null;

    public override Task WriteResponseBodyAsync(OutputFormatterWriteContext context)
    {
        Type type = context.Object?.GetType() ?? context.ObjectType!;
        TypeCodec codec = TypeCodec.For(type) ?? TypeCodec.For(context.ObjectType!)!;
        HttpContext http = context.HttpContext;
        return codec.Write(http.Response, context.Object, http.RequestAborted);
    }
}

internal static class Messages
{
    public const string Mvc = "MVC hands models over as Type objects: SimdJson makes its generic methods for them at run time. Use minimal APIs with SimdJsonBody<T> and SimdJsonResults under Native AOT.";
}
