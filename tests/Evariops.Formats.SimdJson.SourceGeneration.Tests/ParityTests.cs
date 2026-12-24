using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Evariops.Formats.SimdJson.SourceGeneration.Tests;

/// <summary>The same result as System.Text.Json or an error of the generator, never a silent difference.</summary>
public class ParityTests
{
    // ------------------------------------------------------------------ every attribute, wherever it may go

    /// <summary>The types the attributes below name, and a value of each kind they may act on.</summary>
    private const string Types = """
        public enum Color { AlphaOne, Beta }
        public class Derived : H { }
        public class IntAsText : JsonConverter<int> { public override int Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => 5; public override void Write(Utf8JsonWriter w, int v, JsonSerializerOptions o) => w.WriteStringValue("text"); }
        public class ColorConverter : JsonStringEnumConverter<Color> { public ColorConverter() : base(JsonNamingPolicy.CamelCase) { } }
        """;

    private const string Members = """
         public string? FirstName { get; set; } public int Count { get; set; } public Color Color { get; set; } public Color? Maybe { get; set; }
         public List<Color>? Colors { get; set; } public string Fixed => "f"; public string Init { get; init; } [JsonInclude] public int Included;
        """;

    private static readonly string[] Documents =
    [
        "null", "{}", """{"FirstName":"z","Count":7,"Color":1,"Colors":[1,0]}""", """{"FirstName":null,"Count":"7"}""",
        """{"first_name":"z","count":7}""", """{"firstName":"z"}""", """{"Color":"Beta","Maybe":"alphaOne"}""", """{"Unknown":1}""",
        """{"Fixed":"g","Count":2}""", """{"X":1}""", """{"X":"Beta"}""", """{"X":"beta"}""", """{"X":null}""", """{"X":[1]}""", """{"renamed":1}""",
        """{"renamed":"renamed"}""", """{"X":"AlphaOne"}""", """{"X":"0"}""",
    ];

    /// <summary>Declarations of <c>H</c> with an attribute (<c>@</c>) on each kind of target.</summary>
    private static IEnumerable<string> Hosts(AttributeTargets targets)
    {
        if (targets.HasFlag(AttributeTargets.Class))
        {
            yield return Types + "[@] [SimdJsonSerializable] public partial class H {" + Members + "}";
        }
        if (targets.HasFlag(AttributeTargets.Struct))
        {
            yield return Types.Replace("public class Derived : H { }", "") + "[@] [SimdJsonSerializable] public partial struct H {" + Members + "}";
        }
        if (targets.HasFlag(AttributeTargets.Constructor))
        {
            yield return Types + "[SimdJsonSerializable] public partial class H { public H() { } [@] public H(int count) { Count = count + 1; }" + Members + "}";
        }
        foreach ((string type, string value) in new[]
        {
            ("int", "3"), ("int", "0"), ("string?", "\"s\""), ("string?", "null"), ("Color", "Color.AlphaOne"), ("Color?", "Color.Beta"), ("Color?", "null"),
            ("List<Color>?", "[Color.AlphaOne]"), ("Dictionary<string, JsonElement>?", "null"), ("Dictionary<string, int>?", "null"),
        })
        {
            if (targets.HasFlag(AttributeTargets.Property))
            {
                yield return Types + "[SimdJsonSerializable] public partial class H { [@] public " + type + " X { get; set; } = " + value + ";" + Members + "}";
            }
            if (targets.HasFlag(AttributeTargets.Field))
            {
                yield return Types + "[SimdJsonSerializable] public partial class H { [JsonInclude, @] public " + type + " X = " + value + ";" + Members + "}";
            }
        }
        // Where the attribute cannot act on what is read or written, or on nothing at all.
        foreach (string member in new[] { "private int X { get; set; } = 3;", "public int X { get; } = 3;", "public Color X { set { } }" })
        {
            if (targets.HasFlag(AttributeTargets.Property))
            {
                yield return Types + "[SimdJsonSerializable] public partial class H { [@] " + member + Members + "}";
            }
        }
        if (targets.HasFlag(AttributeTargets.Field))
        {
            yield return Types + "[SimdJsonSerializable] public partial class H { [@] public int X = 3;" + Members + "}";
        }
        foreach (string converter in new[] { "", "[JsonConverter(typeof(JsonStringEnumConverter))] " })
        {
            if (targets.HasFlag(AttributeTargets.Enum))
            {
                yield return Types.Replace("public enum Color", converter + "[@] public enum Color") + "[SimdJsonSerializable] public partial class H {" + Members + "}";
            }
            if (targets.HasFlag(AttributeTargets.Field))
            {
                yield return Types.Replace("public enum Color { AlphaOne", converter + "public enum Color { [@] AlphaOne") + "[SimdJsonSerializable] public partial class H {" + Members + "}";
            }
        }
    }

