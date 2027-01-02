using System.Globalization;
using System.Text;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>
/// The standard's modular encryption, read from the reference files with the keys their README gives: encrypted footers and
/// signed ones, a column's own key and the footer's, AES_GCM_V1 and AES_GCM_CTR_V1, keys of 128 and 256 bits, an AAD prefix
/// stored and one the reader supplies; and refused with the wrong key, without one, or under another prefix.
/// </summary>
/// <remarks>
/// The files hold the rows of the C++ writer's test generator, which each row is held to: row i's boolean is whether i is even,
/// its int32 i, its list of int64 i·2·10¹² and i·2·10¹² + 10¹², its INT96 the three counts i, i + 1 and i + 2, its float i·1.1
/// and its double i·1.1111111, its bytes "parquet" and i in three digits where i is even and null where odd, its fixed bytes
/// ten of i.
/// </remarks>
public sealed class EncryptedFileTests
{
    /// <summary>The README writes the keys as digits: they are those digits' ASCII, as the writers took them.</summary>
    private static readonly Dictionary<string, byte[]> Keys128 = new()
    {
        ["kf"] = Encoding.ASCII.GetBytes("0123456789012345"),
        ["kc1"] = Encoding.ASCII.GetBytes("1234567890123450"),
        ["kc2"] = Encoding.ASCII.GetBytes("1234567890123451"),
    };

    private static readonly Dictionary<string, byte[]> Keys256 = new(
        Enumerable.Range(1, 8).Select(i => KeyValuePair.Create($"kc{i}", Encoding.ASCII.GetBytes($"1234567890123456789012345678901{i + 1}")))
            .Append(KeyValuePair.Create("kf", Encoding.ASCII.GetBytes("01234567890123456789012345678901"))));

    [Theory]
    [InlineData("uniform_encryption", "", false)]
    [InlineData("encrypt_columns_and_footer", "", false)]
    [InlineData("encrypt_columns_and_footer_ctr", "", false)]
    [InlineData("encrypt_columns_and_footer_aad", "tester", false)]
    [InlineData("encrypt_columns_and_footer_disable_aad_storage", "tester", false)]
    [InlineData("encrypt_columns_plaintext_footer", "", false)]
    [InlineData("uniform_encryption", "", true)]
    [InlineData("encrypt_columns_and_footer", "", true)]
    [InlineData("encrypt_columns_and_footer_ctr", "", true)]
    [InlineData("encrypt_columns_and_footer_disable_aad_storage", "tester", true)]
    [InlineData("encrypt_columns_plaintext_footer", "", true)]
    public void ReadsTheRowsTheirWriterEncrypted(string name, string prefix, bool aes256)
    {
        FileKeys keys = new(aes256 ? Keys256 : Keys128, prefix);
        WholeFile file = Open(name, aes256, keys);
        Assert.Equal(name.EndsWith("_ctr", StringComparison.Ordinal), keys.Crypto.Ctr);
        Assert.Equal(name.EndsWith("_disable_aad_storage", StringComparison.Ordinal), keys.Crypto.SupplyAadPrefix);
        Assert.Equal(8, file.Leaves.Length);
        string[][] columns = [.. Enumerable.Range(0, 8).Select(column => file.Column(column).Values.Select(value => WholeFile.Text(file.Leaves[column].Type, value)).ToArray())];
        Assert.Equal(50, file.Footer.RowCount);
        for (int i = 0; i < 50; i++)
        {
            long first = i * 2L * 1_000_000_000_000;
            string int96 = Convert.ToHexString([(byte)i, 0, 0, 0, (byte)(i + 1), 0, 0, 0, (byte)(i + 2), 0, 0, 0]);
            Assert.Equal(
                [
                    i % 2 == 0 ? "true" : "false", $"{i}", $"{first}", $"{first + 1_000_000_000_000}", int96, (i * 1.1f).ToString(CultureInfo.InvariantCulture),
                    (i * 1.1111111).ToString(CultureInfo.InvariantCulture), i % 2 == 0 ? $"parquet{i:D3}" : "", Convert.ToHexString([.. Enumerable.Repeat((byte)i, 10)]),
                ],
                [columns[0][i], columns[1][i], columns[2][2 * i], columns[2][(2 * i) + 1], .. columns[3..].Select(column => column[i])]);
        }
    }

