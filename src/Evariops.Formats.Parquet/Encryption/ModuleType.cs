namespace Evariops.Formats.Parquet.Encryption;

/// <summary>The kinds of module the standard's AAD suffix names, by their byte.</summary>
public enum ModuleType : byte
{
    /// <summary>The footer.</summary>
    Footer = 0,

    /// <summary>A chunk's metadata.</summary>
    ColumnMetaData = 1,

    /// <summary>A data page's body.</summary>
    DataPage = 2,

    /// <summary>A dictionary page's body.</summary>
    DictionaryPage = 3,

    /// <summary>A data page's header.</summary>
    DataPageHeader = 4,

    /// <summary>A dictionary page's header.</summary>
    DictionaryPageHeader = 5,

    /// <summary>A chunk's column index.</summary>
    ColumnIndex = 6,

    /// <summary>A chunk's offset index.</summary>
    OffsetIndex = 7,

    /// <summary>A Bloom filter's header.</summary>
    BloomFilterHeader = 8,

    /// <summary>A Bloom filter's bits.</summary>
    BloomFilterBitset = 9,
}
