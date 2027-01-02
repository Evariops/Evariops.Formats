using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>A module's bytes: what one cipher writes another of the same key reads, whatever its length, and nothing else does.</summary>
public sealed class ModuleCipherTests
{
    public static TheoryData<int> KeyLengths => [16, 24, 32];

    private static readonly int[] Lengths = [0, 1, 15, 16, 17, 63, 4_095, 4_096, 4_097, 100_000];

    [Theory]
    [MemberData(nameof(KeyLengths))]
    public void AGcmModuleReadsBackUnderItsAadAlone(int keyLength)
    {
        byte[] key = RandomNumberGenerator.GetBytes(keyLength);
        using ModuleCipher writer = new(key);
        using ModuleCipher reader = new(key);
        foreach (int length in Lengths)
        {
            byte[] plaintext = RandomNumberGenerator.GetBytes(length);
            byte[] module = new byte[length + ModuleCipher.GcmOverhead];
            writer.Encrypt(ModuleType.DataPage, plaintext, "aad"u8, module);
            Assert.Equal(module.Length, ModuleCipher.ModuleBytes(module, ModuleCipher.GcmOverhead));
            byte[] read = new byte[length];
            reader.Decrypt(ModuleType.DataPage, module, "aad"u8, read);
            Assert.Equal(plaintext, read);

            Assert.Throws<ParquetFormatException>(() => reader.Decrypt(ModuleType.DataPage, module, "another"u8, read));
            module[^1] ^= 1;
            Assert.Throws<ParquetFormatException>(() => reader.Decrypt(ModuleType.DataPage, module, "aad"u8, read));
        }
    }

    /// <summary>
    /// Counter mode against AES applied to each counter block by itself: the nonce then a 32-bit big-endian counter from 1,
    /// past the blocks one call encrypts.
    /// </summary>
    [Theory]
    [MemberData(nameof(KeyLengths))]
    public void CounterModeIsAesOfItsCounterBlocks(int keyLength)
    {
        byte[] key = RandomNumberGenerator.GetBytes(keyLength);
        using ModuleCipher cipher = new(key, counterMode: true);
        using Aes aes = Aes.Create();
        aes.Key = key;
        foreach (int length in Lengths)
        {
            byte[] plaintext = RandomNumberGenerator.GetBytes(length);
            byte[] module = new byte[length + ModuleCipher.CtrOverhead];
            cipher.Encrypt(ModuleType.DataPage, plaintext, [], module);
            Assert.Equal(module.Length, ModuleCipher.ModuleBytes(module, ModuleCipher.CtrOverhead));

            byte[] expected = new byte[length];
            byte[] block = new byte[16];
            module.AsSpan(ModuleCipher.LengthBytes, ModuleCipher.NonceLength).CopyTo(block);
            for (int at = 0; at < length; at += 16)
            {
                BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(ModuleCipher.NonceLength), (uint)(1 + (at / 16)));
                byte[] stream = aes.EncryptEcb(block, PaddingMode.None);
                for (int b = 0; b < Math.Min(16, length - at); b++)
                {
                    expected[at + b] = (byte)(plaintext[at + b] ^ stream[b]);
                }
            }

            Assert.Equal(expected, module[ModuleCipher.CtrOverhead..]);
            byte[] read = new byte[length];
            cipher.Decrypt(ModuleType.DataPage, module, [], read);
            Assert.Equal(plaintext, read);
        }
    }

    /// <summary>A file of <c>AES_GCM_CTR_V1</c> has its pages' bodies in counter mode, and everything else, their headers among it, authenticated.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheModulesTypeSaysItsCipher(bool counterMode)
    {
        using ModuleCipher cipher = new(new byte[16], counterMode);
        foreach (ModuleType type in Enum.GetValues<ModuleType>())
        {
            bool counted = counterMode && type is ModuleType.DataPage or ModuleType.DictionaryPage;
            Assert.Equal(counted ? 16 : 32, cipher.Overhead(type));
            byte[] module = new byte[5 + cipher.Overhead(type)];
            cipher.Encrypt(type, "plain"u8, "aad"u8, module);
            Assert.Equal(module.Length, ModuleCipher.ModuleBytes(module, cipher.Overhead(type)));
            byte[] read = new byte[5];
            cipher.Decrypt(type, module, "aad"u8, read);
            Assert.Equal("plain"u8, read);
            if (!counted)
            {
                Assert.Throws<ParquetFormatException>(() => cipher.Decrypt(type, module, "another"u8, read));
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(33)]
    public void AKeyOfAnotherLengthIsRefused(int length)
    {
        Assert.Equal(ParquetComponentKind.Encryption, Assert.Throws<ParquetUnsupportedException>(() => new ModuleCipher(new byte[length])).Kind);
        Assert.Equal(ParquetComponentKind.Encryption, Assert.Throws<ParquetUnsupportedException>(() => ModuleCipher.RequireKey(new byte[length])).Kind);
    }

    [Fact]
    public void AModulesLengthIsHeldToItsBytes()
    {
        byte[] module = new byte[ModuleCipher.GcmOverhead];
        foreach (uint length in new uint[] { 0, ModuleCipher.GcmOverhead - 5, ModuleCipher.GcmOverhead - 3, int.MaxValue, uint.MaxValue })
        {
            BinaryPrimitives.WriteUInt32LittleEndian(module, length);
            Assert.Throws<ParquetFormatException>(() => ModuleCipher.ModuleBytes(module, ModuleCipher.GcmOverhead));
        }

        Assert.Throws<ParquetFormatException>(() => ModuleCipher.ModuleBytes(module.AsSpan(0, 3), ModuleCipher.GcmOverhead));
    }

    /// <summary>The AAD's suffix: the type, then the ordinals the type takes, two bytes each, little-endian.</summary>
    [Theory]
    [InlineData(ModuleType.Footer, new byte[] { 0 })]
    [InlineData(ModuleType.ColumnMetaData, new byte[] { 1, 2, 1, 3, 0 })]
    [InlineData(ModuleType.DataPage, new byte[] { 2, 2, 1, 3, 0, 4, 0 })]
    [InlineData(ModuleType.DictionaryPage, new byte[] { 3, 2, 1, 3, 0 })]
    [InlineData(ModuleType.DataPageHeader, new byte[] { 4, 2, 1, 3, 0, 4, 0 })]
    [InlineData(ModuleType.OffsetIndex, new byte[] { 7, 2, 1, 3, 0 })]
    public void AnAadEndsInItsTypeAndOrdinals(ModuleType type, byte[] suffix)
    {
        byte[] aad = new byte[3 + ModuleAad.SuffixBytes];
        int length = ModuleAad.Write(aad, "abc"u8, type, 0x102, 3, 4);
        Assert.Equal([.. "abc"u8, .. suffix], aad[..length]);
    }
}
