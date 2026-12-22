using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.Net.Http.Headers;

namespace Evariops.Formats.SimdJson.AspNetCore.Internal;

/// <summary>
/// What MVC needs from SimdJson for one type, which it knows only at run time: the generic methods of
/// <see cref="RequestBodies"/> and <see cref="ResponseBodies"/>, made for that type once and kept.
/// </summary>
/// <remarks>
/// The types are those with SimdJson's code, and the sequences of them, which would otherwise go to System.Text.Json: the
/// same model would have other property names in a list than alone.
/// </remarks>
[RequiresDynamicCode(Messages.Mvc)]
internal sealed class TypeCodec
{
    private const string ModelTypes = "The type arguments are the model types MVC hands over, which the application keeps.";

    private static readonly ConcurrentDictionary<Type, TypeCodec?> s_codecs = new();

    private TypeCodec(Type model, string? read, string write)
    {
        Read = read is null ? null : Method(read, model).CreateDelegate<Func<HttpRequest, CancellationToken, ValueTask<(object?, SimdJsonException?)>>>();
        Write = Method(write, model).CreateDelegate<Func<HttpResponse, object?, CancellationToken, Task>>();
        IsHandWritten = !model.IsDefined(typeof(SimdJsonSerializableAttribute), inherit: false);
    }

    /// <summary>Null for a sequence that only writes, such as the result of a LINQ query.</summary>
    public Func<HttpRequest, CancellationToken, ValueTask<(object? Value, SimdJsonException? Exception)>>? Read { get; }

    public Func<HttpResponse, object?, CancellationToken, Task> Write { get; }

    /// <summary>Whether the application wrote the code of the type itself, rather than the generator.</summary>
    private bool IsHandWritten { get; }

    /// <summary>The codec of a type that has code, or of a sequence of one; null for any other type.</summary>
    public static TypeCodec? For(Type type) => s_codecs.GetOrAdd(type, static type =>
    {
        if (HasCode(type))
        {
            return new TypeCodec(type, nameof(ReadValueAsync), nameof(WriteValueAsync));
        }
        if (type.IsSZArray)
        {
            Type element = type.GetElementType()!;
            return HasCode(element) ? new TypeCodec(element, nameof(ReadArrayAsync), nameof(WriteSequenceAsync)) : null;
        }
        return ItemOf(type) is Type item ? new TypeCodec(item, IsList(type) ? nameof(ReadListAsync) : null, nameof(WriteSequenceAsync)) : null;
    });

