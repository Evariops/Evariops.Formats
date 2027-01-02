using System.Buffers;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>A page header's fields in any order, as Thrift allows, and the one struct its type asks for.</summary>
public sealed class PageHeaderTests
{
    public static TheoryData<PageType, short> Kinds => new() { { PageType.DataPage, 5 }, { PageType.DictionaryPage, 7 }, { PageType.DataPageV2, 8 } };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ReadsItsKindsStructWhereverItLies(PageType type, short kind)
    {
        PageHeader usual = PageHeader.Read(Header(type, before: false, kind));
        PageHeader early = PageHeader.Read(Header(type, before: true, kind));
        Assert.Equal((type, 7, ParquetEncoding.Plain), (usual.Type, usual.ValueCount, usual.Encoding));
        Assert.Equal((usual.Type, usual.ValueCount, usual.Encoding), (early.Type, early.ValueCount, early.Encoding));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void RefusesAPageWithoutTheStructOfItsKindOrWithAnothersBesideIt(PageType type, short kind)
    {
        foreach (bool before in new[] { false, true })
        {
            Assert.Throws<ParquetFormatException>(() => PageHeader.Read(Header(type, before)));
            foreach (short other in new short[] { 5, 7, 8 })
            {
                if (other != kind)
                {
                    Assert.Throws<ParquetFormatException>(() => PageHeader.Read(Header(type, before, other)));
                    Assert.Throws<ParquetFormatException>(() => PageHeader.Read(Header(type, before, kind, other)));
                }
            }
        }
    }

    /// <summary>A header of <paramref name="type"/> with the structs of <paramref name="kinds"/>, by their field ids, before its type and sizes or after.</summary>
    private static byte[] Header(PageType type, bool before, params short[] kinds)
    {
        ArrayBufferWriter<byte> output = new();
        ThriftCompactWriter writer = new(output);
        short saved = writer.BeginStruct();
        if (before)
        {
            Structs(ref writer, kinds);
        }

        writer.WriteI32Field(1, (int)type);
        writer.WriteI32Field(2, 0);
        writer.WriteI32Field(3, 0);
        if (!before)
        {
            Structs(ref writer, kinds);
        }

        writer.EndStruct(saved);
        writer.Flush();
        return output.WrittenSpan.ToArray();

        static void Structs(ref ThriftCompactWriter writer, short[] kinds)
        {
            foreach (short kind in kinds)
            {
                // A count, its encoding or a null count of 0, and the rest 0: enough fields for any of the three.
                short own = writer.BeginStructField(kind);
                writer.WriteI32Field(1, 7);
                for (short id = 2; id <= (kind == 5 ? 4 : kind == 7 ? 2 : 6); id++)
                {
                    writer.WriteI32Field(id, 0);
                }

                writer.EndStruct(own);
            }
        }
    }
}
