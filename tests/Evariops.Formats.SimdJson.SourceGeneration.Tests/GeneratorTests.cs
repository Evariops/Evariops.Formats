using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Evariops.Formats.SimdJson.SourceGeneration.Tests;

public class GeneratorTests
{
    private const string Models = """
        using System;
        using System.Collections.Generic;
        using System.Text.Json.Serialization;
        using Evariops.Formats.SimdJson;

        [assembly: SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]

        namespace Demo;

        public enum Color { Red, Green }

        [JsonConverter(typeof(JsonStringEnumConverter<Mood>))]
        public enum Mood : short { Happy = -1, Sad = 3 }

        [SimdJsonSerializable]
        public sealed partial class Everything
        {
            public bool B { get; set; }
            public byte U8 { get; set; }
            public sbyte I8 { get; set; }
            public short I16 { get; set; }
            public ushort U16 { get; set; }
            public int I32 { get; set; }
            public uint U32 { get; set; }
            public long I64 { get; set; }
            public ulong U64 { get; set; }
            public float F { get; set; }
            public double D { get; set; }
            public decimal M { get; set; }
            public char C { get; set; }
            public string? S { get; set; }
            public DateTime Dt { get; set; }
            public DateTimeOffset Dto { get; set; }
            public DateOnly Date { get; set; }
            public TimeOnly Time { get; set; }
            public TimeSpan Span { get; set; }
            public Guid G { get; set; }
            public Uri? Link { get; set; }
            public byte[]? Bytes { get; set; }
            public Color Color { get; set; }
            public Mood Mood { get; set; }
            public int? N { get; set; }
            public Mood? NullableMood { get; set; }
            public int[]? A { get; set; }
            public int[][]? Jagged { get; set; }
            public byte[][]? Blobs { get; set; }
            public List<string>? L { get; set; }
            public IReadOnlyList<Point>? Points { get; set; }
            public Dictionary<string, List<int?>>? Map { get; set; }
            public Point P { get; set; }
            public Point? NullablePoint { get; set; }
            public Everything? Self { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Optional { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Zero { get; set; }
            [JsonPropertyName("renamed")] public int Renamed { get; set; }
            [JsonInclude] public int Field;
            public required int Required { get; set; }
            public string Init { get; init; } = "x";
            [SimdJsonRepeated] public string? Kind { get; set; }
            [SimdJsonRepeated, SimdJsonSkippable] public Dictionary<string, List<string>>? Labels { get; init; }
            [SimdJsonSkippable, JsonInclude] public int[]? Skipped;
        }

        [SimdJsonSerializable]
        public partial struct Point { public double X { get; set; } public double Y { get; set; } }

        [SimdJsonSerializable]
        public sealed partial record Person(string Name, int Age) { public string? Email { get; init; } }

        [SimdJsonSerializable]
        public readonly partial record struct Pair(int Left, int Right);

        public partial class Outer
        {
            [SimdJsonSerializable]
            internal partial struct Inner { public int @class { get; set; } }
        }
        """;

    [Fact]
    public void Generated_code_compiles_without_errors_or_warnings()
    {
        var (diagnostics, sources, output) = GeneratorHarness.Run(Models);
        Assert.Empty(diagnostics);
        Assert.Equal(5, sources.Length);
        Assert.Empty(GeneratorHarness.Problems(output));
    }

