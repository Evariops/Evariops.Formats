using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Evariops.Formats.SimdJson.SourceGeneration.Tests;

/// <summary>
/// Declarations of ordinary C# at the edges of what the generator handles (keyword names, generic base classes, special
/// default values, names like those of the generated code...): each compiles without error or warning, or gets one
/// diagnostic of the generator and nothing more.
/// </summary>
public class EdgeCaseTests
{
    private const string Usings = "using System; using System.Collections.Generic; using System.Text.Json.Serialization; using Evariops.Formats.SimdJson;\n";

    public static TheoryData<string, string> Compiling => new()
    {
        { "nan-default", "[SimdJsonSerializable] public partial class H { public H(double x = double.NaN) { X = x; } public double X { get; } }" },
        { "inf-default-float", "[SimdJsonSerializable] public partial class H { public H(float x = float.PositiveInfinity) { X = x; } public float X { get; } }" },
        { "keyword-namespace", "namespace Acme.@event.Models { [SimdJsonSerializable] public partial class H { public int X { get; set; } } }" },
        { "keyword-type", "[SimdJsonSerializable] public partial class @class { public int X { get; set; } }" },
        { "keyword-nested-in", "public partial class @event { [SimdJsonSerializable] public partial class H { public int X { get; set; } } }" },
        { "keyword-type-next-to-a-normal-type", "[SimdJsonSerializable] public partial class @class { public int X { get; set; } } [SimdJsonSerializable] public partial class Normal { public int Y { get; set; } }" },
        { "generic-base-init", "public class Base<T> { public T? V { get; init; } } [SimdJsonSerializable] public partial class H : Base<int> { }" },
        { "generic-base-set", "public class Base<T> { public T? V { get; set; } } [SimdJsonSerializable] public partial class H : Base<string> { }" },
        { "generic-base-constraints", "public class Base<T> where T : struct, IComparable<T>, IEquatable<T> { public T V { get; init; } } public class Outer<A> where A : class { public class Mid<B> { public A? P { get; init; } public B? Q { get; init; } } } [SimdJsonSerializable] public partial class H : Base<int> { } [SimdJsonSerializable] public partial class H2 : Outer<string>.Mid<int> { }" },
        { "generic-members", "[SimdJsonSerializable] public partial class Page<T> where T : ISimdJsonSerializable<T> { public List<T>? Items { get; set; } public T? First { get; set; } public T[]? Array { get; set; } public Dictionary<string, T>? ByName { get; set; } public Page<T>? Previous { get; set; } public string? Next { get; set; } }" },
        { "generic-init-required", "[SimdJsonSerializable] public partial class Box<T> where T : ISimdJsonSerializable<T> { public required T Value { get; init; } public int Count { get; init; } }" },
        { "generic-record-ctor", "[SimdJsonSerializable] public partial record Envelope<T>(string Kind, T Payload) where T : ISimdJsonSerializable<T>;" },
        { "generic-struct-two-params", "[SimdJsonSerializable] public partial struct Pair<TKey, TValue> where TKey : class, ISimdJsonSerializable<TKey> where TValue : struct, ISimdJsonSerializable<TValue> { public TKey? Key { get; set; } public TValue? Value { get; set; } [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public TKey? Other { get; set; } }" },
        { "generic-closed-member", "[SimdJsonSerializable] public partial class Page<T> where T : ISimdJsonSerializable<T> { public List<T>? Items { get; set; } } [SimdJsonSerializable] public partial class Item { public int X { get; set; } } [SimdJsonSerializable] public partial class H { public Page<Item>? P { get; set; } public Page<Page<Item>>? Q { get; set; } }" },
        { "generic-same-name-as-non-generic", "[SimdJsonSerializable] public partial class Page { public int X { get; set; } } [SimdJsonSerializable] public partial class Page<T> where T : ISimdJsonSerializable<T> { public T? Item { get; set; } }" },
        { "generic-param-keyword-name", "[SimdJsonSerializable] public partial class H<@event> where @event : ISimdJsonSerializable<@event> { public @event? V { get; set; } }" },
        { "generic-base-of-generic", "public class Base<U> { public U? V { get; init; } } [SimdJsonSerializable] public partial class H<T> : Base<int> where T : ISimdJsonSerializable<T> { public T? W { get; set; } }" },
        { "interface-named-on-the-type", "[SimdJsonSerializable] public partial class H : ISimdJsonSerializable<H> { public int X { get; set; } } [SimdJsonSerializable] public partial class Page<T> : ISimdJsonSerializable<Page<T>> where T : ISimdJsonSerializable<T> { public List<T>? Items { get; set; } }" },
        { "enum-dup-values-string", "[JsonConverter(typeof(JsonStringEnumConverter))] public enum E { A = 1, B = 1, C = 2 } [SimdJsonSerializable] public partial class H { public E X { get; set; } }" },
        { "enum-dup-jsonnames", "[JsonConverter(typeof(JsonStringEnumConverter))] public enum E { [JsonStringEnumMemberName(\"x\")] A, [JsonStringEnumMemberName(\"x\")] B } [SimdJsonSerializable] public partial class H { public E X { get; set; } }" },
        { "enum-long-min", "[JsonConverter(typeof(JsonStringEnumConverter))] public enum E : long { Min = long.MinValue, Max = long.MaxValue } [SimdJsonSerializable] public partial class H { public E X { get; set; } }" },
        { "enum-ulong", "[JsonConverter(typeof(JsonStringEnumConverter))] public enum E : ulong { Max = ulong.MaxValue } [SimdJsonSerializable] public partial class H { public E X { get; set; } public E? Y { get; set; } }" },
        { "string-enum-on-nullable", "public enum E { A, B } [SimdJsonSerializable] public partial class H { [JsonConverter(typeof(JsonStringEnumConverter))] public E? X { get; set; } }" },
        { "member-names-like-locals", "[SimdJsonSerializable] public partial class H { public int value { get; set; } public int reader { get; set; } public int writer { get; set; } public int result { get; set; } public int name { get; set; } public int v { get; set; } public int present0 { get; set; } public int comma { get; set; } }" },
        { "member-named-like-ctor-locals", "[SimdJsonSerializable] public partial class H { public H(int m0, int result) { this.m0 = m0; this.result = result; } public int m0 { get; } public int result { get; } public int value { get; set; } }" },
        { "nested-type-named-System", "[SimdJsonSerializable] public partial class H { public class System { } public class SimdJson { } public class Evariops { } public int X { get; set; } public string? S { get; set; } public List<int>? L { get; set; } }" },
        { "ctor-param-ignored-member", "[SimdJsonSerializable] public partial class H { public H(int x) { X = x; } [JsonIgnore] public int X { get; } public int Y { get; set; } }" },
        { "ctor-in-param", "[SimdJsonSerializable] public partial class H { public H(in int x) { X = x; } public int X { get; } }" },
        { "ctor-private-marked", "[SimdJsonSerializable] public partial class H { [JsonConstructor] private H(int x) { X = x; } public int X { get; } }" },
        { "ctor-case-ambiguous", "[SimdJsonSerializable] public partial class H { public H(int id) { Id = id; } public int Id { get; } [JsonPropertyName(\"other\")] public int ID { get; set; } }" },
        { "struct-required-explicit-ctor", "[SimdJsonSerializable] public partial struct H { public H() { } public required int X { get; set; } }" },
        { "weird-json-names", "[SimdJsonSerializable] public partial class H { [JsonPropertyName(\"a\\\"b\\\\c\\n\")] public int A { get; set; } [JsonPropertyName(\"\")] public int B { get; set; } [JsonPropertyName(\"日本語のとても長いプロパティ名\")] public int C { get; set; } [JsonPropertyName(\"\\u0001\")] public int D { get; set; } }" },
        { "lone-surrogate-name", "[SimdJsonSerializable] public partial class H { [JsonPropertyName(\"\\uD800\")] public int A { get; set; } }" },
        { "same-prefix-names", "[SimdJsonSerializable] public partial class H { public int PrefixPrefix_A { get; set; } public int PrefixPrefix_B { get; set; } public int PrefixPrefixPrefixPrefix_A { get; set; } public int PrefixPrefixPrefixPrefix_B { get; set; } }" },
        { "obsolete-warning-member", "[SimdJsonSerializable] public partial class H { [Obsolete(\"no\")] public int X { get; set; } public int Y { get; set; } }" },
        { "obsolete-diagnostic-id", "public class Old { } [SimdJsonSerializable] public partial class H { [Obsolete(\"x\", DiagnosticId = \"OLD001\")] public int X { get; set; } }" },
        { "experimental-member-type", "[System.Diagnostics.CodeAnalysis.Experimental(\"EXP001\")] [SimdJsonSerializable] public partial class E { public int X { get; set; } }\n#pragma warning disable EXP001\n[SimdJsonSerializable] public partial class H { public E? V { get; set; } }" },
        { "new-hides-different-type", "public class Base { public int X { get; set; } } [SimdJsonSerializable] public partial class H : Base { public new string? X { get; set; } }" },
        { "readonly-struct-init", "[SimdJsonSerializable] public readonly partial struct H { public int X { get; init; } public string? S { get; init; } }" },
        { "positional-attr", "[SimdJsonSerializable] public partial record H([property: JsonPropertyName(\"x\")] int X, [property: JsonIgnore] int Y = 5);" },
        { "record-inherit", "[SimdJsonSerializable] public partial record Base(int A); [SimdJsonSerializable] public partial record H(int A, int B) : Base(A);" },
        { "global-ns-struct-nullable", "[SimdJsonSerializable] public partial struct P { public int X { get; set; } } [SimdJsonSerializable] public partial class H { public P? A { get; set; } public P[]? B { get; set; } public Dictionary<string, P?>? C { get; set; } }" },
        { "keyword-members", "[SimdJsonSerializable] public partial class H { public int @event { get; set; } public int @class { get; init; } [JsonInclude] public int @int; }" },
        { "init-required-combo", "[SimdJsonSerializable] public partial class H { public required string Name { get; init; } public int Age { get; init; } = 5; }" },
        { "private-nested-member-type", "public partial class Outer { [SimdJsonSerializable] private partial class P { public int X { get; set; } } [SimdJsonSerializable] private partial class H { public P? V { get; set; } } }" },
        { "type-named-like-helper", "[SimdJsonSerializable] public partial class H { public int TryReadJson { get; set; } }" },
        { "method-named-WriteJson", "[SimdJsonSerializable] public partial class H { public int X { get; set; } public void WriteJson() { } }" },
        { "static-abstract-interface-member", "public interface IFoo { int X { get; set; } } [SimdJsonSerializable] public partial class H : IFoo { int IFoo.X { get; set; } public int Y { get; set; } }" },
        { "decimal-default", "[SimdJsonSerializable] public partial class H { public H(decimal m = 1.50m, char c = '\\'', string s = \"a\\\"b\", long l = long.MinValue, ulong u = ulong.MaxValue, DayOfWeek d = DayOfWeek.Friday, int? n = 5, float f = 1e-10f) { M = m; C = c; S = s; L = l; U = u; D = d; N = n; F = f; } public decimal M { get; } public char C { get; } public string S { get; } public long L { get; } public ulong U { get; } public DayOfWeek D { get; } public int? N { get; } public float F { get; } }" },
        { "write-only-prop", "[SimdJsonSerializable] public partial class H { private int _x; public int X { set => _x = value; } }" },
        { "ref-return-prop", "[SimdJsonSerializable] public partial class H { private int _x; public ref int X => ref _x; }" },
        { "getter-only-collection", "[SimdJsonSerializable] public partial class H { public List<int> X { get; } = new(); }" },
        { "two-marked-inherit", "[SimdJsonSerializable] public partial class Base { public int A { get; set; } } [SimdJsonSerializable] public partial class H : Base { public int B { get; set; } }" },
        { "required-field", "[SimdJsonSerializable] public partial class H { [JsonInclude] public required int X; }" },
        { "sets-required", "[SimdJsonSerializable] public partial class H { [System.Diagnostics.CodeAnalysis.SetsRequiredMembers] public H() { X = 1; } public required int X { get; set; } }" },
        { "unmapped-disallow-inherited", "[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public class Base { } [SimdJsonSerializable] public partial class H : Base { public int X { get; set; } }" },
        { "json-ignore-never", "[SimdJsonSerializable] public partial class H { [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public int X { get; set; } [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)] public int Y { get; set; } [JsonIgnore(Condition = JsonIgnoreCondition.WhenReading)] public int Z { get; set; } }" },
        { "case-only-difference", "[SimdJsonSerializable] public partial class Foo { public int X { get; set; } } [SimdJsonSerializable] public partial class foo { public int Y { get; set; } }" },
        { "names-past-16-bytes", "[SimdJsonSerializable] public partial class H { public int AVeryLongPropertyNameBeyondSixteenBytes { get; set; } [JsonPropertyName(\"日本語のとても長いプロパティ名\")] public int B { get; set; } }" },
    };

