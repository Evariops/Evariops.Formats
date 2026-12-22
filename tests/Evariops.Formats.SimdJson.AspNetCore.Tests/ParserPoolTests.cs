using System.Text;
using Evariops.Formats.SimdJson.AspNetCore.Internal;

namespace Evariops.Formats.SimdJson.AspNetCore.Tests;

public class ParserPoolTests
{
    private static SimdJsonParser Used(ParserPool pool, int bytes)
    {
        SimdJsonParser parser = pool.Rent();
        parser.Parse(Encoding.ASCII.GetBytes("\"" + new string('a', bytes - 2) + "\""));
        return parser;
    }

    [Fact]
    public void A_parser_is_kept_within_the_budget()
    {
        var pool = new ParserPool(10 << 20, 4);
        SimdJsonParser small = Used(pool, 1000), large = Used(pool, 10 << 20);
        Assert.NotSame(small, large);
        pool.Return(small);
        Assert.Equal(small.RetainedBytes, pool.RetainedBytes);
        pool.Return(large);   // over the budget by itself
        Assert.Equal(small.RetainedBytes, pool.RetainedBytes);
        Assert.Same(small, pool.Rent());
        Assert.Equal(0, pool.RetainedBytes);

        pool.MaxRetainedBytes = 1 << 30;
        pool.Return(large);
        Assert.Same(large, pool.Rent());
    }

    [Fact]
    public void A_lower_budget_drops_parsers_at_once()
    {
        var pool = new ParserPool(1 << 30, 4);
        SimdJsonParser[] parsers = Enumerable.Range(0, 4).Select(_ => Used(pool, 100_000)).ToArray();
        foreach (SimdJsonParser parser in parsers)
        {
            pool.Return(parser);
        }
        long each = parsers[0].RetainedBytes;
        Assert.Equal(4 * each, pool.RetainedBytes);
        pool.MaxRetainedBytes = 2 * each;
        Assert.Equal(2 * each, pool.RetainedBytes);
        pool.MaxRetainedBytes = 0;
        Assert.Equal(0, pool.RetainedBytes);
        pool.Return(parsers[0]);
        Assert.NotSame(parsers[0], pool.Rent());
    }

    [Fact]
    public void Threads_share_the_pool()
    {
        var pool = new ParserPool(1 << 30, 4);
        Parallel.For(0, 10_000, i =>
        {
            SimdJsonParser parser = pool.Rent();
            Assert.Equal(i, parser.Parse(Encoding.ASCII.GetBytes($"[{i}]"))[0].GetInt32());
            pool.Return(parser);
        });
        var kept = new HashSet<SimdJsonParser>();
        while (pool.RetainedBytes > 0)
        {
            Assert.True(kept.Add(pool.Rent()));
        }
        Assert.InRange(kept.Count, 1, 4);
    }

    [Fact]
    public void The_budget_of_the_requests_is_a_setting()
    {
        Assert.Equal(128 << 20, SimdJsonRequestParsers.MaxRetainedBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => SimdJsonRequestParsers.MaxRetainedBytes = -1);
        SimdJsonRequestParsers.MaxRetainedBytes = 256 << 20;
        try
        {
            Assert.Equal(256 << 20, ParserPool.Shared.MaxRetainedBytes);
            Assert.InRange(SimdJsonRequestParsers.RetainedBytes, 0, 256 << 20);
        }
        finally
        {
            SimdJsonRequestParsers.MaxRetainedBytes = 128 << 20;
        }
    }
}