    /// <summary>The attribute as C# writes it, with every constructor and property and a few values for each.</summary>
    private static IEnumerable<string> Uses(Type attribute)
    {
        static string[] Values(Type type) => type switch
        {
            { IsEnum: true } => [.. Enum.GetValuesAsUnderlyingType(type).Cast<object>().Select(v => $"({type.Name}){v}")],
            _ when type == typeof(string) => ["\"renamed\"", "\"\"", "\" x\"", "\"a\\\"b\"", "\"\\uD800x\"", "null!"],
            _ when type == typeof(int) => ["5", "-5"],
            _ when type == typeof(bool) => ["true", "false"],
            _ when type == typeof(Type) => ["typeof(IntAsText)", "typeof(ColorConverter)", "typeof(JsonStringEnumConverter)", "typeof(JsonStringEnumConverter<Color>)", "typeof(Derived)"],
            _ => [],
        };

        string name = attribute.Name[..^"Attribute".Length];
        if (attribute == typeof(JsonSourceGenerationOptionsAttribute))
        {
            yield return name; // for the contexts of System.Text.Json's generator: no effect here, whatever its options
            yield break;
        }
        foreach (ConstructorInfo constructor in attribute.GetConstructors())
        {
            IEnumerable<string> arguments = [""];
            foreach (ParameterInfo parameter in constructor.GetParameters())
            {
                arguments = [.. arguments.SelectMany(a => Values(parameter.ParameterType).Select(v => a.Length == 0 ? v : a + ", " + v))];
            }
            foreach (string values in arguments)
            {
                yield return $"{name}({values})";
            }
            if (constructor.GetParameters().Length == 0)
            {
                foreach (PropertyInfo property in attribute.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(p => p.CanWrite))
                {
                    foreach (string value in Values(property.PropertyType))
                    {
                        yield return $"{name}({property.Name} = {value})";
                    }
                }
            }
        }
    }

    public static TheoryData<string> Attributes => [.. typeof(JsonSerializer).Assembly.GetExportedTypes()
        .Where(t => typeof(JsonAttribute).IsAssignableFrom(t) && !t.IsAbstract).Select(t => t.Name)];

    [Theory]
    [MemberData(nameof(Attributes))]
    public void An_attribute_acts_as_in_System_Text_Json_or_is_refused(string name)
    {
        // The list comes from the runtime, so that an attribute that a later .NET adds is tested the day the tests run on it.
        Type attribute = typeof(JsonSerializer).Assembly.GetType("System.Text.Json.Serialization." + name, throwOnError: true)!;
        AttributeTargets targets = attribute.GetCustomAttribute<AttributeUsageAttribute>()!.ValidOn;
        Dictionary<Outcome, int> outcomes = Uses(attribute).SelectMany(use => Hosts(targets).Select(host => host.Replace("@", use)))
            .AsParallel().Select(code => Parity.Check(code, Documents))
            .GroupBy(o => o).ToDictionary(g => g.Key, g => g.Count());
        // Something was compared, and what the README lists as supported is.
        Assert.True(outcomes.GetValueOrDefault(Outcome.Same) + outcomes.GetValueOrDefault(Outcome.Refused) > 0);
        if (name is "JsonPropertyNameAttribute" or "JsonIgnoreAttribute" or "JsonIncludeAttribute" or "JsonRequiredAttribute" or "JsonPropertyOrderAttribute"
            or "JsonConstructorAttribute" or "JsonUnmappedMemberHandlingAttribute" or "JsonConverterAttribute" or "JsonStringEnumMemberNameAttribute")
        {
            Assert.True(outcomes.GetValueOrDefault(Outcome.Same) > 0);
        }
        TestContext.Current.TestOutputHelper?.WriteLine(string.Join(", ", outcomes.Select(o => o.Key + " " + o.Value.ToString(CultureInfo.InvariantCulture))));
    }

