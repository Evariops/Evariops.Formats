using System.IO.Pipelines;
using Microsoft.AspNetCore.Http;

namespace Evariops.Formats.SimdJson.AspNetCore.Internal;

/// <summary>Writes response bodies with SimdJson, straight into the pipes of ASP.NET Core.</summary>
/// <remarks>
/// A pipe does not take bytes back. When a value fails to write (a property that throws, too deep a nesting) after some of
/// its bytes went to the pipe, the exception handler's answer would follow them in the same response: the connection is
/// aborted instead, as the server does once a response has started. Before that, the exception alone comes out, and the
/// handler answers as usual.
/// </remarks>
internal static class ResponseBodies
{
    /// <summary>The bytes after which a sequence is sent: the response holds at most about this much.</summary>
    internal const int FlushBytes = 64 * 1024;

    internal const string ContentType = "application/json; charset=utf-8";

    /// <summary>Writes a value straight into the response's pipe, then sends it.</summary>
    public static async Task WriteAsync<T>(HttpResponse response, T? value, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
    {
        response.ContentType ??= ContentType;
        PipeWriter body = response.BodyWriter;
        long before = Unflushed(body);
        try
        {
            Write(body, value);
        }
        catch
        {
            AbortIfPartial(response, before);
            throw;
        }
        await body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void Write<T>(PipeWriter body, T? value)
        where T : ISimdJsonSerializable<T>
    {
        var writer = new SimdJsonWriter(body);
        T.WriteJson(ref writer, value);
        writer.Flush();
    }

    /// <summary>Writes a JSON array, sent whenever <see cref="FlushBytes"/> are waiting.</summary>
    public static async Task WriteArrayAsync<T>(HttpResponse response, IEnumerable<T?> values, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
    {
        PipeWriter body = response.BodyWriter;
        long before = Unflushed(body);
        bool first = true, sent = false;
        try
        {
            using IEnumerator<T?> items = values.GetEnumerator();
            while (WriteItems(response, body, items, ref first))
            {
                sent = true;
                FlushResult flushed = await body.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (flushed.IsCanceled || flushed.IsCompleted)
                {
                    return;   // nobody reads the response any more
                }
            }
        }
        catch
        {
            AbortIfPartial(response, before, sent);
            throw;
        }
        await body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes items until enough bytes are waiting, or the end of the array.</summary>
    /// <returns>Whether there may be more items.</returns>
    private static bool WriteItems<T>(HttpResponse response, PipeWriter body, IEnumerator<T?> items, ref bool first)
        where T : ISimdJsonSerializable<T>
    {
        // The first item before anything of the response: a query that fails at once is an ordinary error.
        bool any = items.MoveNext();
        response.ContentType ??= ContentType;
        var writer = new SimdJsonWriter(body);
        for (; any; any = items.MoveNext())
        {
            writer.WriteRaw(first ? "["u8 : ","u8);
            first = false;
            T.WriteJson(ref writer, items.Current);
            if (IsFull(body, writer.BytesPending))
            {
                writer.Flush();
                return true;
            }
        }
        writer.WriteRaw(first ? "[]"u8 : "]"u8);
        writer.Flush();
        return false;
    }

    /// <summary>
    /// Writes a JSON array, sent whenever <see cref="FlushBytes"/> are waiting, and whenever the source makes the response
    /// wait: the client gets each item when there is one.
    /// </summary>
    public static async Task WriteArrayAsync<T>(HttpResponse response, IAsyncEnumerable<T?> values, CancellationToken cancellationToken)
        where T : ISimdJsonSerializable<T>
    {
        PipeWriter body = response.BodyWriter;
        long before = Unflushed(body);
        bool first = true, waiting = false, full = false, sent = false;
        try
        {
            IAsyncEnumerator<T?> items = values.GetAsyncEnumerator(cancellationToken);
            await using (items.ConfigureAwait(false))
            {
                while (true)
                {
                    Task<bool> next = items.MoveNextAsync().AsTask();
                    if (full || (waiting && !next.IsCompleted))
                    {
                        sent = true;
                        waiting = false;
                        bool gone = true;
                        try
                        {
                            FlushResult flushed = await body.FlushAsync(cancellationToken).ConfigureAwait(false);
                            gone = flushed.IsCanceled || flushed.IsCompleted;
                        }
                        finally
                        {
                            if (gone)
                            {
                                // A source at work cannot be disposed of: let it finish first.
                                await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                            }
                        }
                        if (gone)
                        {
                            return;   // nobody reads the response any more
                        }
                    }
                    // The first item before anything of the response: a query that fails at once is an ordinary error.
                    if (!await next.ConfigureAwait(false))
                    {
                        break;
                    }
                    full = WriteItem(response, body, items.Current, first);
                    first = false;
                    waiting = true;
                }
            }
            WriteEnd(response, body, first);
        }
        catch
        {
            AbortIfPartial(response, before, sent);
            throw;
        }
        await body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    // The writer is a ref struct, which cannot live across an await: one per value.
    private static bool WriteItem<T>(HttpResponse response, PipeWriter body, T? value, bool first)
        where T : ISimdJsonSerializable<T>
    {
        response.ContentType ??= ContentType;
        var writer = new SimdJsonWriter(body);
        writer.WriteRaw(first ? "["u8 : ","u8);
        T.WriteJson(ref writer, value);
        bool full = IsFull(body, writer.BytesPending);
        writer.Flush();
        return full;
    }

    private static void WriteEnd(HttpResponse response, PipeWriter body, bool empty)
    {
        response.ContentType ??= ContentType;
        var writer = new SimdJsonWriter(body);
        writer.WriteRaw(empty ? "[]"u8 : "]"u8);
        writer.Flush();
    }

    /// <summary>Whether enough bytes are waiting to be sent. A pipe that does not count them is sent every item.</summary>
    private static bool IsFull(PipeWriter body, int pending)
        => !body.CanGetUnflushedBytes || body.UnflushedBytes + pending >= FlushBytes;

    private static long Unflushed(PipeWriter body) => body.CanGetUnflushedBytes ? body.UnflushedBytes : 0;

    /// <summary>Aborts the connection when a part of the JSON is in the response already (see the remarks of this class).</summary>
    private static void AbortIfPartial(HttpResponse response, long before, bool sent = false)
    {
        PipeWriter body = response.BodyWriter;
        if (sent || !body.CanGetUnflushedBytes || body.UnflushedBytes != before)
        {
            response.HttpContext.Abort();
        }
    }
}
