using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Evariops.Formats.SimdJson.Tests.Serialization
{
    /// <summary>
    /// What the generated code does for declarations at the edges of what the generator handles: keyword names,
    /// <c>init</c> members of generic base classes, special default values, a constructor parameter bound to an ignored
    /// member, experimental and obsolete APIs, member names like the interface's.
    /// </summary>
    public class EdgeCaseTests
    {
        [Fact]
        public void Init_members_of_generic_base_classes_are_read()
        {
            var parser = new SimdJsonParser();
            FromGenericBase a = parser.Deserialize<FromGenericBase>("{\"V\":5,\"W\":6,\"Name\":\"a\"}"u8)!;
            Assert.Equal((5, 6, "a"), (a.V, a.W, a.Name));
            Assert.Equal("{\"Name\":\"a\",\"V\":5,\"W\":6}", SimdJsonSerializer.SerializeToString(a));

            FromGenericBaseOfString b = parser.Deserialize<FromGenericBaseOfString>("{\"V\":\"x\",\"W\":\"y\"}"u8)!;
            Assert.Equal(("x", "y"), (b.V, b.W));

            Assert.Equal(-7L, parser.Deserialize<FromConstrainedBase>("{\"Value\":-7}"u8)!.Value);

            FromNestedGeneric c = parser.Deserialize<FromNestedGeneric>("{\"P\":\"p\",\"Q\":3}"u8)!;
            Assert.Equal(("p", 3), (c.P, c.Q));

            // A member the JSON lacks keeps the value of the constructor, as with any init member.
            Assert.Equal(42, parser.Deserialize<FromGenericBase>("{}"u8)!.W);
        }

        [Fact]
        public void Special_default_values_are_passed_exactly()
        {
            SpecialDefaults d = new SimdJsonParser().Deserialize<SpecialDefaults>("{}"u8)!;
            SpecialDefaults expected = new();
            Assert.True(double.IsNaN(d.Nan));
            Assert.Equal(float.NegativeInfinity, d.NegativeInfinity);
            Assert.Equal(BitConverter.DoubleToInt64Bits(-0.0), BitConverter.DoubleToInt64Bits(d.NegativeZero));
            Assert.Equal(double.Epsilon, d.Tiny);
            Assert.Equal(BitConverter.SingleToInt32Bits(expected.Third), BitConverter.SingleToInt32Bits(d.Third));
            Assert.Equal(expected.Decimal, d.Decimal);
            Assert.Equal("1.50", d.Decimal.ToString(CultureInfo.InvariantCulture));
        }

        [Fact]
        public void A_parameter_bound_to_an_ignored_member_gets_its_default_as_in_System_Text_Json()
        {
            byte[] json = "{\"X\":1,\"Y\":9}"u8.ToArray();
            IgnoredParameter ours = new SimdJsonParser().Deserialize<IgnoredParameter>(json)!;
            IgnoredParameter theirs = JsonSerializer.Deserialize<IgnoredParameter>(json)!;
            Assert.Equal(theirs, ours);
            Assert.Equal(new IgnoredParameter(1, 5), ours);
            Assert.Equal(JsonSerializer.Serialize(ours), SimdJsonSerializer.SerializeToString(ours));
        }

        [Fact]
        public void Keyword_names_and_member_names_like_the_interface_s()
        {
            var value = new @event.@class { @int = 3, @string = "s" };
            string json = SimdJsonSerializer.SerializeToString(value);
            Assert.Equal("{\"int\":3,\"string\":\"s\"}", json);
            @event.@class back = SimdJsonSerializer.Deserialize<@event.@class>(Encoding.UTF8.GetBytes(json))!;
            Assert.Equal((3, "s"), (back.@int, back.@string));

            var clash = new NamedLikeTheInterface { TryReadJson = 1, WriteJson = "w" };
            json = SimdJsonSerializer.SerializeToString(clash);
            Assert.Equal("{\"TryReadJson\":1,\"WriteJson\":\"w\"}", json);
            Assert.Equal("w", SimdJsonSerializer.Deserialize<NamedLikeTheInterface>(Encoding.UTF8.GetBytes(json))!.WriteJson);
        }

        [Fact]
        public void Experimental_and_obsolete_apis_are_used_without_errors()
        {
#pragma warning disable SIMDJSONTEST001, SIMDJSONTEST002
            var value = new UsesExperimental { Part = new ExperimentalPart { X = 1 }, Old = 2 };
            string json = SimdJsonSerializer.SerializeToString(value);
            Assert.Equal("{\"Part\":{\"X\":1},\"Old\":2}", json);
            Assert.Equal(2, SimdJsonSerializer.Deserialize<UsesExperimental>(Encoding.UTF8.GetBytes(json))!.Old);
#pragma warning restore SIMDJSONTEST001, SIMDJSONTEST002
        }

        [Fact]
        public void Conditional_members_run_their_getter_once()
        {
            var value = new CountedGetters();
            Assert.Equal("{\"Name\":\"x\",\"Number\":3}", SimdJsonSerializer.SerializeToString(value));
            Assert.Equal(2, value.Reads);
        }

        [Fact]
        public void Long_names_are_matched_without_allocation()
        {
            var parser = new SimdJsonParser();
            byte[] json = "{\"AVeryLongPropertyNameBeyondSixteenBytes\":1,\"AVeryLongPropertyNameBeyondSixteenBytez\":2,\"Unknown_but_also_quite_long\":3}"u8.ToArray();
            LongNames first = parser.Deserialize<LongNames>(json);
            Assert.Equal((1, 2), (first.AVeryLongPropertyNameBeyondSixteenBytes, first.AVeryLongPropertyNameBeyondSixteenBytez));
            long before = GC.GetAllocatedBytesForCurrentThread();
            int sum = 0;
            for (int i = 0; i < 100; i++)
            {
                sum += parser.Deserialize<LongNames>(json).AVeryLongPropertyNameBeyondSixteenBytez;
            }
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(200, sum);
        }

        [Fact]
        public void Generated_members_add_nothing_to_the_public_surface()
        {
            foreach (Type type in new[] { typeof(Point), typeof(Primitives), typeof(Node) })
            {
                Assert.DoesNotContain(type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly), m => m.Name.Contains("Json", StringComparison.Ordinal));
                Assert.Contains(typeof(ISimdJsonSerializable<>).MakeGenericType(type), type.GetInterfaces());
            }
        }
    }

    public class GenericBase<T>
    {
        public T? V { get; init; }

        public T? W { get; init; }
    }

    [SimdJsonSerializable]
    public sealed partial class FromGenericBase : GenericBase<int>
    {
        public FromGenericBase() => W = 42;

        public string? Name { get; set; }
    }

    [SimdJsonSerializable]
    public sealed partial class FromGenericBaseOfString : GenericBase<string>;

    public class ConstrainedBase<T>
        where T : struct, IComparable<T>, IEquatable<T>
    {
        public T Value { get; init; }
    }

    [SimdJsonSerializable]
    public sealed partial class FromConstrainedBase : ConstrainedBase<long>;

    public class GenericOuter<TOuter>
        where TOuter : class
    {
        public class Middle<TInner>
        {
            public TOuter? P { get; init; }

            public TInner? Q { get; init; }
        }
    }

    [SimdJsonSerializable]
    public sealed partial class FromNestedGeneric : GenericOuter<string>.Middle<int>;

    [SimdJsonSerializable]
    public sealed partial record SpecialDefaults(
        double Nan = double.NaN,
        float NegativeInfinity = float.NegativeInfinity,
        double NegativeZero = -0.0,
        double Tiny = 4.9406564584124654E-324,
        float Third = 1f / 3,
        decimal Decimal = 1.50m);

    [SimdJsonSerializable]
    public sealed partial record IgnoredParameter(int X, [property: JsonIgnore] int Y = 5);

    [SimdJsonSerializable]
    public sealed partial class NamedLikeTheInterface
    {
        public int TryReadJson { get; set; }

        public string? WriteJson { get; set; }
    }

    [Experimental("SIMDJSONTEST001")]
    [SimdJsonSerializable]
    public sealed partial class ExperimentalPart
    {
        public int X { get; set; }
    }

#pragma warning disable SIMDJSONTEST001
    [SimdJsonSerializable]
    public sealed partial class UsesExperimental
    {
        public ExperimentalPart? Part { get; set; }

        [Obsolete("Test of an obsolete member with its own diagnostic ID.", DiagnosticId = "SIMDJSONTEST002")]
        public int Old { get; set; }
    }
#pragma warning restore SIMDJSONTEST001

    [SimdJsonSerializable]
    public sealed partial class CountedGetters
    {
        [JsonIgnore]
        public int Reads { get; private set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name
        {
            get
            {
                Reads++;
                return "x";
            }
            set { }
        }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int Number
        {
            get
            {
                Reads++;
                return 3;
            }
            set { }
        }
    }

    [SimdJsonSerializable]
    public partial struct LongNames
    {
        public int AVeryLongPropertyNameBeyondSixteenBytes { get; set; }

        public int AVeryLongPropertyNameBeyondSixteenBytez { get; set; }
    }
}

namespace Evariops.Formats.SimdJson.Tests.Serialization.@event
{
    [SimdJsonSerializable]
    public sealed partial class @class
    {
        public int @int { get; set; }

        public string? @string { get; init; }
    }
}
