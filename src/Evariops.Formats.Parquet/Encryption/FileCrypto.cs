using System;
using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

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
    public byte[] KeyMetadata { get; init; } = [];

    /// <summary>Reads an <c>EncryptionAlgorithm</c> union, the reader at its first field; the key's metadata, which lies beside it, is not its.</summary>
    internal static FileCrypto ReadAlgorithm(ref ThriftCompactReader reader)
    {
        FileCrypto? crypto = null;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            if (id is Ids.EncryptionAlgorithm.AesGcmV1 or Ids.EncryptionAlgorithm.AesGcmCtrV1 && type == ThriftType.Struct && crypto is null)
            {
                crypto = ReadAes(ref reader, ctr: id == Ids.EncryptionAlgorithm.AesGcmCtrV1);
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
                case Ids.FileCryptoMetaData.EncryptionAlgorithm:
                    ThriftCompactReader.Expect(type, ThriftType.Struct);
                    crypto = ReadAlgorithm(ref reader);
                    break;
                case Ids.FileCryptoMetaData.KeyMetadata:
                    keyMetadata = reader.ReadBinary(type).ToArray();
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

        return crypto.Of(keyMetadata);
    }

    /// <summary>This algorithm, under the footer's key that <paramref name="keyMetadata"/> names.</summary>
    internal FileCrypto Of(byte[] keyMetadata) => new()
    {
        Ctr = Ctr,
        AadPrefix = AadPrefix,
        AadFileUnique = AadFileUnique,
        SupplyAadPrefix = SupplyAadPrefix,
        KeyMetadata = keyMetadata,
    };

    /// <summary>Writes this as the <c>FileCryptoMetaData</c> that precedes an encrypted footer.</summary>
    public void WriteFileCryptoMetaData(ref ThriftCompactWriter writer)
    {
        short saved = writer.BeginStruct();
        WriteAlgorithm(ref writer, Ids.FileCryptoMetaData.EncryptionAlgorithm);
        if (KeyMetadata.Length > 0)
        {
            writer.WriteBinaryField(Ids.FileCryptoMetaData.KeyMetadata, KeyMetadata);
        }

        writer.EndStruct(saved);
    }

    /// <summary>Writes the <c>EncryptionAlgorithm</c> union as field <paramref name="id"/>.</summary>
    internal void WriteAlgorithm(ref ThriftCompactWriter writer, short id)
    {
        short union = writer.BeginStructField(id);
        short member = writer.BeginStructField(Ctr ? Ids.EncryptionAlgorithm.AesGcmCtrV1 : Ids.EncryptionAlgorithm.AesGcmV1);
        if (AadPrefix is { } prefix)
        {
            writer.WriteBinaryField(Ids.AesAlgorithm.AadPrefix, prefix);
        }

        writer.WriteBinaryField(Ids.AesAlgorithm.AadFileUnique, AadFileUnique);
        if (SupplyAadPrefix)
        {
            writer.WriteBooleanField(Ids.AesAlgorithm.SupplyAadPrefix, true);
        }

        writer.EndStruct(member);
        writer.EndStruct(union);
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
                case Ids.AesAlgorithm.AadPrefix:
                    prefix = AadPart(reader.ReadBinary(type), "aad_prefix");
                    break;
                case Ids.AesAlgorithm.AadFileUnique:
                    unique = AadPart(reader.ReadBinary(type), "aad_file_unique");
                    break;
                case Ids.AesAlgorithm.SupplyAadPrefix:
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
