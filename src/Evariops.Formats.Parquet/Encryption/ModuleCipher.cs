using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Evariops.Formats.Parquet.Encryption;

/// <summary>
/// The ciphers of one key: AES-GCM for every module, and AES in counter mode for the pages of a file
/// encrypted <c>AES_GCM_CTR_V1</c>, each module as the standard serializes it.
/// </summary>
/// <remarks>
/// <para>
/// A GCM module is its length, four bytes little-endian, then a 12-byte nonce, the ciphertext and a
/// 16-byte tag; a CTR module the same without the tag. The length counts what follows it.
/// </para>
/// <para>
/// Counter mode is AES applied to counter blocks, a block of keystream each, XORed into the data:
/// the IV is the nonce then a 32-bit big-endian counter that starts at 1. .NET has no counter mode of
/// its own, so a run of counter blocks is encrypted in one ECB call, which AES-NI pipelines, and the
/// keystream XORed in a vector at a time.
/// </para>
/// <para>
/// One instance is used by one thread at a time: a column's reader holds its own.
/// </para>
/// </remarks>
public sealed class ModuleCipher : IDisposable
{
    internal const int LengthBytes = 4;

    /// <summary>The bytes of a module's nonce.</summary>
    public const int NonceLength = 12;

    /// <summary>The bytes of a GCM module's tag.</summary>
    public const int TagLength = 16;

    /// <summary>The bytes a GCM module adds to its plaintext: its length, its nonce and its tag.</summary>
    public const int GcmOverhead = LengthBytes + NonceLength + TagLength;

    /// <summary>The bytes a CTR module adds to its plaintext: its length and its nonce.</summary>
    public const int CtrOverhead = LengthBytes + NonceLength;

    /// <summary>Counter blocks encrypted a call: 4 KiB of keystream.</summary>
    private const int Blocks = 256;

    private const int Block = 16;

    private readonly AesGcm _gcm;

    // Counter mode's cipher; null for a file all in GCM.
    private readonly Aes? _aes;
    private byte[]? _counters;
    private byte[]? _stream;

    /// <summary>The ciphers of <paramref name="key"/>: 16, 24 or 32 bytes, which they copy and this type does not keep.</summary>
    /// <param name="key">The key.</param>
    /// <param name="counterMode">Whether pages are encrypted in counter mode too, as <c>AES_GCM_CTR_V1</c> has them.</param>
    /// <exception cref="ParquetUnsupportedException">The key is of another length.</exception>
    public ModuleCipher(ReadOnlySpan<byte> key, bool counterMode = false)
    {
        RequireKey(key);
        _gcm = new AesGcm(key, TagLength);
        if (counterMode)
        {
            _aes = Aes.Create();
            _aes.SetKey(key);
        }
    }

    /// <summary>Throws unless AES takes a key of <paramref name="key"/>'s length, for a caller that is given one before it has anything to decrypt.</summary>
    /// <exception cref="ParquetUnsupportedException">The key is not of 16, 24 or 32 bytes.</exception>
    public static void RequireKey(ReadOnlySpan<byte> key)
    {
        if (key.Length is not (16 or 24 or 32))
        {
            throw new ParquetUnsupportedException("key", ParquetComponentKind.Encryption,
                $"A key of {key.Length} bytes is given; AES takes 16, 24 or 32.");
        }
    }

    /// <summary>The bytes a module of <paramref name="type"/> adds to its plaintext: <see cref="CtrOverhead"/> for a page's body in counter mode, <see cref="GcmOverhead"/> for everything else.</summary>
    public int Overhead(ModuleType type) => InCounterMode(type) ? CtrOverhead : GcmOverhead;

    /// <summary>Whether modules of <paramref name="type"/> are in counter mode: the pages' bodies alone, and where the file's algorithm has it.</summary>
    private bool InCounterMode(ModuleType type) => _aes is not null && type is ModuleType.DataPage or ModuleType.DictionaryPage;

    /// <summary>The bytes the module at the start of <paramref name="bytes"/> declares, and the bytes it takes with it.</summary>
    /// <param name="bytes">The module, and what follows it.</param>
    /// <param name="overhead">What a module of its type adds to its plaintext: see <see cref="Overhead"/>.</param>
    /// <exception cref="ParquetFormatException">The module is cut short, or its length is less than <paramref name="overhead"/> allows.</exception>
    public static int ModuleBytes(ReadOnlySpan<byte> bytes, int overhead)
    {
        if (bytes.Length < LengthBytes)
        {
            ParquetThrow.Format("An encrypted module is cut short of its length.");
        }

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (length < (uint)(overhead - LengthBytes) || length > (uint)(bytes.Length - LengthBytes))
        {
            ParquetThrow.Format($"An encrypted module declares {length} bytes where {bytes.Length - LengthBytes} remain.");
        }

        return LengthBytes + (int)length;
    }