    [Theory]
    [InlineData("public class MineAttribute : JsonConverterAttribute { public override JsonConverter? CreateConverter(Type t) => new IntAsText(); }", "[Mine] public int X { get; set; }", "")]
    [InlineData("public class MineAttribute : JsonConverterAttribute { public override JsonConverter? CreateConverter(Type t) => new ColorConverter(); }", "public Color X { get; set; }", "Mine")]
    [InlineData("public class MineAttribute() : JsonStringEnumMemberNameAttribute(\"mine\");", "public Color X { get; set; }", "JsonConverter(typeof(JsonStringEnumConverter))", "Mine")]
    public void An_attribute_derived_from_one_of_System_Text_Json_is_refused(string attribute, string member, string onEnum, string onEnumMember = "")
    {
        string types = Types.Replace("public enum Color { ", (onEnum.Length > 0 ? $"[{onEnum}] " : "") + "public enum Color { " + (onEnumMember.Length > 0 ? $"[{onEnumMember}] " : ""));
        Assert.Equal(Outcome.Refused, Parity.Check(attribute + types + "[SimdJsonSerializable] public partial class H { " + member + " }"));
    }

    [Fact]
    public void Another_attribute_named_like_one_of_System_Text_Json_means_nothing()
        => Assert.Equal(Outcome.Same, Parity.Check("""
            namespace Mine { public class JsonIgnoreAttribute : Attribute { } public class JsonThingAttribute : JsonAttribute { } }
            [Mine.JsonThing, SimdJsonSerializable] public partial class H { [Mine.JsonIgnore, Mine.JsonThing] public int X { get; set; } = 3; }
            """, "{\"X\":1}"));

