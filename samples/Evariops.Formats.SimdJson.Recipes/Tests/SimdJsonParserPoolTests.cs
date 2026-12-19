using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes.Tests;

public class SimdJsonParserPoolTests
{
    [Fact]
    public void A_returned_parser_is_rented_again()
    {
        var pool = new SimdJsonParserPool(size: 2);
        SimdJsonParser parser = pool.Rent();
        parser.Parse("""{"a":1}"""u8);
        pool.Return(parser);
        Assert.Same(parser, pool.Rent());
    }

    [Fact]
    public void A_parser_above_the_cap_is_dropped()
    {
        var pool = new SimdJsonParserPool(maxRetainedBytes: 1 << 20, size: 2);
        SimdJsonParser parser = pool.Rent();
        parser.Parse(Data.BatchJson(500_000, out _));   // about 5 MB of buffers
        Assert.True(parser.RetainedBytes > 1 << 20);
        pool.Return(parser);
        Assert.NotSame(parser, pool.Rent());
    }

    [Fact]
    public void The_budget_holds_for_all_the_parsers_together()
    {
        byte[] json = Data.BatchJson(100_000, out _);   // about 1 MB of buffers per parser
        var probe = new SimdJsonParser();
        probe.Parse(json);
        var pool = new SimdJsonParserPool(maxRetainedBytes: 2 * probe.RetainedBytes + 1000, size: 8);

        SimdJsonParser[] parsers = [pool.Rent(), pool.Rent(), pool.Rent()];
        foreach (SimdJsonParser parser in parsers)
        {
            parser.Parse(json);
        }
        foreach (SimdJsonParser parser in parsers)
        {
            pool.Return(parser);
        }
        Assert.Equal(2 * probe.RetainedBytes, pool.RetainedBytes);   // two kept, the third over the budget

        Assert.Contains(pool.Rent(), parsers);
        Assert.Contains(pool.Rent(), parsers);
        Assert.Equal(0, pool.RetainedBytes);
        Assert.DoesNotContain(pool.Rent(), parsers);
    }

    [Fact]
    public void Two_rented_parsers_keep_two_documents_valid_at_once()
    {
        var pool = new SimdJsonParserPool();
        SimdJsonParser left = pool.Rent(), right = pool.Rent();
        try
        {
            SimdJsonElement before = left.Parse("""{"replicas":1,"image":"a"}"""u8);
            SimdJsonElement after = right.Parse("""{"replicas":3,"image":"a"}"""u8);
            Assert.NotEqual(before["replicas"u8].GetInt64(), after["replicas"u8].GetInt64());
            Assert.True(before["image"u8].ValueEquals(after["image"u8].GetUtf8String()));
        }
        finally
        {
            pool.Return(left);
            pool.Return(right);
        }
    }

    [Fact]
    public void Threads_share_the_pool()
    {
        var pool = new SimdJsonParserPool(size: 4);
        byte[] json = Data.BatchJson(10_000, out int count);
        Parallel.For(0, 1000, _ =>
        {
            SimdJsonParser parser = pool.Rent();
            try
            {
                Assert.Equal(count, parser.Deserialize<Batch>(json)!.Items!.Count);
            }
            finally
            {
                pool.Return(parser);
            }
        });
    }
}
