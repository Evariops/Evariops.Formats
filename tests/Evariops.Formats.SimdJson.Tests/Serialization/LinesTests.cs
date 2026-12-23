using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>A value that takes some time to read, and counts how many are read, and at once.</summary>
public sealed class Counted : ISimdJsonSerializable<Counted>
{
    private static readonly Lock s_lock = new();
    private static int s_read, s_running, s_most;

    public static int Read => Volatile.Read(ref s_read);

    /// <summary>Holds the reads of objects, not those of arrays, until it is set.</summary>
    public static ManualResetEventSlim Objects { get; } = new(true);

    /// <summary>The most values read at once since the last call.</summary>
    public static int TakeMost() => Interlocked.Exchange(ref s_most, 0);

    public static bool ReadsWithoutTape => true;

    public static bool TryReadJson(ref SimdJsonReader reader, out Counted? value)
    {
        lock (s_lock)
        {
            s_read++;
            s_most = Math.Max(s_most, ++s_running);
        }
        Thread.SpinWait(200);
        if (reader.TokenType == SimdJsonTokenType.StartObject)
        {
            Objects.Wait();
        }
        lock (s_lock)
        {
            s_running--;
        }
        value = new Counted();
        reader.Skip();
        return true;
    }

    public static void WriteJson(ref SimdJsonWriter writer, Counted? value) => writer.WriteNull();
}

/// <summary>
/// <see cref="SimdJsonLines"/> against a loop over the lines, each read alone: the same values, up to the same line at fault,
/// wherever the blocks end and however many tasks read them.
/// </summary>
public class LinesTests
{
    private static readonly int[] BlockSizes = [1, 16, 100, 700, 1 << 20];
    private static readonly int[] Tasks = [1, 3, 8];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Write<T>(T? value)
        where T : ISimdJsonSerializable<T>
        => value is null ? "null" : Encoding.UTF8.GetString(new SimdJsonSerializer().Serialize(value));

    /// <summary>The values of the lines before the first one at fault, and the message for it.</summary>
    private static (List<string> Values, List<string> Elements, string? Error, string? ElementError) OneByOne<T>(byte[] input)
        where T : ISimdJsonSerializable<T>
    {
        var parser = new SimdJsonParser();
        List<string> values = [], elements = [];
        string? error = null, elementError = null;
        int line = 1;
        for (int start = 0; start < input.Length; line++)
        {
            int newline = Array.IndexOf(input, (byte)'\n', start);
            int end = newline < 0 ? input.Length : newline + 1;
            // Only the first line may start with a byte order mark: a newline hides the others from the parser.
            byte[] text = [.. line == 1 ? ""u8 : "\n"u8, .. input[start..end]];
            if (error is null)
            {
                try
                {
                    foreach (T? value in parser.DeserializeMany<T>(text))
                    {
                        values.Add(Write(value));
                    }
                }
                catch (SimdJsonException e)
                {
                    error = $"{e.Error} {e.Path} Line {line}: {e.Message}";
                }
            }
            if (elementError is null)
            {
                try
                {
                    foreach (SimdJsonElement element in parser.ParseMany(text))
                    {
                        elements.Add(element.ToJsonString());
                    }
                }
                catch (SimdJsonException e)
                {
                    elementError = $"{e.Error} {e.Path} Line {line}: {e.Message}";
                }
            }
            start = end;
        }
        return (values, elements, error, elementError);
    }

    private static async Task<string?> ErrorOf(Func<Task> read)
    {
        try
        {
            await read();
            return null;
        }
        catch (SimdJsonException e)
        {
            return $"{e.Error} {e.Path} {e.Message}";
        }
    }