    /// <summary>
    /// The codec that writes a value which an action declares as <paramref name="declared"/>. As System.Text.Json's
    /// formatter, that of the value's own type, to write a derived type whole; but a declared type whose code is written by
    /// hand comes first: that is how a base type writes its derived types, with what tells them apart.
    /// </summary>
    public static TypeCodec? ForWriting(Type declared, object value)
    {
        TypeCodec? codec = For(declared);
        if (codec is { IsHandWritten: true } || value.GetType() == declared || (codec is null && HasContract(declared)))
        {
            return codec;
        }
        return For(value.GetType()) ?? (codec is not null && HasContract(value.GetType()) ? null : codec);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = ModelTypes)]
    private static bool HasCode(Type type)
        => type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ISimdJsonSerializable<>) && i.GetGenericArguments()[0] == type);

    /// <summary>The one type with code that <paramref name="type"/> is a sequence of.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = ModelTypes)]
    private static Type? ItemOf(Type type)
    {
        if (HasContract(type))
        {
            return null;
        }
        Type[] items = type.GetInterfaces().Append(type)
            .Where(i => i.IsGenericType && (i.GetGenericTypeDefinition() == typeof(IEnumerable<>) || i.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>)))
            .Select(i => i.GetGenericArguments()[0])
            .Distinct()
            .ToArray();
        return items.Length == 1 && HasCode(items[0]) ? items[0] : null;
    }

    /// <summary>Whether an attribute tells System.Text.Json how to write the type: it does, then.</summary>
    private static bool HasContract(Type type)
        => type.IsDefined(typeof(JsonConverterAttribute), inherit: false)
        || type.IsDefined(typeof(JsonPolymorphicAttribute), inherit: false)
        || type.IsDefined(typeof(JsonDerivedTypeAttribute), inherit: false);

    /// <summary>Whether a <see cref="List{T}"/> fits <paramref name="type"/>, a sequence.</summary>
    private static bool IsList(Type type)
    {
        Type? definition = type.IsGenericType ? type.GetGenericTypeDefinition() : null;
        return definition == typeof(List<>) || definition == typeof(IList<>) || definition == typeof(IReadOnlyList<>)
            || definition == typeof(ICollection<>) || definition == typeof(IReadOnlyCollection<>) || definition == typeof(IEnumerable<>);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2060", Justification = ModelTypes)]
    private static MethodInfo Method(string name, Type model)
        => typeof(TypeCodec).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(model);

    private static async ValueTask<(object?, SimdJsonException?)> ReadValueAsync<T>(HttpRequest request, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
        => await RequestBodies.TryReadAsync<T>(request, RequestBodies.ReadValue, cancellationToken).ConfigureAwait(false);

    private static async ValueTask<(object?, SimdJsonException?)> ReadArrayAsync<T>(HttpRequest request, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
        => await RequestBodies.TryReadAsync(request,
            static (SimdJsonParser parser, ReadOnlySpan<byte> utf8Json, out T?[]? value, out SimdJsonException? exception) => parser.TryDeserializeArray(utf8Json, out value, out exception),
            cancellationToken).ConfigureAwait(false);

    private static async ValueTask<(object?, SimdJsonException?)> ReadListAsync<T>(HttpRequest request, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
        => await RequestBodies.TryReadAsync(request,
            static (SimdJsonParser parser, ReadOnlySpan<byte> utf8Json, out List<T?>? value, out SimdJsonException? exception) => parser.TryDeserializeList(utf8Json, out value, out exception),
            cancellationToken).ConfigureAwait(false);

    private static Task WriteValueAsync<T>(HttpResponse response, object? value, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
        => ResponseBodies.WriteAsync(response, (T?)value, cancellationToken);

    private static Task WriteSequenceAsync<T>(HttpResponse response, object? value, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
        => value is IAsyncEnumerable<T?> values
            ? ResponseBodies.WriteArrayAsync(response, values, cancellationToken)
            : ResponseBodies.WriteArrayAsync(response, (IEnumerable<T?>)value!, cancellationToken);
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

    protected override bool CanReadType(Type type) => TypeCodec.For(type)?.Read is not null;

    // A charset that .NET does not know is left to System.Text.Json's formatter, which answers 415.
    public override bool CanRead(InputFormatterContext context)
        => base.CanRead(context) && RequestBodies.TryGetEncoding(context.HttpContext.Request.ContentType, out _);

    public override async Task<InputFormatterResult> ReadRequestBodyAsync(InputFormatterContext context)
    {
        TypeCodec codec = TypeCodec.For(context.ModelType)!;
        HttpContext http = context.HttpContext;
        (object? value, SimdJsonException? exception) = await codec.Read!(http.Request, http.RequestAborted).ConfigureAwait(false);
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

    // null is not a matter of JSON: MVC answers 204 for it, unless the application has removed the formatter that does.
    public override bool CanWriteResult(OutputFormatterCanWriteContext context)
        => context.Object is not null && CodecOf(context) is not null && base.CanWriteResult(context);

    public override Task WriteResponseBodyAsync(OutputFormatterWriteContext context)
    {
        HttpContext http = context.HttpContext;
        return CodecOf(context)!.Write(http.Response, context.Object, http.RequestAborted);
    }

    private static TypeCodec? CodecOf(OutputFormatterCanWriteContext context)
        => TypeCodec.ForWriting(context.ObjectType ?? context.Object!.GetType(), context.Object!);
}

internal static class Messages
{
    public const string Mvc = "MVC hands models over as Type objects: SimdJson makes its generic methods for them at run time. Use minimal APIs with SimdJsonBody<T> and SimdJsonResults under Native AOT.";
}
