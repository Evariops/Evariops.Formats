using System;
using System.Buffers.Binary;

namespace Evariops.Formats.Parquet.Encryption;

/// <summary>
/// A module's AAD: the file's prefix, its unique part, the module's type, and the row group, column
/// and page ordinals the type takes, each two bytes little-endian.
/// </summary>
public static class ModuleAad
{
    /// <summary>The most bytes an AAD's suffix past the file's own parts takes.</summary>
    public const int SuffixBytes = 7;

    /// <summary>
    /// Writes the AAD of a module of <paramref name="type"/> into <paramref name="into"/>: the row
    /// group and column ordinals unless the module is the footer, the page ordinal for a data page and
    /// its header. An ordinal is cut to its low 16 bits, as the standard's 2-byte short.
    /// </summary>
    public static int Write(Span<byte> into, ReadOnlySpan<byte> file, ModuleType type, int rowGroup, int column, int page)
    {
        file.CopyTo(into);
        int at = file.Length;
        into[at++] = (byte)type;
        if (type == ModuleType.Footer)
        {
            return at;
        }

        BinaryPrimitives.WriteInt16LittleEndian(into[at..], unchecked((short)rowGroup));
        BinaryPrimitives.WriteInt16LittleEndian(into[(at + 2)..], unchecked((short)column));
        at += 4;
        if (type is ModuleType.DataPage or ModuleType.DataPageHeader)
        {
            BinaryPrimitives.WriteInt16LittleEndian(into[at..], unchecked((short)page));
            at += 2;
        }

        return at;
    }
}