    private static async Task<bool> CheckAsync<T>(byte[] input, int[] blockSizes)
        where T : ISimdJsonSerializable<T>
    {
        (List<string> values, List<string> elements, string? error, string? elementError) = OneByOne<T>(input);
        foreach (int blockSize in blockSizes)
        {
            foreach (int tasks in Tasks)
            {
                string how = $"blocks of {blockSize}, {tasks} tasks: {Encoding.UTF8.GetString(input)}";
                var ordered = new List<string>();
                string? actual = await ErrorOf(async () =>
                {
                    await foreach (T? value in SimdJsonLines.DeserializeBlocksAsync<T>(input, blockSize, tasks, Token))
                    {
                        ordered.Add(Write(value));
                    }
                });
                Assert.True(error == actual, $"'{error}', '{actual}' with {how}");
                Assert.True(values.SequenceEqual(ordered), how);

                var any = new ConcurrentQueue<string>();
                actual = await ErrorOf(() => SimdJsonLines.ReadBlocksAsync(input, new LineValues<T>(v => any.Enqueue(Write(v))), blockSize, tasks, Token));
                Assert.True(error == actual, $"'{error}', '{actual}' with {how}");
                AssertHolds(any, values, error, how);

                any.Clear();
                actual = await ErrorOf(() => SimdJsonLines.ReadBlocksAsync(input, new LineElements(e => any.Enqueue(e.ToJsonString())), blockSize, tasks, Token));
                Assert.True(elementError == actual, $"'{elementError}', '{actual}' with {how}");
                AssertHolds(any, elements, elementError, how);
            }
        }
        return error is null;

        // Every document before the line at fault, once each; and some after it, since other tasks were past it.
        static void AssertHolds(IEnumerable<string> actual, List<string> expected, string? error, string how)
        {
            List<string> left = [.. actual.Order(StringComparer.Ordinal)];
            if (error is null)
            {
                Assert.True(expected.Order(StringComparer.Ordinal).SequenceEqual(left), how);
                return;
            }
            Dictionary<string, int> counts = left.CountBy(v => v).ToDictionary();
            Assert.All(expected.CountBy(v => v), e => Assert.True(counts.GetValueOrDefault(e.Key) >= e.Value, how));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData(" \r\n\t\n")]
    [InlineData("{\"Id\":1}")]
    [InlineData("{\"Id\":1}\n")]
    [InlineData("{\"Id\":1}\r\n\r\n{\"Id\":2}\r\n")]
    [InlineData("\n\n{\"Id\":1}\n\n\n{\"Id\":2}\n\n")]
    [InlineData("null\n{\"Id\":1}\nnull")]
    [InlineData("{\"Id\":1} {\"Id\":2}{\"Id\":3}\n{\"Id\":4}")]
    [InlineData("\uFEFF{\"Id\":1}\n{\"Id\":2}")]
    [InlineData("{\"Id\":1}\n\uFEFF{\"Id\":2}\n{\"Id\":3}")]
    [InlineData("\uFEFF\uFEFF{\"Id\":1}")]
    [InlineData("\uFEFF\n{\"Id\":1}\n\uFEFF")]
    [InlineData("{\"Id\":1}\n{\"Id\":2,\n\"Next\":{}}\n{\"Id\":3}")]
    [InlineData("{\n}\n")]
    [InlineData("[\n]\n[]")]
    [InlineData("{\"Id\":1}\n{\"Id\":\"a\"}\n{\"Id\":3}")]
    [InlineData("{\"Id\":1}\n{\"Id\":2} {\"Next\":{\"Id\":\"a\"}} {\"Id\":3}\n{\"Id\":\"b\"}")]
    [InlineData("{\"Id\":1}\n{\"Id\":2}\n{\"a\":\"unclosed}\n{\"Id\":3}")]
    [InlineData("{\"Id\":1}\n{\"Id\":2}\n{\"Id\":3")]
    [InlineData("{\"Id\":1}\n12\n{\"Id\":3}")]
    [InlineData("{\"Id\":1}\n]\n{\"Id\":3}")]
    [InlineData("{\"Id\":1}\n{\"Id\":2}}\n{\"Id\":3}")]
    [InlineData("{\"Id\":1}\n\u0001\n{\"Id\":3}")]
    public async Task Edge_cases_read_as_one_line_at_a_time(string text)
        => await CheckAsync<Node>(Encoding.UTF8.GetBytes(text), [1, 5, 9, 10, 16, 100]);

    [Fact]
    public async Task Invalid_utf8_is_reported_at_its_line()
        => await CheckAsync<Node>([.. "{\"Id\":1}\n{\"a\":\""u8, 0xC3, .. "\"}\n{\"Id\":3}\n"u8], [1, 12, 100]);

    [Fact]
    public async Task Mutated_lines_read_as_one_line_at_a_time()
    {
        var random = new Random(21);
        byte[] alphabet = "\"\\{}[]:,0123456789-.eEtruefalsnu \n\r\u0001\u00e9"u8.ToArray();
        int read = 0;
        for (int round = 0; round < 300; round++)
        {
            var text = new StringBuilder();
            for (int i = 0; i < 40; i++)
            {
                text.Append(CultureInfo.InvariantCulture, $"{{\"Id\":{i},\"Next\":{{\"Id\":{random.Next()}}},\"a\":\"{new string('x', random.Next(30))}\"}}\n");
            }
            byte[] input = Encoding.UTF8.GetBytes(text.ToString());
            for (int k = random.Next(3); k > 0; k--)
            {
                input[random.Next(input.Length)] = alphabet[random.Next(alphabet.Length)];
            }
            read += await CheckAsync<Node>(input, [BlockSizes[round % BlockSizes.Length]]) ? 1 : 0;
        }
        Assert.InRange(read, 100, 290);
    }

    private static byte[] Numbered(int lines)
        => Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, lines).Select(i => string.Create(CultureInfo.InvariantCulture, $"{{\"Id\":{i}}}\n"))));

    [Fact]
    public async Task The_public_methods_read_everything()
    {
        byte[] input = Numbered(50_000); // several blocks
        Assert.True(input.Length > 4 * SimdJsonLines.BlockSize);
        foreach (int tasks in new[] { -1, 1, 2, 5 })
        {
            int next = 0;
            await foreach (Node? node in SimdJsonLines.DeserializeAsync<Node>(input, tasks, Token))
            {
                Assert.Equal(next++, node!.Id);
            }
            Assert.Equal(50_000, next);
            long sum = 0;
            await SimdJsonLines.ForEachAsync<Node>(input, n => Interlocked.Add(ref sum, n!.Id), tasks, Token);
            Assert.Equal(50_000L * 49_999 / 2, sum);
            sum = 0;
            await SimdJsonLines.ForEachElementAsync(input, e => Interlocked.Add(ref sum, e["Id"u8].GetInt64()), tasks, Token);
            Assert.Equal(50_000L * 49_999 / 2, sum);
        }
    }

    [Fact]
    public async Task No_more_tasks_run_than_asked()
    {
        byte[] input = Numbered(2000);
        foreach (int tasks in new[] { 1, 3 })
        {
            int running = 0, most = 0;
            var gate = new Lock();
            await SimdJsonLines.ReadBlocksAsync(input, new LineValues<Node>(_ =>
            {
                lock (gate)
                {
                    most = Math.Max(most, ++running);
                }
                Thread.SpinWait(20);
                lock (gate)
                {
                    running--;
                }
            }), 100, tasks, Token);
            Assert.InRange(most, 1, tasks);

            Counted.TakeMost();
            await foreach (Counted? _ in SimdJsonLines.DeserializeBlocksAsync<Counted>(input, 100, tasks, Token))
            {
            }
            Assert.InRange(Counted.TakeMost(), 1, tasks);
        }
    }

    [Fact]
    public async Task A_slow_caller_does_not_fill_the_memory()
    {
        byte[] input = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("[1,2]\n", 10_000)));
        int before = Counted.Read;
        await using IAsyncEnumerator<Counted?> values = SimdJsonLines.DeserializeBlocksAsync<Counted>(input, 60, 2, Token).GetAsyncEnumerator(Token);
        Assert.Equal(before, Counted.Read); // nothing before the first call
        Assert.True(await values.MoveNextAsync());
        await Task.Delay(50, Token);
        Assert.InRange(Counted.Read - before, 1, 4 * 10); // four blocks of ten lines
    }

    [Fact]
    public async Task The_first_block_never_waits_for_a_later_one()
    {
        // Two tasks, and four blocks ahead: the later ones cannot end before the first has been given.
        byte[] input = Encoding.UTF8.GetBytes(string.Concat([.. Enumerable.Repeat("[1,2]\n", 10), .. Enumerable.Repeat("{   }\n", 100)]));
        for (int round = 0; round < 500; round++)
        {
            await using IAsyncEnumerator<Counted?> values = SimdJsonLines.DeserializeBlocksAsync<Counted>(input, 60, 2, Token).GetAsyncEnumerator(Token);
            Counted.Objects.Reset();
            try
            {
                Assert.True(await values.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), Token));
            }
            finally
            {
                Counted.Objects.Set();
            }
        }
    }

    [Fact]
    public async Task The_first_failure_in_the_order_of_the_lines_is_thrown()
    {
        byte[] input = Numbered(1000);
        for (int round = 0; round < 50; round++)
        {
            // Two values refused by the body, far apart: the task of the second one often fails first.
            var e = await Assert.ThrowsAsync<InvalidOperationException>(() => SimdJsonLines.ReadBlocksAsync(input, new LineValues<Node>(n =>
            {
                if (n!.Id is 40 or 45 or 70)
                {
                    if (n.Id == 40)
                    {
                        Thread.SpinWait(20_000);
                    }
                    throw new InvalidOperationException(n.Id.ToString(CultureInfo.InvariantCulture));
                }
            }), 50, 4, Token));
            Assert.Equal("40", e.Message);
        }
    }

    [Fact]
    public async Task Cancellation_ends_the_read()
    {
        byte[] input = Numbered(50_000);
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SimdJsonLines.ForEachAsync<Node>(input, _ => Assert.Fail("read"), cancellationToken: canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (Node? _ in SimdJsonLines.DeserializeAsync<Node>(input, cancellationToken: canceled.Token))
            {
                Assert.Fail("read");
            }
        });

        using var during = new CancellationTokenSource();
        int read = 0, whenCanceled = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SimdJsonLines.ForEachAsync<Node>(input, _ =>
        {
            if (Interlocked.Increment(ref read) == 100)
            {
                during.Cancel();
                whenCanceled = Volatile.Read(ref read);
            }
        }, 2, during.Token));
        Assert.InRange(read, whenCanceled, whenCanceled + 1); // the other task had one value in hand at most

        using var later = new CancellationTokenSource();
        read = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (Node? _ in SimdJsonLines.DeserializeAsync<Node>(input, cancellationToken: Token).WithCancellation(later.Token))
            {
                if (++read == 100)
                {
                    await later.CancelAsync();
                }
            }
        });
        Assert.InRange(read, 100, 49_999);
    }

    [Fact]
    public async Task An_enumeration_that_stops_leaves_no_task_behind()
    {
        byte[] input = Encoding.UTF8.GetBytes(string.Concat([.. Enumerable.Repeat("[1,2]\n", 100), .. Enumerable.Repeat("{   }\n", 10_000)]));
        IAsyncEnumerator<Counted?> values = SimdJsonLines.DeserializeBlocksAsync<Counted>(input, 600, 2, Token).GetAsyncEnumerator(Token);
        int before = Counted.Read;
        Counted.Objects.Reset();
        Task end;
        try
        {
            Assert.True(await values.MoveNextAsync());
            Assert.True(SpinWait.SpinUntil(() => Counted.Read > before + 100, TimeSpan.FromSeconds(30))); // the second block
            end = values.DisposeAsync().AsTask();
            await Task.Delay(50, Token);
            Assert.False(end.IsCompleted); // it reads the input still
        }
        finally
        {
            Counted.Objects.Set();
        }
        await end;
        int read = Counted.Read;
        Assert.InRange(read, before + 101, before + 102); // the values in hand, and no other
        await Task.Delay(20, Token);
        Assert.Equal(read, Counted.Read);
    }

    [Fact]
    public async Task Arguments_are_checked_at_once()
    {
        // Before a task is returned: not when it is awaited.
        AssertThrowsAtOnce<ArgumentOutOfRangeException>(() => _ = SimdJsonLines.DeserializeAsync<Node>(default, 0, Token));
        AssertThrowsAtOnce<ArgumentOutOfRangeException>(() => _ = SimdJsonLines.ForEachAsync<Node>(default, _ => { }, -2, Token));
        AssertThrowsAtOnce<ArgumentNullException>(() => _ = SimdJsonLines.ForEachAsync<Node>(default, null!, cancellationToken: Token));
        AssertThrowsAtOnce<ArgumentNullException>(() => _ = SimdJsonLines.ForEachElementAsync(default, null!, cancellationToken: Token));
        await SimdJsonLines.ForEachAsync<Node>(default, _ => Assert.Fail("read"), cancellationToken: Token);

        static void AssertThrowsAtOnce<TException>(Action call)
            where TException : Exception
            => Assert.Throws<TException>(call);
    }
}
