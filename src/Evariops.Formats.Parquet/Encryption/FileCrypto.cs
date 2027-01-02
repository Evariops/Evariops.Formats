using System;
using Evariops.Formats.Parquet.Thrift;

namespace Evariops.Formats.Parquet.Encryption;

/// <summary>
/// A file's encryption algorithm and what its AAD is made of, as its <c>FileCryptoMetaData</c> or its
/// plaintext footer gives them, with the metadata of the footer's key.
/// </summary>
public sealed class FileCrypto
{
    /// <summary>
    /// The most bytes the file may store for either part of the AAD, its prefix or its unique bytes. A
    /// writer stores a file name or an id as the prefix and eight random bytes as the unique part; the
    /// AAD is copied into every module's authentication, so a part the file makes large would cost
    /// that much a page.
    /// </summary>
    public const int MaxAadPartBytes = 64 * 1024;

    /// <summary>Whether the pages are encrypted in counter mode: <c>AES_GCM_CTR_V1</c>.</summary>
    public bool Ctr { get; init; }

    /// <summary>The AAD prefix the file stores, or null.</summary>
    public byte[]? AadPrefix { get; init; }

    /// <summary>The AAD's part unique to the file.</summary>
    public byte[] AadFileUnique { get; init; } = [];

    /// <summary>Whether a reader must supply the AAD prefix, which the file does not store.</summary>
    public bool SupplyAadPrefix { get; init; }

    /// <summary>The metadata of the key that encrypts or signs the footer.</summary>
    public byte[] KeyMetadata { get; set; } = [];

    /// <summary>Reads an <c>EncryptionAlgorithm</c> union, the reader at its first field.</summary>
    public static FileCrypto ReadAlgorithm(ref ThriftCompactReader reader)
    {
        FileCrypto? crypto = null;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            if (id is 1 or 2 && type == ThriftType.Struct && crypto is null)
            {
                crypto = ReadAes(ref reader, ctr: id == 2);
            }
            else
            {
                if (type == ThriftType.Struct)
                {
                    throw new ParquetUnsupportedException(id.ToString(System.Globalization.CultureInfo.InvariantCulture), ParquetComponentKind.Encryption,
                        "The file is encrypted by an algorithm the standard does not define; AES_GCM_V1 and AES_GCM_CTR_V1 are read.");
                }

                reader.Skip(type);
            }
        }

        reader.ExitStruct(saved);
        return crypto ?? ParquetThrow.Format<FileCrypto>("An encryption algorithm names no algorithm.");
    }

    /// <summary>Reads a <c>FileCryptoMetaData</c> at the start of <paramref name="bytes"/>; its length in <paramref name="length"/>.</summary>
    public static FileCrypto ReadFileCryptoMetaData(ReadOnlySpan<byte> bytes, out int length)
    {
        ThriftCompactReader reader = new(bytes);
        FileCrypto? crypto = null;
        byte[] keyMetadata = [];
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            switch (id)
            {
                case 1 when type == ThriftType.Struct:
                    crypto = ReadAlgorithm(ref reader);
                    break;
                case 2 when type == ThriftType.Binary:
                    keyMetadata = reader.ReadBinary().ToArray();
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        length = reader.Position;
        if (crypto is null)
        {
            ParquetThrow.Format("The file's crypto metadata names no encryption algorithm.");
        }

        crypto.KeyMetadata = keyMetadata;
        return crypto;
    }

    private static FileCrypto ReadAes(ref ThriftCompactReader reader, bool ctr)
    {
        byte[]? prefix = null;
        byte[] unique = [];
        bool supply = false;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            switch (id)
            {
                case 1 when type == ThriftType.Binary:
                    prefix = AadPart(reader.ReadBinary(), "aad_prefix");
                    break;
                case 2 when type == ThriftType.Binary:
                    unique = AadPart(reader.ReadBinary(), "aad_file_unique");
                    break;
                case 3:
                    supply = ThriftCompactReader.BooleanField(type);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        return new FileCrypto { Ctr = ctr, AadPrefix = prefix, AadFileUnique = unique, SupplyAadPrefix = supply };
    }

    private static byte[] AadPart(ReadOnlySpan<byte> part, string name)
    {
        if (part.Length > MaxAadPartBytes)
        {
            ParquetThrow.Format($"The file's {name} is {part.Length} bytes, past the {MaxAadPartBytes} a reader takes.");
        }

        return part.ToArray();
    }
}