    [Theory]
    [MemberData(nameof(Compiling))]
    public void Edge_cases_compile_without_errors_or_warnings(string name, string code)
    {
        var (diagnostics, sources, output) = GeneratorHarness.Run(Usings + code);
        Assert.True(diagnostics.IsEmpty, name + ": " + string.Join(" | ", diagnostics));
        Assert.Equal(code.Split("[SimdJsonSerializable]").Length - 1, sources.Length);
        Diagnostic[] problems = GeneratorHarness.Problems(output);
        Assert.True(problems.Length == 0, name + ": " + string.Join(" | ", problems.Select(p => p.ToString())));
        Assert.All(sources, s => Assert.DoesNotContain("@", s.HintName, StringComparison.Ordinal));
    }

    [Fact]
    public void File_names_come_from_metadata_names()
    {
        var (_, sources, _) = GeneratorHarness.Run(Usings + """
            namespace Acme.@event.Models { [SimdJsonSerializable] public partial class @class { public int X { get; set; } } }
            public partial class Outer { [SimdJsonSerializable] public partial class Inner { } }
            [SimdJsonSerializable] public partial class Foo { } [SimdJsonSerializable] public partial class foo { }
            """);
        string[] names = [.. sources.Select(s => s.HintName).Order(StringComparer.Ordinal)];
        Assert.Equal(4, names.Length);
        Assert.Equal("Acme.event.Models.class.SimdJson.g.cs", names[0]);
        Assert.Matches(@"^Foo\.[0-9a-f]{8}\.SimdJson\.g\.cs$", names[1]); // names that differ only by case get a suffix
        Assert.Equal("Outer+Inner.SimdJson.g.cs", names[2]);
        Assert.Matches(@"^foo\.[0-9a-f]{8}\.SimdJson\.g\.cs$", names[3]);
    }

