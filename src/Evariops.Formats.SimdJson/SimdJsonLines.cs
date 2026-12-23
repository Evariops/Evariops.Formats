using System.Runtime.CompilerServices;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

/// <summary>
/// Reads newline-delimited JSON (NDJSON, JSON Lines) on several cores: the input is cut at its newlines into blocks, which
/// tasks read side by side, each with a parser of its own.
/// </summary>
/// <remarks>
/// <para>
/// Each document is on one line. This is what a cut needs, and what tells these methods from
/// <see cref="SimdJsonParser.ParseMany"/> and <see cref="SimdJsonParser.DeserializeMany{T}"/>, which also read documents that
/// spread over several lines, on the core of their caller. What a call returns depends neither on the number of tasks nor on
/// where the blocks end.
/// </para>
/// <para>
/// When a line cannot be read, the exception has its number in its message, and it is always that of the first such line:
/// the documents before it are read first. The methods read the input until their task, or their enumeration, has ended:
/// keep it unchanged until then.
/// </para>
/// </remarks>
public static class SimdJsonLines
{
    /// <summary>
    /// The bytes of a block, up to the end of the line that it ends in. Large enough for a task to be nothing next to it,
    /// and small enough for it and what its parser writes to stay in the L2 cache.
    /// </summary>
    internal const int BlockSize = 1 << 17;

    /// <summary>
    /// Reads the lines as values of type <typeparamref name="T"/>, in their order, while tasks read ahead: two blocks each at
    /// most, so that a slow caller does not fill the memory.
    /// </summary>
    /// <typeparam name="T">The type of the values, marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="utf8Lines">The documents, one per line (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="maxDegreeOfParallelism">The number of tasks at most; -1, the default, for one per processor.</param>
    /// <param name="cancellationToken">Ends the read.</param>
    /// <returns>The values, <c>null</c> for the lines that are a JSON <c>null</c>. The lines that are empty are skipped.</returns>
    /// <exception cref="SimdJsonException">A line does not read as a <typeparamref name="T"/>. Thrown by the enumeration, after the values before it.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDegreeOfParallelism"/> is 0, or less than -1.</exception>
    public static IAsyncEnumerable<T?> DeserializeAsync<T>(ReadOnlyMemory<byte> utf8Lines, int maxDegreeOfParallelism = -1,
        CancellationToken cancellationToken = default)
        where T : ISimdJsonSerializable<T>
        => DeserializeBlocksAsync<T>(utf8Lines, BlockSize, TasksOf(maxDegreeOfParallelism), cancellationToken);