    [Theory]
    [MemberData(nameof(Policies))]
    public void A_naming_policy_acts_as_in_System_Text_Json_or_is_refused(int policy)
    {
        var known = (JsonNamingPolicy?)typeof(JsonNamingPolicy).GetProperty(Enum.GetName((JsonKnownNamingPolicy)policy)!)?.GetValue(null);
        string code = $"[SimdJsonSerializable(PropertyNamingPolicy = (JsonKnownNamingPolicy){policy})] public partial class H {{ public int already_snake {{ get; set; }} }}";
        var (diagnostics, sources, _) = GeneratorHarness.Run("using System.Text.Json.Serialization; using Evariops.Formats.SimdJson;" + code);
        if (diagnostics.Length == 0)
        {
            Assert.Contains("\\\"" + (known?.ConvertName("already_snake") ?? "already_snake") + "\\\":", sources[0].SourceText.ToString(), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("SIMDJSON003", Assert.Single(diagnostics).Id);
            Assert.True(policy > (int)JsonKnownNamingPolicy.KebabCaseUpper);
        }
    }

    public static TheoryData<int> Policies => [.. Enum.GetValues<JsonKnownNamingPolicy>().Select(p => (int)p)];

    // ------------------------------------------------------------------ members that share a name

    private const string Base = """
        public class B { public int X { get; set; } = 7; public int Y { get; set; } = 8; }
        public class V { public virtual int X { get; set; } = 7; }
        public class Named { [JsonPropertyName("n")] public virtual int X { get; set; } = 7; }
        public class Fixed { [JsonIgnore] public int X { get; set; } = 7; }
        public interface I { int X { get; } } public class Implements : I { public int X { get; set; } = 7; }
        public class Generic<T> { public T? X { get; set; } public T? Z { get; init; } }
        public class InitBase { [JsonPropertyName("n")] public virtual int X { get; init; } = 7; }

        """;

    public static TheoryData<string> Hidden =>
    [
        "H : B { private new string X { get; set; } = \"a\"; private new int Y { get; set; } }",
        "H : B { private new string X = \"a\"; }",
        "H : B { public new string X = \"a\"; }",
        "H : B { [JsonInclude] public new string X = \"a\"; }",
        "H : B { internal new int X { get; set; } = 1; }",
        "H : B { public new string X() => \"a\"; }",
        "H : B { public new class X { } }",
        "H : B { public static new int X { get; set; } }",
        "H : B { [JsonInclude] private new int X { get; set; } = 1; }",
        "H : B { public new string X { get; set; } = \"a\"; }",
        "H : B { public new int X => 99; }",
        "H : B { [JsonIgnore] public new int X { get; set; } = 1; }",
        "H : B { [JsonIgnore] public new string X { get; set; } = \"a\"; }",
        "H : B { [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)] public new int X { get; set; } = 1; }",
        "H : B { [JsonPropertyName(\"d\")] public new int X { get; set; } = 1; }",
        "H : B { [JsonPropertyName(\"d\")] public new string X { get; set; } = \"a\"; [JsonPropertyName(\"e\")] public new int Y { get; init; } }",
        "H : B { [JsonPropertyName(\"X\"), JsonIgnore] public int Z { get; set; } = 1; }",
        "H : V { public override int X { get; set; } = 1; }",
        "H : V { public override int X { get => base.X + 1; } }",
        "H : V { [JsonIgnore] public override int X { get; set; } = 1; }",
        "H : V { [JsonPropertyName(\"d\")] public override int X { get; set; } = 1; }",
        "H : V { [JsonIgnore, JsonPropertyName(\"d\")] public override int X { get; set; } = 1; }",
        "H : V { [JsonIgnore] public new int X { get; set; } = 1; }",
        "H : Named { public override int X { get; set; } = 1; }",
        "H : Named { public new string X { get; set; } = \"a\"; }",
        "H : Named { [JsonIgnore] public override int X { get; set; } = 1; }",
        "H : Named { [JsonIgnore] public new int X { get; set; } = 1; }",
        "H : Fixed { public new int X { get; set; } = 1; }",
        "H : Fixed { private new int X { get; set; } = 1; }",
        "H : Implements { [JsonIgnore] public new int X { get; set; } = 1; }",
        "H : Implements, I { [JsonIgnore] public new int X { get; set; } = 1; }",
        "H : Generic<int> { private new int X { get; set; } = 1; [JsonPropertyName(\"zz\")] public new string? Z { get; set; } }",
        "H : InitBase { public override int X { get; init; } = 1; }",
        "Middle : B { private new string X { get; set; } = \"m\"; } [SimdJsonSerializable] public partial class H : Middle { [JsonIgnore] public new int X { get; set; } = 3; }",
        "Middle : B { [JsonPropertyName(\"m\")] public new int X { get; set; } = 5; } [SimdJsonSerializable] public partial class H : Middle { [JsonPropertyName(\"h\")] public new int X { get; set; } = 3; }",
        "Middle : Named { public override int X { get; set; } = 5; } [SimdJsonSerializable] public partial class H : Middle { [JsonPropertyOrder(1)] public override int X { get; set; } = 3; }",
    ];

    [Theory]
    [MemberData(nameof(Hidden))]
    public void Members_that_share_a_name_are_settled_as_in_System_Text_Json(string declaration)
    {
        string prefix = declaration.StartsWith("H ", StringComparison.Ordinal) ? "[SimdJsonSerializable] public partial class " : "public class ";
        Assert.Equal(Outcome.Same, Parity.Check(Base + prefix + declaration,
            "{\"X\":1,\"Y\":2}", "{\"X\":\"t\",\"n\":3}", "{\"d\":4,\"e\":6}", "{\"n\":3,\"X\":5}", "{\"zz\":\"q\",\"Z\":2}", "{\"m\":1,\"h\":2,\"X\":3}"));
        // The names left out are known to a type that refuses the unknown ones.
        string strict = declaration.StartsWith("H ", StringComparison.Ordinal)
            ? "[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] " + prefix + declaration
            : prefix + declaration.Replace("[SimdJsonSerializable]", "[SimdJsonSerializable, JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]");
        Assert.Equal(Outcome.Same, Parity.Check(Base + strict, "{\"X\":1}", "{\"Y\":1}", "{\"n\":1}", "{\"d\":1}", "{\"e\":1}", "{\"Z\":1}", "{\"zz\":\"a\"}", "{\"q\":1}"));
    }

    // ------------------------------------------------------------------ other rules

    [Fact]
    public void A_type_that_refuses_unknown_properties_reads_what_it_writes()
        => Assert.Equal(Outcome.Same, Parity.Check("""
            [SimdJsonSerializable, JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
            public partial class H
            {
                public string Kind => "x";
                public int Id { get; set; }
                [JsonIgnore] public object? Left { get; set; }
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenReading)] public int Written { get; set; } = 4;
                private int Secret { get; set; }
                public int Field;
                public static int Shared { get; set; }
            }
            """, """{"Kind":"y","Id":1}""", """{"Kind":[1,{"a":2}],"Id":1}""", """{"Left":{"b":[]},"Id":1}""", """{"Written":{},"Id":1}""",
            """{"Secret":1}""", """{"Field":1}""", """{"Shared":1}""", """{"Unknown":1}""", """{"kind":1}"""));

    [Theory]
    [InlineData("class H { [JsonConstructor] public H(int a) { A = a; } [JsonConstructor] public H() { } public int A { get; set; } }", "SIMDJSON004")]
    [InlineData("class H { [JsonIgnore] public required int A { get; set; } }", "SIMDJSON002")]
    [InlineData("class H { [JsonIgnore, JsonRequired] public int A { get; set; } }", "SIMDJSON002")]
    [InlineData("class H { [JsonIgnore(Condition = JsonIgnoreCondition.WhenReading)] public required int A { get; set; } }", "SIMDJSON002")]
    [InlineData("class H { [JsonRequired] public int A => 3; }", "SIMDJSON002")]
    [InlineData("class H { [JsonRequired] public int A { get; private set; } }", "SIMDJSON002")]
    [InlineData("class H { [JsonInclude, JsonRequired] public readonly int A; }", "SIMDJSON002")]
    [InlineData("class H { [JsonPropertyName(null!)] public int A { get; set; } }", "SIMDJSON003")]
    [InlineData("class H { [JsonPropertyName(\"\\uD800x\")] public int A { get; set; } }", "SIMDJSON002")]
    [InlineData("class H { [JsonPropertyName(\"x\\uDC00\")] public int A { get; set; } }", "SIMDJSON002")]
    [InlineData("class H { public H(int id) { Id = id; } public int Id { get; } [JsonPropertyName(\"other\")] public int ID { get; set; } }", "SIMDJSON004")]
    [InlineData("class H { public H(int id) { Id = id; } public int Id { get; } [JsonIgnore] public int ID { get; set; } }", "SIMDJSON004")]
    [InlineData("class H { public H(int x) { X = x; } [JsonIgnore] public int X; }", "SIMDJSON004")]
    [InlineData("class H { public List<int[,]>? A { get; set; } }", "SIMDJSON002")]
    [InlineData("class H : B { [JsonPropertyName(\"X\")] public int Z { get; set; } } public class B { public int X { get; set; } }", "SIMDJSON005")]
    [InlineData("class H { public required int A { get; set; } [JsonIgnore, JsonPropertyName(\"A\")] public int B { get; set; } [JsonPropertyName(\"A\")] public int C { get; set; } }", "SIMDJSON005")]
    public void What_System_Text_Json_refuses_at_run_time_is_refused_at_build_time(string declaration, string id)
    {
        var (diagnostics, _, output) = GeneratorHarness.Run("using System.Collections.Generic; using System.Text.Json.Serialization; using Evariops.Formats.SimdJson;\n[SimdJsonSerializable] public partial " + declaration);
        Assert.Equal(id, Assert.Single(diagnostics).Id);
        Assert.Empty(GeneratorHarness.Problems(output));
    }

    [Theory]
    [InlineData("class H { public H(int x) { X = x; } [JsonIgnore] public int X { get; } public int Y { get; set; } }", "new H(1)")]
    [InlineData("class H { public H(int x) { X = x; } [JsonIgnore, JsonInclude] public int X; public int Y { get; set; } }", "new H(1)")]
    [InlineData("class H { public H(int x, string y) { X = x; Y = y; } public int X { get; } [JsonIgnore] public string? x { get; set; } public string Y { get; } }", "new H(1, \"y\")")]
    [InlineData("class H { [JsonIgnore] public object? Any { get; set; } [JsonIgnore, JsonConverter(typeof(JsonStringEnumConverter))] public int N { get; set; } [JsonConverter(typeof(JsonStringEnumConverter))] private int P { get; set; } public int Y { get; set; } }", "new H()")]
    [InlineData("class H { [JsonPropertyName(\"\\u00E9\")] public int A { get; set; } }", "new H()")]
    public void What_System_Text_Json_leaves_out_does_not_count(string declaration, string value)
        => Assert.Equal(Outcome.Same, Parity.Check($"[SimdJsonSerializable] public partial {declaration} public static class Case {{ public static H Value => {value}; }}",
            "{\"X\":4,\"Y\":5}", "{\"X\":4,\"Y\":\"5\"}", "{\"x\":\"a\"}", "{\"N\":1,\"P\":2,\"Any\":[]}", "{\"\u00E9\":3}"));

    /// <summary>
    /// Enums of any size, some with holes, repeated values or long names: their names are read by a hash and written from a
    /// table, or with a switch.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    public void The_names_of_an_enum_are_read_and_written(int seed)
    {
        var random = new Random(seed);
        (string type, long least, long most) = (seed % 6) switch
        {
            0 => ("int", -3L, int.MaxValue),
            1 => ("byte", 0, byte.MaxValue),
            2 => ("sbyte", sbyte.MinValue, sbyte.MaxValue),
            3 => ("long", long.MinValue, long.MaxValue),
            4 => ("ulong", 0, long.MaxValue),
            _ => ("ushort", ushort.MaxValue - 100, ushort.MaxValue),
        };
        int count = ((int[])[2, 3, 5, 8, 17, 33, 64, 70])[seed % 8];
        var names = new HashSet<string>();
        while (names.Count < count)
        {
            // Names that look alike: the same letters at both ends and in the middle, now and then.
            int length = random.Next(4) == 0 ? random.Next(1, seed % 3 == 0 ? 40 : 15) : random.Next(3, 9);
            names.Add("A" + string.Concat(Enumerable.Range(0, length).Select(_ => "abcXYZ_1"[random.Next(8)])));
        }

        // .NET sorts the names of an enum by value, negative ones last; beyond 16 of them, those of one value lose their order.
        bool shares = least >= 0 || count <= 16;
        var members = new List<string>();
        var spelled = new List<string>();
        long value = least;
        foreach (string name in names)
        {
            string json = random.Next(6) switch { 0 => name + "\u00E9", 1 => "\u20AC\n" + name, 2 => name + "\"\\", _ => name };
            members.Add($"{(json == name ? "" : $"[JsonStringEnumMemberName({JsonSerializer.Serialize(json)})] ")}{name} = {value}{(type == "ulong" ? "UL" : "")}");
            spelled.Add(json);
            value += random.Next(seed % 4 == 0 ? 4 : 12) switch { 0 when shares => 0, 1 => 2, _ => 1 };
            Assert.InRange(value, least, most);
        }
        string near = string.Join(", ", ((long[])[least, least + 1, value - 2, value - 1, value, value + 1, 0]).Select(v => $"unchecked((E)({v}))"));
        string code = $"[JsonConverter(typeof(JsonStringEnumConverter))] public enum E : {type} {{ {string.Join(", ", members)} }} "
            + $"[SimdJsonSerializable] public partial class H {{ public E[] Values {{ get; set; }} = [.. Enum.GetValues<E>(), {near}]; }}";

        var documents = new List<string> { Document([.. spelled]), Document([.. spelled.AsEnumerable().Reverse()]) };
        foreach (string name in spelled)
        {
            int place = random.Next(name.Length);
            documents.AddRange([Document(name[..place] + "b" + name[(place + 1)..]), Document(name.Remove(place, 1)), Document(name + "\0"), Document(name + "a")]);
        }
        documents.AddRange([Document(""), Document(" "), Document("2"), Document("-1"), Document(names.First().ToUpperInvariant()), Document(" " + names.Last() + " "),
            Document(names.First() + ", " + names.Last()), "{\"Values\":[1,2,300]}", "{\"Values\":[null]}", $"{{\"Values\":[\"\\u0041{names.First()[1..]}\"]}}"]);
        Assert.Equal(Outcome.Same, Parity.Check(code, [.. documents]));

        static string Document(params string[] values) => $"{{\"Values\":{JsonSerializer.Serialize(values)}}}";
    }

    [Fact]
    public void A_union_is_refused()
    {
        // The attribute and the interface of .NET 11, declared here for .NET 10.
        const string attribute = "namespace System.Runtime.CompilerServices { public class UnionAttribute : Attribute { } }";
        var (diagnostics, _, _) = GeneratorHarness.Run("using System; using System.Text.Json.Serialization; using Evariops.Formats.SimdJson;\n"
            + (typeof(object).Assembly.GetType("System.Runtime.CompilerServices.UnionAttribute") is null ? attribute : "")
            + "[System.Runtime.CompilerServices.Union, SimdJsonSerializable] public partial struct H { public H(int a) { Value = a; } public H(string a) { Value = a; } [JsonIgnore] public object? Value { get; } public int Other => 3; }");
        Assert.Equal("SIMDJSON006", Assert.Single(diagnostics).Id);
    }
}
