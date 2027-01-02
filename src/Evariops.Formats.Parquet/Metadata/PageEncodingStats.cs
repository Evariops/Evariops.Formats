using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>How many pages of a kind and an encoding a chunk holds: what tells a reader that every data page is codes.</summary>
/// <param name="Type">The pages' kind.</param>
/// <param name="Encoding">The encoding of their values.</param>
/// <param name="Count">The pages.</param>
public readonly record struct PageEncodingStats(PageType Type, ParquetEncoding Encoding, int Count)
{
    /// <summary>Reads one: every field the standard requires, or a file whose statistics nobody can count on.</summary>
    internal static PageEncodingStats Read(ref ThriftCompactReader reader)
    {
        const uint Required = (1u << Ids.PageEncodingStats.PageType) | (1u << Ids.PageEncodingStats.Encoding) | (1u << Ids.PageEncodingStats.Count);
        int pageType = 0, encoding = 0, count = 0;
        uint read = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.PageEncodingStats.PageType:
                    pageType = reader.ReadI32(type);
                    break;
                case Ids.PageEncodingStats.Encoding:
                    encoding = reader.ReadI32(type);
                    break;
                case Ids.PageEncodingStats.Count:
                    count = reader.ReadI32(type);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, Required, "A count of a chunk's pages lacks their kind, their encoding or their number.");
        return new PageEncodingStats((PageType)pageType, (ParquetEncoding)encoding, count);
    }

    internal void Write(ref ThriftCompactWriter writer)
    {
        short saved = writer.BeginStruct();
        writer.WriteI32Field(Ids.PageEncodingStats.PageType, (int)Type);
        writer.WriteI32Field(Ids.PageEncodingStats.Encoding, (int)Encoding);
        writer.WriteI32Field(Ids.PageEncodingStats.Count, Count);
        writer.EndStruct(saved);
    }
}