    [Fact]
    public void Long_names_compile_in_CSharp_11_and_CSharp_10_is_reported()
    {
        const string code = Usings + "[SimdJsonSerializable] public partial class H { public int AVeryLongPropertyNameBeyondSixteenBytes { get; set; } }";
        var (diagnostics, sources, output) = GeneratorHarness.Run(CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp11), code);
        Assert.Empty(diagnostics);
        Assert.Single(sources);
        Assert.Empty(GeneratorHarness.Problems(output));

        (diagnostics, sources, output) = GeneratorHarness.Run(CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp10), code);
        Assert.Equal("SIMDJSON006", Assert.Single(diagnostics).Id);
        Assert.Empty(sources);
        Assert.Empty(GeneratorHarness.Problems(output));
    }

    [Fact]
    public void An_error_on_a_member_type_causes_no_error_in_the_types_that_use_it()
    {
        // The member type gets a part that throws: the type that holds it compiles, and the build fails on the one error.
        var (diagnostics, _, output) = GeneratorHarness.Run(Usings + """
            public class Conv : JsonConverter<M> { public override M Read(ref System.Text.Json.Utf8JsonReader r, Type t, System.Text.Json.JsonSerializerOptions o) => new(); public override void Write(System.Text.Json.Utf8JsonWriter w, M v, System.Text.Json.JsonSerializerOptions o) { } }
            [JsonConverter(typeof(Conv))] [SimdJsonSerializable] public partial class M { public int X { get; set; } }
            [SimdJsonSerializable] public partial class H { public M? V { get; set; } public List<M>? L { get; set; } }
            public static class Use { public static H? Read(SimdJsonParser p) => p.Deserialize<H>("{}"u8); public static M? ReadM(SimdJsonParser p) => p.Deserialize<M>("{}"u8); }
            """);
        Assert.Equal("SIMDJSON003", Assert.Single(diagnostics).Id);
        Assert.Empty(GeneratorHarness.Problems(output));

        // A member type that can get no part at all (not partial) is reported on the member, not by the compiler.
        (diagnostics, _, output) = GeneratorHarness.Run(Usings + """
            [SimdJsonSerializable] public class M { public int X { get; set; } }
            [SimdJsonSerializable] public partial class H { public M? V { get; set; } }
            """);
        Assert.Equal(["SIMDJSON001", "SIMDJSON002"], diagnostics.Select(d => d.Id).Order(StringComparer.Ordinal));
        Assert.Empty(GeneratorHarness.Problems(output));
    }

    [Fact]
    public void A_line_added_above_the_types_generates_nothing_again()
    {
        // The models hold no source location: moving a type leaves its model equal, and its output cached.
        string models = Usings + """
            namespace Demo;
            [SimdJsonSerializable] public partial class A { public int X { get; set; } public string? S { get; set; } }
            [SimdJsonSerializable] public partial record B(int Y, A? Next);
            """;
        CSharpCompilation compilation = GeneratorHarness.Compile(models);
        GeneratorDriver driver = GeneratorHarness.CreateDriver(trackSteps: true);
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);

        SyntaxTree tree = compilation.SyntaxTrees.Single();
        CSharpCompilation edited = compilation.ReplaceSyntaxTree(tree,
            CSharpSyntaxTree.ParseText("// A comment line above everything.\n" + models, (CSharpParseOptions)tree.Options, tree.FilePath, cancellationToken: TestContext.Current.CancellationToken));
        driver = driver.RunGenerators(edited, TestContext.Current.CancellationToken);
        GeneratorRunResult result = driver.GetRunResult().Results[0];

        var models2 = result.TrackedSteps[SimdJsonGenerator.TypesStep].SelectMany(s => s.Outputs).Select(o => o.Reason).ToArray();
        Assert.Equal(2, models2.Length);
        Assert.All(models2, r => Assert.True(r is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged, r.ToString()));
        var outputs = result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).Select(o => o.Reason).ToArray();
        Assert.NotEmpty(outputs);
        Assert.All(outputs, r => Assert.True(r is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged, r.ToString()));
    }
}
