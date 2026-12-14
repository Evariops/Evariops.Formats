using System.Runtime.ExceptionServices;
using System.Text;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>
/// Deep documents and deep object graphs: generated code calls itself once per level of a type that contains itself,
/// so that depth costs stack. Typed reads and writes stop at 64 levels by default, and past that a thread short of stack
/// ends with <see cref="SimdJsonError.DepthExceeded"/>, never with a stack overflow (which no catch stops). The models
/// have 40 members, as wide types have the largest frames.
/// </summary>
public class DepthTests
{
    private const int SmallStack = 256 * 1024;
    private const int MediumStack = 512 * 1024;

    [Fact]
    public void Typed_reads_stop_at_64_levels_by_default()
    {
        var parser = new SimdJsonParser();
        Assert.Equal(SimdJsonSerializer.DefaultMaxDepth, parser.DeserializeMaxDepth);
        Assert.Equal(64, OnThread(MediumStack, () => Depth(parser.Deserialize<WideEmployee>(Nested(64)))));
        Assert.Equal(64, OnThread(MediumStack, () => Depth(parser.Deserialize<WideEmployeeRecord>(Nested(64)))));

        Assert.Equal(SimdJsonError.DepthExceeded, parser.TryDeserialize<WideEmployee>(Nested(65), out _));
        Assert.Equal(SimdJsonError.DepthExceeded, Assert.Throws<SimdJsonException>(() => parser.Deserialize<WideEmployee>(Nested(65))).Error);
        Assert.Equal(SimdJsonError.DepthExceeded, Assert.Throws<SimdJsonException>(() => SimdJsonSerializer.Deserialize<WideEmployee>(Nested(65))).Error);
        Assert.Equal(SimdJsonError.DepthExceeded, Assert.Throws<SimdJsonException>(() => parser.DeserializeArray<WideEmployee>(Encoding.UTF8.GetBytes("[" + Encoding.UTF8.GetString(Nested(64)) + "]"))).Error);

        byte[] lines = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Nested(64)) + "\n" + Encoding.UTF8.GetString(Nested(65)));
        SimdJsonDocumentStream<WideEmployee> stream = parser.DeserializeMany<WideEmployee>(lines);
        Assert.True(stream.TryMoveNext(out SimdJsonError error));
        Assert.Equal(SimdJsonError.None, error);
        Assert.False(stream.TryMoveNext(out error));
        Assert.Equal(SimdJsonError.DepthExceeded, error);

        // The depth applies to the whole document, as in System.Text.Json: also to a value the type skips.
        byte[] skipped = Encoding.UTF8.GetBytes("{\"Unknown\":" + new string('[', 64) + new string(']', 64) + "}");
        Assert.Equal(SimdJsonError.DepthExceeded, parser.TryDeserialize<WideEmployee>(skipped, out _));

        // Plain parses keep their own limit.
        Assert.Equal(SimdJsonParser.DefaultMaxDepth, parser.MaxDepth);
        Assert.Equal(SimdJsonError.None, parser.TryParse(Nested(1000), out _));

        // A higher limit, on a thread with the stack for it.
        var deep = new SimdJsonParser { DeserializeMaxDepth = 1000 };
        Assert.Equal(1000, OnThread(16 << 20, () => Depth(deep.Deserialize<WideEmployeeRecord>(Nested(1000)))));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimdJsonParser { DeserializeMaxDepth = 0 });
    }

    [Fact]
    public void Deep_reads_end_with_an_error_when_the_stack_runs_short()
    {
        var parser = new SimdJsonParser { DeserializeMaxDepth = 1_000_000 };
        byte[] json = Nested(20_000);
        Assert.Equal(SimdJsonError.DepthExceeded, OnThread(SmallStack, () => parser.TryDeserialize<WideEmployee>(json, out _)));
        Assert.Equal(SimdJsonError.DepthExceeded, OnThread(SmallStack, () => parser.TryDeserialize<WideEmployeeRecord>(json, out _)));
        Assert.Equal(SimdJsonError.DepthExceeded, OnThread(MediumStack, () => parser.TryDeserialize<WideEmployeeRecord>(json, out _)));

        // Through collections too.
        byte[] lists = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"Reports\":[", 20_000)) + "null" + string.Concat(Enumerable.Repeat("]}", 20_000)));
        Assert.Equal(SimdJsonError.DepthExceeded, OnThread(SmallStack, () => parser.TryDeserialize<WideEmployee>(lists, out _)));

        SimdJsonException e = OnThread(SmallStack, () => Assert.Throws<SimdJsonException>(() => parser.Deserialize<WideEmployee>(json)));
        Assert.Equal(SimdJsonError.DepthExceeded, e.Error);
        Assert.StartsWith("$.Manager.Manager.", e.Path);
        Assert.Contains("stack", e.Message);
    }

    [Fact]
    public void Typed_writes_stop_at_64_levels_by_default()
    {
        Assert.Equal(SimdJsonSerializer.DefaultMaxDepth, new SimdJsonSerializer().MaxDepth);
        Assert.Equal(64, Depth(new SimdJsonParser().Deserialize<WideEmployee>(OnThread(MediumStack, () => SimdJsonSerializer.SerializeToUtf8Bytes(Chain(64))))));
        Assert.Equal(SimdJsonError.DepthExceeded, Assert.Throws<SimdJsonException>(() => SimdJsonSerializer.SerializeToUtf8Bytes(Chain(65))).Error);

        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        Assert.Equal(SimdJsonError.DepthExceeded, Assert.Throws<SimdJsonException>(() => new SimdJsonSerializer().Serialize(Chain(65), buffer)).Error);
        Assert.Equal(SimdJsonError.DepthExceeded, Assert.Throws<SimdJsonException>(() =>
        {
            var writer = new SimdJsonWriter(buffer);
            for (int i = 0; i < 65; i++)
            {
                writer.WriteStartArray();
            }
        }).Error);
    }

    [Fact]
    public void Cycles_end_with_an_error_when_the_stack_runs_short()
    {
        var a = new WideEmployee { Name = "a" };
        a.Manager = a;
        Exception? e = OnThread(SmallStack, () => Record.Exception(() => SimdJsonSerializer.SerializeToUtf8Bytes(a)));
        Assert.Equal(SimdJsonError.DepthExceeded, Assert.IsType<SimdJsonException>(e).Error);

        // Without a depth limit, the stack check stops the cycle.
        var unbounded = new SimdJsonSerializer(maxDepth: int.MaxValue);
        foreach (int stack in new[] { SmallStack, MediumStack, 1 << 20 })
        {
            e = OnThread(stack, () => Record.Exception(() => unbounded.Serialize(a).Length));
            Assert.Contains("stack", Assert.IsType<SimdJsonException>(e).Message);
        }

        // A deep chain of distinct objects, and a cycle through a list.
        e = OnThread(SmallStack, () => Record.Exception(() => unbounded.Serialize(Chain(5000)).Length));
        Assert.Equal(SimdJsonError.DepthExceeded, Assert.IsType<SimdJsonException>(e).Error);
        var b = new WideEmployee();
        b.Reports = [b];
        e = OnThread(SmallStack, () => Record.Exception(() => unbounded.Serialize(b).Length));
        Assert.Equal(SimdJsonError.DepthExceeded, Assert.IsType<SimdJsonException>(e).Error);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary><paramref name="levels"/> objects, each the <c>Manager</c> of the one before.</summary>
    private static byte[] Nested(int levels)
        => Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"Manager\":", levels)) + "null" + new string('}', levels));

    private static WideEmployee Chain(int levels)
    {
        var top = new WideEmployee();
        WideEmployee last = top;
        for (int i = 1; i < levels; i++)
        {
            last.Manager = new WideEmployee();
            last = last.Manager;
        }
        return top;
    }

    private static int Depth(WideEmployee? e)
    {
        int depth = 0;
        for (; e is not null; e = e.Manager)
        {
            depth++;
        }
        return depth;
    }

    private static int Depth(WideEmployeeRecord? e)
    {
        int depth = 0;
        for (; e is not null; e = e.Manager)
        {
            depth++;
        }
        return depth;
    }

    /// <summary>Runs <paramref name="action"/> on a new thread with <paramref name="stackSize"/> bytes of stack.</summary>
    private static T OnThread<T>(int stackSize, Func<T> action)
    {
        T result = default!;
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception e)
            {
                error = ExceptionDispatchInfo.Capture(e);
            }
        }, stackSize);
        thread.Start();
        thread.Join();
        error?.Throw();
        return result;
    }
}