    /// <summary>Decrypts a module of <paramref name="type"/>.</summary>
    /// <param name="type">What the module holds, which says its cipher.</param>
    /// <param name="module">The module, from its length on.</param>
    /// <param name="aad">The module's AAD: see <see cref="ModuleAad"/>. Counter mode authenticates nothing, and does not read it.</param>
    /// <param name="plaintext">Where the plaintext goes: <see cref="ModuleBytes"/> less <see cref="Overhead"/>.</param>
    /// <exception cref="ParquetFormatException">The module fails its authentication: altered, or not under this key and AAD.</exception>
    public void Decrypt(ModuleType type, ReadOnlySpan<byte> module, ReadOnlySpan<byte> aad, Span<byte> plaintext)
    {
        ReadOnlySpan<byte> nonce = module.Slice(LengthBytes, NonceLength);
        ReadOnlySpan<byte> ciphertext = module.Slice(LengthBytes + NonceLength, plaintext.Length);
        if (InCounterMode(type))
        {
            Ctr(nonce, ciphertext, plaintext);
            return;
        }

        try
        {
            _gcm.Decrypt(nonce, ciphertext, module.Slice(LengthBytes + NonceLength + plaintext.Length, TagLength), plaintext, aad);
        }
        catch (AuthenticationTagMismatchException)
        {
            ParquetThrow.Format("An encrypted module fails its authentication: the file was altered, or the key or the AAD prefix is not its own.");
        }
    }

    /// <summary>Encrypts a module of <paramref name="type"/>, under a fresh nonce.</summary>
    /// <param name="type">What the module holds, which says its cipher.</param>
    /// <param name="plaintext">What is encrypted.</param>
    /// <param name="aad">The module's AAD: see <see cref="ModuleAad"/>. Counter mode authenticates nothing, and does not read it.</param>
    /// <param name="module">Where the module goes: <see cref="Overhead"/> bytes more than <paramref name="plaintext"/>.</param>
    public void Encrypt(ModuleType type, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad, Span<byte> module)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(module, (uint)(plaintext.Length + Overhead(type) - LengthBytes));
        Span<byte> nonce = module.Slice(LengthBytes, NonceLength);
        Span<byte> ciphertext = module.Slice(LengthBytes + NonceLength, plaintext.Length);
        RandomNumberGenerator.Fill(nonce);
        if (InCounterMode(type))
        {
            Ctr(nonce, plaintext, ciphertext);
        }
        else
        {
            _gcm.Encrypt(nonce, plaintext, ciphertext, module.Slice(LengthBytes + NonceLength + plaintext.Length, TagLength), aad);
        }
    }

    /// <summary>
    /// The tag GCM gives <paramref name="plaintext"/> under <paramref name="nonce"/> and
    /// <paramref name="aad"/>: what signs a plaintext footer, whose ciphertext is not kept.
    /// </summary>
    /// <param name="plaintext">What is signed.</param>
    /// <param name="nonce">The nonce, of <see cref="NonceLength"/> bytes.</param>
    /// <param name="aad">The module's AAD.</param>
    /// <param name="scratch">Where the ciphertext nobody keeps is written: as many bytes as <paramref name="plaintext"/> at least.</param>
    /// <param name="tag">The tag, of <see cref="TagLength"/> bytes.</param>
    public void Sign(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> aad, Span<byte> scratch, Span<byte> tag) =>
        _gcm.Encrypt(nonce, plaintext, scratch[..plaintext.Length], tag, aad);

    /// <summary>XORs <paramref name="input"/> with the keystream of <paramref name="nonce"/> into <paramref name="output"/>.</summary>
    private void Ctr(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> input, Span<byte> output)
    {
        Aes aes = _aes!;
        byte[] counters = _counters ??= new byte[Blocks * Block];
        byte[] stream = _stream ??= new byte[Blocks * Block];
        uint counter = 1;
        for (int at = 0; at < input.Length; at += counters.Length)
        {
            int length = Math.Min(input.Length - at, counters.Length);
            int blocks = (length + Block - 1) / Block;
            for (int b = 0; b < blocks; b++)
            {
                Span<byte> block = counters.AsSpan(b * Block, Block);
                nonce.CopyTo(block);
                BinaryPrimitives.WriteUInt32BigEndian(block[NonceLength..], counter++);
            }

            aes.EncryptEcb(counters.AsSpan(0, blocks * Block), stream.AsSpan(0, blocks * Block), PaddingMode.None);
            Xor(input.Slice(at, length), stream.AsSpan(0, length), output.Slice(at, length));
        }
    }

    private static void Xor(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, Span<byte> into)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            ReadOnlySpan<Vector<byte>> a = MemoryMarshal.Cast<byte, Vector<byte>>(left);
            ReadOnlySpan<Vector<byte>> b = MemoryMarshal.Cast<byte, Vector<byte>>(right);
            Span<Vector<byte>> c = MemoryMarshal.Cast<byte, Vector<byte>>(into);
            for (int v = 0; v < c.Length; v++)
            {
                c[v] = a[v] ^ b[v];
            }

            i = c.Length * Vector<byte>.Count;
        }

        for (; i < into.Length; i++)
        {
            into[i] = (byte)(left[i] ^ right[i]);
        }
    }

    /// <summary>Disposes the ciphers, which wipe their copies of the key.</summary>
    public void Dispose()
    {
        _gcm.Dispose();
        _aes?.Dispose();
    }
}