    /// <summary>A plaintext footer is signed by its key, and no longer once a byte of it changes.</summary>
    [Fact]
    public void APlaintextFootersSignatureIsItsKeys()
    {
        FileKeys keys = new(Keys128);
        WholeFile file = Open("encrypt_columns_plaintext_footer", aes256: false, keys);
        byte[] footer = file.Footer.Bytes[..file.Footer.StructLength].ToArray();
        ReadOnlySpan<byte> signature = file.Footer.Bytes[file.Footer.StructLength..];
        Assert.Equal(ModuleCipher.NonceLength + ModuleCipher.TagLength, signature.Length);
        Assert.True(keys.Signs(footer, signature));
        footer[10] ^= 1;
        Assert.False(keys.Signs(footer, signature));
    }

    [Fact]
    public void AWrongKeyOrAnotherPrefixFailsAuthentication()
    {
        Dictionary<string, byte[]> wrong = new(Keys128) { ["kf"] = Encoding.ASCII.GetBytes("0123456789012346") };
        Assert.Throws<ParquetFormatException>(() => Open("encrypt_columns_and_footer", aes256: false, new FileKeys(wrong)));
        Assert.Throws<ParquetFormatException>(() => Open("encrypt_columns_and_footer_disable_aad_storage", aes256: false, new FileKeys(Keys128, "another")));

        Dictionary<string, byte[]> column = new(Keys128) { ["kc1"] = Keys128["kc2"] };
        WholeFile file = Open("encrypt_columns_plaintext_footer", aes256: false, new FileKeys(column));
        Assert.Throws<ParquetFormatException>(() => file.Column(file.Ordinal("double_field")));
    }

    /// <summary>
    /// Without its key a column is not read, and the columns in plaintext are. Under an encrypted footer its metadata is hidden
    /// too; a plaintext footer keeps a copy of it, stripped of its statistics, for readers older than encryption.
    /// </summary>
    [Theory]
    [InlineData("encrypt_columns_and_footer", true)]
    [InlineData("encrypt_columns_plaintext_footer", false)]
    public void AColumnWithoutItsKeyIsRefusedAndTheOthersRead(string name, bool isHidden)
    {
        Dictionary<string, byte[]> keys = new(Keys128);
        keys.Remove("kc1");
        WholeFile file = Open(name, aes256: false, new FileKeys(keys));
        int hidden = file.Ordinal("double_field");
        ColumnChunkMetadata chunk = file.Chunks.Chunk(0, hidden);
        Assert.True(chunk.IsEncrypted);
        Assert.Equal(isHidden, chunk.Hidden);
        Assert.False(chunk.Statistics.IsPresent);
        Assert.Throws<ParquetUnsupportedException>(() => file.Column(hidden));
        Assert.Equal(50, file.Column(file.Ordinal("int32_field")).Values.Count);
    }

    /// <summary>The footer asks for a chunk's metadata once, whoever asks it again, several threads at once among them.</summary>
    [Fact]
    public void AChunksMetadataIsDecryptedOnceAndKept()
    {
        FileKeys keys = new(Keys128);
        WholeFile file = Open("encrypt_columns_and_footer", aes256: false, keys);
        int column = file.Ordinal("float_field");
        long values = file.Chunks.Chunk(0, column).ValueCount;
        Assert.Equal(1, keys.Decrypted);
        Parallel.For(0, 64, _ => Assert.Equal(values, file.Chunks.Chunk(0, column).ValueCount));
        Assert.Equal(1, keys.Decrypted);
    }

    private static WholeFile Open(string name, bool aes256, FileKeys keys) =>
        WholeFile.Open(ReferenceFiles.Read($"data/{(aes256 ? "aes256/" : "")}{name}.parquet.encrypted"), keys);
}