    /// <summary>
    /// Reads the lines as values of type <typeparamref name="T"/>, and gives each of them to <paramref name="body"/> on the
    /// task that has read it: in no order, and several at a time. The fastest way when the order does not matter, since no task
    /// waits for another.
    /// </summary>
    /// <typeparam name="T">The type of the values, marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="utf8Lines">The documents, one per line (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="body">Called for each value, by several tasks at a time.</param>
    /// <param name="maxDegreeOfParallelism">The number of tasks at most; -1, the default, for one per processor.</param>
    /// <param name="cancellationToken">Ends the read.</param>
    /// <returns>A task that ends once no task calls <paramref name="body"/> any more.</returns>
    /// <exception cref="SimdJsonException">A line does not read as a <typeparamref name="T"/>. Every line before it has been given to <paramref name="body"/>, and maybe some after it.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDegreeOfParallelism"/> is 0, or less than -1.</exception>
    public static Task ForEachAsync<T>(ReadOnlyMemory<byte> utf8Lines, Action<T?> body, int maxDegreeOfParallelism = -1,
        CancellationToken cancellationToken = default)
        where T : ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(body);
        return ReadBlocksAsync(utf8Lines, new LineValues<T>(body), BlockSize, TasksOf(maxDegreeOfParallelism), cancellationToken);
    }

    /// <summary>
    /// Parses the lines, and gives each document to <paramref name="body"/> on the task that has parsed it: in no order, and
    /// several at a time.
    /// </summary>
    /// <param name="utf8Lines">The documents, one per line (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="body">
    /// Called for each document, by several tasks at a time. The document is valid until it returns: copy what it keeps.
    /// </param>
    /// <param name="maxDegreeOfParallelism">The number of tasks at most; -1, the default, for one per processor.</param>
    /// <param name="cancellationToken">Ends the read.</param>
    /// <returns>A task that ends once no task calls <paramref name="body"/> any more.</returns>
    /// <exception cref="SimdJsonException">A line is not valid JSON. Every line before it has been given to <paramref name="body"/>, and maybe some after it.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDegreeOfParallelism"/> is 0, or less than -1.</exception>
    public static Task ForEachElementAsync(ReadOnlyMemory<byte> utf8Lines, Action<SimdJsonElement> body, int maxDegreeOfParallelism = -1,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        return ReadBlocksAsync(utf8Lines, new LineElements(body), BlockSize, TasksOf(maxDegreeOfParallelism), cancellationToken);
    }

    // ------------------------------------------------------------------ internals

    private static int TasksOf(int maxDegreeOfParallelism)
    {
        ArgumentOutOfRangeException.ThrowIfZero(maxDegreeOfParallelism);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDegreeOfParallelism, -1);
        return maxDegreeOfParallelism < 0 ? Environment.ProcessorCount : maxDegreeOfParallelism;
    }

    /// <summary>The public method of the same purpose, with the size of the blocks (tests).</summary>
    internal static async Task ReadBlocksAsync(ReadOnlyMemory<byte> utf8Lines, ILineDocuments documents, int blockSize, int tasks,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var blocks = new LineBlocks(utf8Lines, blockSize);
        var running = new Task[Math.Min(tasks, blocks.CountAtMost)];
        for (int i = 0; i < running.Length; i++)
        {
            running[i] = Task.Run(ReadNextBlocksAsync, CancellationToken.None);
        }
        await Task.WhenAll(running).ConfigureAwait(false);
        blocks.ReleaseParsers();
        blocks.ThrowIfFailed(int.MaxValue);
        if (!blocks.AreAllRead)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        async Task ReadNextBlocksAsync()
        {
            SimdJsonParser parser = blocks.RentParser();
            while (!cancellationToken.IsCancellationRequested && blocks.TryTake(out LineBlock block))
            {
                blocks.Read(block, parser, documents, cancellationToken);
                // Between two blocks, the thread is for whoever waits for one: a large input would hold it for long.
                await Task.Yield();
            }
            blocks.ReturnParser(parser);
        }
    }

    /// <summary>The public method of the same purpose, with the size of the blocks (tests).</summary>
    internal static async IAsyncEnumerable<T?> DeserializeBlocksAsync<T>(ReadOnlyMemory<byte> utf8Lines, int blockSize, int tasks,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var blocks = new LineBlocks(utf8Lines, blockSize);
        tasks = Math.Min(tasks, blocks.CountAtMost);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var turns = new SemaphoreSlim(tasks);
        var ahead = new Queue<Task<List<T?>>>(2 * tasks);
        try
        {
            for (int index = 0; ; index++)
            {
                while (ahead.Count < 2 * tasks && blocks.TryTake(out LineBlock block))
                {
                    // The turns are asked for here, in the order of the blocks: the caller waits for the first one.
                    ahead.Enqueue(ReadBlockAsync(block, turns.WaitAsync(CancellationToken.None)));
                }
                if (!ahead.TryDequeue(out Task<List<T?>>? first))
                {
                    break;
                }
                foreach (T? value in await first.ConfigureAwait(false))
                {
                    yield return value;
                }
                cancellationToken.ThrowIfCancellationRequested();
                blocks.ThrowIfFailed(index);
            }
        }
        finally
        {
            // The input is the caller's again: nothing may still read it.
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(ahead).ConfigureAwait(false);
            blocks.ReleaseParsers();
        }

        async Task<List<T?>> ReadBlockAsync(LineBlock block, Task turn)
        {
            var values = new List<T?>();
            await turn.ConfigureAwait(ConfigureAwaitOptions.ForceYielding); // on a task of its own, whether it waited or not
            if (!stop.IsCancellationRequested)
            {
                SimdJsonParser parser = blocks.RentParser();
                blocks.Read(block, parser, new LineValues<T>(values.Add), stop.Token);
                blocks.ReturnParser(parser);
            }
            turns.Release();
            return values;
        }
    }
}