[SimdJsonSerializable]
public sealed partial class WideEmployee
{
    public string? Name { get; set; }
    public string? Title { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Office { get; set; }
    public string? Team { get; set; }
    public string? Country { get; set; }
    public string? Notes { get; set; }
    public int Id { get; set; }
    public int Level { get; set; }
    public int Floor { get; set; }
    public int Desk { get; set; }
    public int Badge { get; set; }
    public int Grade { get; set; }
    public int Leave { get; set; }
    public int Score { get; set; }
    public long Account { get; set; }
    public long Card { get; set; }
    public long Ledger { get; set; }
    public long Tax { get; set; }
    public double Rate { get; set; }
    public double Bonus { get; set; }
    public double Hours { get; set; }
    public double Share { get; set; }
    public decimal Salary { get; set; }
    public decimal Budget { get; set; }
    public decimal Expenses { get; set; }
    public DateTime Hired { get; set; }
    public DateTime Reviewed { get; set; }
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset Updated { get; set; }
    public Guid Key { get; set; }
    public Guid Tenant { get; set; }
    public bool Active { get; set; }
    public bool Remote { get; set; }
    public bool Contractor { get; set; }
    public int? Parking { get; set; }
    public List<int>? Projects { get; set; }
    public List<WideEmployee>? Reports { get; set; }
    public WideEmployee? Manager { get; set; }
}

[SimdJsonSerializable]
public sealed partial record WideEmployeeRecord(
    string? Name, string? Title, string? Email, string? Phone, string? Office, string? Team, string? Country, string? Notes,
    int Id, int Level, int Floor, int Desk, int Badge, int Grade, int Leave, int Score,
    long Account, long Card, long Ledger, long Tax,
    double Rate, double Bonus, double Hours, double Share,
    decimal Salary, decimal Budget, decimal Expenses,
    DateTime Hired, DateTime Reviewed, DateTimeOffset Created, DateTimeOffset Updated, Guid Key, Guid Tenant,
    bool Active, bool Remote, bool Contractor, int? Parking, List<int>? Projects, List<WideEmployeeRecord>? Reports,
    WideEmployeeRecord? Manager);
