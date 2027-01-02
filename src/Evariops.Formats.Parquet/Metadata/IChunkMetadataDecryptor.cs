using System;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>
/// Decrypts the metadata of a column chunk encrypted with its column's key, for a <see cref="ChunkDirectory"/>: where the keys
/// come from, and how they are held, is its caller's.
/// </summary>
public interface IChunkMetadataDecryptor
{
    /// <summary>
    /// The plaintext of <paramref name="chunk"/>'s <see cref="ColumnChunkMetadata.EncryptedMetadata"/>, a range of
    /// <paramref name="footer"/>'s bytes; null when there is no key for it. The directory keeps it, and may ask for one chunk
    /// from several threads at once.
    /// </summary>
    /// <param name="footer">The footer the chunk is of.</param>
    /// <param name="rowGroup">The chunk's row group.</param>
    /// <param name="column">The chunk's column.</param>
    /// <param name="chunk">What the footer says of the chunk in plaintext.</param>
    ReadOnlyMemory<byte>? Decrypt(ParquetFooter footer, int rowGroup, int column, in ColumnChunkMetadata chunk);
}
