using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.CodeAnalysis;

namespace Evariops.Formats.SimdJson.SourceGeneration.Tests;

/// <summary>What the generator makes of a declaration, compared with System.Text.Json.</summary>
internal enum Outcome
{
    /// <summary>The declaration does not compile, whatever the generator does: nothing to compare.</summary>
    NotCSharp,

    /// <summary>The generator reports an error.</summary>
    Refused,

    /// <summary>The generated code reads and writes what System.Text.Json does.</summary>
    Same,
}

/// <summary>
/// Compiles a type named <c>H</c> with the generator, loads it, then writes it and reads documents into it with the
/// generated code and with System.Text.Json's reflection, which must agree. The promise tested: the generator does what
/// System.Text.Json does, or reports an error.
/// </summary>
internal static class Parity
{
    private const string Usings = "using System; using System.Collections.Generic; using System.Text.Json; using System.Text.Json.Serialization; using Evariops.Formats.SimdJson;\n";

    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="code">
    /// The declarations: <c>H</c>, and <c>public static class Case { public static H Value => ...; }</c> when H has no public
    /// parameterless constructor.
    /// </param>
    /// <param name="documents">What to read, besides the document that H writes.</param>
    public static Outcome Check(string code, params string[] documents)
    {
        var (diagnostics, _, output) = GeneratorHarness.Run(Usings + code);
        ImmutableArray<Diagnostic> errors = [.. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
        if (diagnostics.Length > 0)
        {
            return errors.IsEmpty ? Outcome.Refused : Outcome.NotCSharp;
        }
        if (!errors.IsEmpty)
        {
            Assert.True(errors.All(e => !e.Location.SourceTree!.FilePath.EndsWith(".g.cs", StringComparison.Ordinal)), code + "\n" + string.Join("\n", errors));
            return Outcome.NotCSharp;
        }

        using var stream = new MemoryStream();
        Assert.True(output.Emit(stream).Success);
        stream.Position = 0;
        var context = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            Assembly assembly = context.LoadFromStream(stream);
            typeof(Parity).GetMethod(nameof(Compare), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(assembly.GetType("H", throwOnError: true)!)
                .Invoke(null, BindingFlags.DoNotWrapExceptions, null, [code, documents], null);
        }
        finally
        {
            context.Unload();
        }
        return Outcome.Same;
    }

    private static void Compare<T>(string code, string[] documents)
        where T : ISimdJsonSerializable<T>
    {
        PropertyInfo? sample = typeof(T).Assembly.GetType("Case")?.GetProperty("Value");
        T value = sample is null ? Activator.CreateInstance<T>() : (T)sample.GetValue(null)!;
        string written;
        try
        {
            written = JsonSerializer.Serialize(value, Options);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            Assert.Fail($"System.Text.Json refuses this declaration, the generator does not: {e.Message}\n{code}");
            return;
        }
        Assert.True(written == SimdJsonSerializer.SerializeToString(value), $"{written}\n{SimdJsonSerializer.SerializeToString(value)}\n{code}");

        foreach (string document in documents.Append(written))
        {
            string theirs, ours;
            try
            {
                theirs = Dump(JsonSerializer.Deserialize<T>(document, Options));
            }
            catch (JsonException)
            {
                theirs = "refused";
            }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
            {
                theirs = "System.Text.Json refuses the declaration: " + e.Message;
            }
            SimdJsonError error = SimdJsonSerializer.TryDeserialize(Encoding.UTF8.GetBytes(document), out T? read);
            ours = error == SimdJsonError.None ? Dump(read) : "refused";
            Assert.True(theirs == ours, $"{document}\nSystem.Text.Json: {theirs}\nSimdJson: {ours} ({error})\n{code}");
        }
    }

    /// <summary>Every field of an object, private ones and those of its base types included.</summary>
    private static string Dump(object? value)
    {
        switch (value)
        {
            case null:
                return "null";
            case string or IFormattable or bool:
                return value.ToString()!;
            case IEnumerable items:
                return "[" + string.Join(",", items.Cast<object?>().Select(Dump)) + "]";
        }
        var text = new StringBuilder("{");
        for (Type? type = value.GetType(); type is not null && type != typeof(object) && type != typeof(ValueType); type = type.BaseType)
        {
            foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                text.Append(type.Name).Append('.').Append(field.Name).Append('=').Append(Dump(field.GetValue(value))).Append(' ');
            }
        }
        return text.Append('}').ToString();
    }
}