    [Fact]
    public void Generated_code_is_verifiable_code()
    {
        var (_, sources, _) = GeneratorHarness.Run(Models);
        foreach (GeneratedSourceResult source in sources)
        {
            string text = source.SourceText.ToString();
            foreach (string banned in new[] { "unsafe", "Unsafe.", "MemoryMarshal", "CollectionsMarshal", "fixed (", "stackalloc", "Marshal." })
            {
                Assert.DoesNotContain(banned, text, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// The write of a collection is a method apart for the JIT when it loops in the generated code, and only then: the others are
    /// a call to the writer, which a method of their own would make longer.
    /// </summary>
    [Theory]
    [InlineData("int[]", true)]
    [InlineData("string[]", true)]
    [InlineData("System.Collections.Generic.List<char>", true)]
    [InlineData("System.Collections.Generic.IReadOnlyList<int>", true)]
    [InlineData("System.Collections.Generic.IEnumerable<string>", true)]
    [InlineData("double[]", false)]
    [InlineData("System.Collections.Generic.List<long>", false)]
    [InlineData("double[][]", false)]
    [InlineData("byte[]", false)]
    [InlineData("int?", false)]
    [InlineData("System.Collections.Generic.Dictionary<string, int>", false)]
    public void Loops_over_the_elements_of_a_collection_are_not_inlined(string type, bool apart)
    {
        var (diagnostics, sources, output) = GeneratorHarness.Run(
            $"[Evariops.Formats.SimdJson.SimdJsonSerializable] public partial class Holder {{ public {type} Value {{ get; set; }} = default!; }}");
        Assert.Empty(diagnostics);
        Assert.Empty(GeneratorHarness.Problems(output));
        string[] lines = sources.Single(s => s.HintName.Contains("Holder", StringComparison.Ordinal)).SourceText.ToString().Split('\n');
        int write = Array.FindIndex(lines, l => l.Contains("static void SimdJsonWrite0(", StringComparison.Ordinal));
        Assert.True(write > 0);
        Assert.Equal(apart, lines[write - 1].Contains("MethodImplOptions.NoInlining", StringComparison.Ordinal));
    }

    [Fact]
    public void Generated_members_are_hidden_from_completion()
    {
        var (_, sources, _) = GeneratorHarness.Run(Models);
        string text = sources.Single(s => s.HintName.Contains("Everything", StringComparison.Ordinal)).SourceText.ToString();
        Assert.Equal(2, text.Split("EditorBrowsableState.Never").Length - 1);
        Assert.Contains("\\\"renamed\\\":\"u8", text, StringComparison.Ordinal);
        Assert.Contains("\\\"nullableMood\\\":\"u8", text, StringComparison.Ordinal); // the assembly's camelCase
    }

    [Theory]
    [InlineData("[SimdJsonSerializable] public class NotPartial { }", "SIMDJSON001")]
    [InlineData("public class Outer { [SimdJsonSerializable] public partial class Inner { } }", "SIMDJSON001")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { public object? Value { get; set; } }", "SIMDJSON002")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { public int[,]? Grid { get; set; } }", "SIMDJSON002")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { public Dictionary<int, int>? Map { get; set; } }", "SIMDJSON002")]
    [InlineData("public class Plain { } [SimdJsonSerializable] public partial class Holder { public Plain? P { get; set; } }", "SIMDJSON002")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int Value { get; set; } }", "SIMDJSON002")]
    [InlineData("[Flags, JsonConverter(typeof(JsonStringEnumConverter))] public enum F { A = 1, B = 2 } [SimdJsonSerializable] public partial class Holder { public F Value { get; set; } }", "SIMDJSON002")]
    [InlineData("public class Base { [JsonInclude] private int Secret { get; set; } } [SimdJsonSerializable] public partial class Holder : Base { }", "SIMDJSON002")]
    [InlineData("public class Camel : JsonStringEnumConverter<E> { public Camel() : base(System.Text.Json.JsonNamingPolicy.CamelCase) { } } [JsonConverter(typeof(Camel))] public enum E { AlphaOne } [SimdJsonSerializable] public partial class Holder { public E Value { get; set; } }", "SIMDJSON002")]
    [InlineData("public class Camel : JsonStringEnumConverter<E> { public Camel() : base(System.Text.Json.JsonNamingPolicy.CamelCase) { } } [JsonConverter(typeof(Camel))] public enum E { AlphaOne } [SimdJsonSerializable] public partial class Holder { public List<E?>? Values { get; set; } }", "SIMDJSON002")]
    [InlineData("[JsonConverter(typeof(JsonStringEnumConverter))] public enum E { [JsonStringEnumMemberName(\" a\")] A } [SimdJsonSerializable] public partial class Holder { public E Value { get; set; } }", "SIMDJSON002")]
    [InlineData("public class B { [JsonInclude] protected int X { get; set; } } [SimdJsonSerializable] public partial class Holder : B { [JsonPropertyName(\"y\")] public new int X { get; set; } }", "SIMDJSON002")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { [JsonExtensionData] public Dictionary<string, object>? Extra { get; set; } }", "SIMDJSON003")]
    [InlineData("[SimdJsonSerializable] [JsonPolymorphic] public partial class Holder { }", "SIMDJSON003")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { [JsonConverter(typeof(JsonStringEnumConverter))] public int Value { get; set; } }", "SIMDJSON003")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { public Holder(int a) { } public Holder(string b) { } }", "SIMDJSON004")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { public Holder(int missing) { } public int Value { get; set; } }", "SIMDJSON004")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { private Holder() { } }", "SIMDJSON004")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { public int A { get; set; } [JsonPropertyName(\"A\")] public int B { get; set; } }", "SIMDJSON005")]
    [InlineData("public partial class Outer<T> { [SimdJsonSerializable] public partial class Holder { } }", "SIMDJSON006")]
    [InlineData("[SimdJsonSerializable] public partial class Holder<T> { public T? Value { get; set; } }", "SIMDJSON002")]
    [InlineData("[SimdJsonSerializable] public partial class Holder<T> where T : class { public List<T>? Values { get; set; } }", "SIMDJSON002")]
    [InlineData("[SimdJsonSerializable] public abstract partial class Holder { }", "SIMDJSON006")]
    [InlineData("[SimdJsonSerializable] public static partial class Holder { }", "SIMDJSON006")]
    [InlineData("[SimdJsonSerializable] public ref partial struct Holder { }", "SIMDJSON006")]
    [InlineData("[SimdJsonSerializable] file partial class Holder { public int Value { get; set; } }", "SIMDJSON006")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { public void SimdJsonCreate() { } public int Value { get; set; } }", "SIMDJSON006")]
    [InlineData("public enum E { A } [SimdJsonSerializable] public partial class Holder { [JsonConverter(typeof(JsonStringEnumConverter))] public List<E>? Values { get; set; } }", "SIMDJSON003")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { [Obsolete(\"gone\", true)] public int Value { get; set; } }", "SIMDJSON002")]
    [InlineData("[Obsolete(\"gone\", true)] public class Old { } [SimdJsonSerializable] public partial class Holder { [Obsolete(\"uses Old\")] public Old? Value { get; set; } }", "SIMDJSON002")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { [SimdJsonRepeated] public int Value { get; set; } }", "SIMDJSON003")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { [SimdJsonRepeated] public Uri? Value { get; set; } }", "SIMDJSON003")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { [SimdJsonRepeated] public List<int[]>? Values { get; set; } }", "SIMDJSON003")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { [SimdJsonRepeated] public Holder? Value { get; set; } }", "SIMDJSON003")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { [SimdJsonSkippable] public required int Value { get; set; } }", "SIMDJSON003")]
    [InlineData("[SimdJsonSerializable] public partial class Holder { [SimdJsonSkippable, JsonRequired] public int Value { get; set; } }", "SIMDJSON003")]
    public void Reports_what_it_cannot_generate(string code, string id)
    {
        string source = "using System; using System.Collections.Generic; using System.Text.Json.Serialization; using Evariops.Formats.SimdJson;\n" + code;
        var (diagnostics, sources, output) = GeneratorHarness.Run(source);
        Assert.True(diagnostics.Length == 1, string.Join(" | ", diagnostics.Select(d => d.ToString())));
        Diagnostic diagnostic = diagnostics[0];
        Assert.Equal(id, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        // A location without its syntax tree (the models keep none, for caching), in the right file.
        Assert.Equal("Source0.cs", diagnostic.Location.GetLineSpan().Path);
        Assert.Equal(1, diagnostic.Location.GetLineSpan().StartLinePosition.Line);
        // The build fails on that error alone: where the declaration allows a part, the generated part throws, and the
        // code around the type compiles.
        Assert.True(sources.Length <= 1);
        Assert.Empty(GeneratorHarness.Problems(output));
    }

    [Fact]
    public void The_attributes_of_the_library_change_the_members_that_have_them_only()
    {
        const string Usings = "using System.Collections.Generic; using Evariops.Formats.SimdJson;\n";
        string plain = Generate("public string? A { get; set; } public string? B { get; set; } public Dictionary<string, string>? C { get; set; } public Dictionary<string, string>? D { get; set; }");
        string marked = Generate("public string? A { get; set; } [SimdJsonRepeated] public string? B { get; set; } [SimdJsonRepeated] public Dictionary<string, string>? C { get; set; } [SimdJsonSkippable] public Dictionary<string, string>? D { get; set; }");
        Assert.DoesNotContain("Repeated", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("Skippable", plain, StringComparison.Ordinal);
        Assert.Equal(2, Count(marked, "reader.TryGetRepeatedString(")); // B, and the values of C
        Assert.Equal(2, Count(marked, "reader.TryGetString("));         // A, and the values of D
        Assert.Equal(1, Count(marked, "reader.ReadRepeatedProperty("));
        Assert.Equal(1, Count(marked, "if (reader.SkipSkippableMembers) reader.Skip();"));

        // What is written does not depend on them, down to the code that writes it.
        Assert.Equal(Writes(plain), Writes(marked));

        static string Generate(string members)
        {
            var (diagnostics, sources, output) = GeneratorHarness.Run(Usings + "[SimdJsonSerializable] public partial class Holder { " + members + " }");
            Assert.Empty(diagnostics);
            Assert.Empty(GeneratorHarness.Problems(output));
            return sources.Single().SourceText.ToString();
        }

        static int Count(string text, string part) => text.Split(part).Length - 1;

        static string[] Writes(string text) => [.. text.Split('\n').Where(l => l.Contains("writer", StringComparison.Ordinal))];
    }

    [Fact]
    public void Steps_are_cached_when_unrelated_code_changes()
    {
        CSharpCompilation compilation = GeneratorHarness.Compile(Models, "public class Unrelated { public int A; }");
        GeneratorDriver driver = GeneratorHarness.CreateDriver(trackSteps: true);
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);

        // An edit elsewhere: the models compare equal, so nothing is generated again.
        SyntaxTree unrelated = compilation.SyntaxTrees.Last();
        CSharpCompilation edited = compilation.ReplaceSyntaxTree(unrelated,
            CSharpSyntaxTree.ParseText("public class Unrelated { public int A; public int B; }", (CSharpParseOptions)unrelated.Options, unrelated.FilePath, cancellationToken: TestContext.Current.CancellationToken));
        driver = driver.RunGenerators(edited, TestContext.Current.CancellationToken);
        GeneratorRunResult result = driver.GetRunResult().Results[0];

        var reasons = result.TrackedSteps[SimdJsonGenerator.TypesStep].SelectMany(s => s.Outputs).Select(o => o.Reason).ToArray();
        Assert.NotEmpty(reasons);
        Assert.All(reasons, r => Assert.True(r is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged, r.ToString()));
        var outputs = result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).Select(o => o.Reason).ToArray();
        Assert.All(outputs, r => Assert.True(r is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged, r.ToString()));
    }

    [Fact]
    public void The_models_hold_no_symbols_or_syntax()
    {
        // Equality of the models is what caching relies on; a symbol or a syntax node in them would defeat it and keep
        // compilations alive.
        foreach (Type type in typeof(SimdJsonGenerator).Assembly.GetTypes().Where(t => t.Namespace == "Evariops.Formats.SimdJson.SourceGeneration" && t.Name.EndsWith("Model", StringComparison.Ordinal)))
        {
            foreach (var property in type.GetProperties())
            {
                Assert.False(typeof(ISymbol).IsAssignableFrom(property.PropertyType), $"{type.Name}.{property.Name}");
                Assert.False(typeof(SyntaxNode).IsAssignableFrom(property.PropertyType), $"{type.Name}.{property.Name}");
                Assert.False(typeof(Location).IsAssignableFrom(property.PropertyType), $"{type.Name}.{property.Name}");
            }
        }
    }

    public static TheoryData<string> Names =>
    [
        "", "A", "a", "ID", "Id", "UserId", "userId", "URLValue", "XMLHttpRequest", "SHA512Hash", "IOStream", "IPhone",
        "ABC", "ABc", "AbC", "Abc", "A1", "A1B", "Version2", "HTML5Parser", "already_snake", "Kebab-Case", "With Space",
        "  Padded  ", "Mixed_Case-Name", "ÉtéÉtat", "ÀBC", "ǅungla", "Ⅻ", "àb", "_Leading", "Trailing_", "X", "XX",
        "XXl", "PascalCase", "camelCase", "snake_case", "SCREAMING_SNAKE", "2Fast", "Ünïcödé",
    ];

    [Theory]
    [MemberData(nameof(Names))]
    public void Naming_policies_match_System_Text_Json(string name)
    {
        Assert.Equal(JsonNamingPolicy.CamelCase.ConvertName(name), NamingPolicies.Apply(NamingPolicies.CamelCase, name));
        Assert.Equal(JsonNamingPolicy.SnakeCaseLower.ConvertName(name), NamingPolicies.Apply(NamingPolicies.SnakeCaseLower, name));
        Assert.Equal(JsonNamingPolicy.SnakeCaseUpper.ConvertName(name), NamingPolicies.Apply(NamingPolicies.SnakeCaseUpper, name));
        Assert.Equal(JsonNamingPolicy.KebabCaseLower.ConvertName(name), NamingPolicies.Apply(NamingPolicies.KebabCaseLower, name));
        Assert.Equal(JsonNamingPolicy.KebabCaseUpper.ConvertName(name), NamingPolicies.Apply(NamingPolicies.KebabCaseUpper, name));
        Assert.Equal(name, NamingPolicies.Apply(NamingPolicies.Unspecified, name));
    }
}
