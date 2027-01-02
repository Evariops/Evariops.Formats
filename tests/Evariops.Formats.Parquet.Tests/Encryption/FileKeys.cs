using System.Text;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>
/// A file's keys by the name its key metadata gives them, and what its modules decrypt with: the part the library leaves to
/// its caller, in its plainest form.
/// </summary>
internal sealed class FileKeys(IReadOnlyDictionary<string, byte[]> keys, string aadPrefix = "") : IChunkMetadataDecryptor
{
    private FileCrypto? _crypto;
    private byte[] _fileAad = [];

    /// <summary>The chunks' metadata this decrypted, one a call: the footer keeps what it gives.</summary>
    internal int Decrypted { get; private set; }

    internal FileCrypto Crypto => _crypto!;

    /// <summary>Takes the file's algorithm, which says what its AAD is made of.</summary>
    internal void Take(FileCrypto crypto)
    {
        _crypto = crypto;
        _fileAad = [.. crypto.AadPrefix ?? Encoding.UTF8.GetBytes(aadPrefix), .. crypto.AadFileUnique];
    }

    /// <summary>Reads a file's crypto metadata then its footer, a module under the footer's key.</summary>
    internal ParquetFooter OpenEncryptedFooter(ReadOnlyMemory<byte> bytes)
    {
        Take(FileCrypto.ReadFileCryptoMetaData(bytes.Span, out int length));
        ParquetFooter footer = ParquetFooter.Read(Gcm(Key(Crypto.KeyMetadata), bytes.Span[length..], ModuleType.Footer, -1, -1, -1, out _));
        footer.Decryptor = this;
        return footer;
    }

    /// <summary>Whether <paramref name="signature"/>, a nonce and a tag, signs <paramref name="footer"/>.</summary>
    internal bool Signs(ReadOnlySpan<byte> footer, ReadOnlySpan<byte> signature)
    {
        using ModuleCipher cipher = new(Key(Crypto.KeyMetadata));
        byte[] tag = new byte[ModuleCipher.TagLength];
        cipher.Sign(footer, signature[..ModuleCipher.NonceLength], Aad(ModuleType.Footer, -1, -1, -1), new byte[footer.Length], tag);
        return signature[ModuleCipher.NonceLength..].SequenceEqual(tag);
    }

    public ReadOnlyMemory<byte>? Decrypt(ParquetFooter footer, int rowGroup, int column, in ColumnChunkMetadata chunk)
    {
        if (ColumnKey(footer, chunk) is not { } key)
        {
            return null;
        }

        Decrypted++;
        return Gcm(key, chunk.EncryptedMetadata.Of(footer.Bytes), ModuleType.ColumnMetaData, footer.Ordinal(rowGroup), column, -1, out _);
    }

    /// <summary>What reads the pages of a chunk, one after the other.</summary>
    internal PageModules Modules(ParquetFooter footer, int rowGroup, int column, in ColumnChunkMetadata chunk) =>
        ColumnKey(footer, chunk) is { } key
            ? new PageModules(this, key, footer.Ordinal(rowGroup), column, chunk.HasDictionaryPage)
            : throw new ParquetUnsupportedException("column key", ParquetComponentKind.Encryption, "No key is given for the column.");

    /// <summary>The plaintext of the GCM module at the head of <paramref name="bytes"/>.</summary>
    internal byte[] Gcm(byte[] key, ReadOnlySpan<byte> bytes, ModuleType type, int rowGroup, int column, int page, out int length)
    {
        using ModuleCipher cipher = new(key);
        length = ModuleCipher.ModuleBytes(bytes, ModuleCipher.GcmOverhead);
        byte[] plaintext = new byte[length - ModuleCipher.GcmOverhead];
        cipher.Decrypt(bytes[..length], Aad(type, rowGroup, column, page), plaintext);
        return plaintext;
    }

    private byte[] Aad(ModuleType type, int rowGroup, int column, int page)
    {
        byte[] aad = new byte[_fileAad.Length + ModuleAad.SuffixBytes];
        return aad[..ModuleAad.Write(aad, _fileAad, type, rowGroup, column, page)];
    }

    private byte[]? ColumnKey(ParquetFooter footer, in ColumnChunkMetadata chunk) =>
        keys.GetValueOrDefault(Encoding.UTF8.GetString(chunk.Crypto == ChunkCrypto.FooterKey ? Crypto.KeyMetadata : chunk.KeyMetadata.Of(footer.Bytes)));

    private byte[] Key(byte[] metadata) => keys[Encoding.UTF8.GetString(metadata)];
}

/// <summary>The pages of an encrypted chunk: each a module of its header, then one of its body.</summary>
internal sealed class PageModules(FileKeys file, byte[] key, int rowGroup, int column, bool dictionary)
{
    private bool _dictionary = dictionary;
    private int _ordinal;

    internal (PageHeader Header, byte[] Body, int Size) Next(ReadOnlySpan<byte> bytes)
    {
        bool dictionary = _dictionary;
        _dictionary = false;
        int ordinal = dictionary ? -1 : _ordinal++;
        PageHeader header = PageHeader.Read(file.Gcm(key, bytes, dictionary ? ModuleType.DictionaryPageHeader : ModuleType.DataPageHeader, rowGroup, column, ordinal, out int headerBytes));
        ReadOnlySpan<byte> rest = bytes[headerBytes..];
        if (!file.Crypto.Ctr)
        {
            byte[] body = file.Gcm(key, rest, dictionary ? ModuleType.DictionaryPage : ModuleType.DataPage, rowGroup, column, ordinal, out int bodyBytes);
            return (header, body, headerBytes + bodyBytes);
        }

        using ModuleCipher cipher = new(key, counterMode: true);
        int length = ModuleCipher.ModuleBytes(rest, ModuleCipher.CtrOverhead);
        byte[] plaintext = new byte[length - ModuleCipher.CtrOverhead];
        cipher.DecryptCtr(rest[..length], plaintext);
        return (header, plaintext, headerBytes + length);
    }
}
