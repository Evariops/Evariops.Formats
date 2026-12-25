using System.Text;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

/// <summary>
/// The result of a parse, owned by a <see cref="SimdJsonParser"/> and overwritten by its next parse.
/// </summary>
/// <remarks>
/// Values are stored on a "tape" of 64-bit words; strings are unescaped into a separate UTF-8 buffer. Elements,
/// enumerators and readers keep the <see cref="Generation"/> of their parse and throw once it changes.
/// </remarks>
internal sealed class SimdJsonDocument
{
    internal ulong[] Tape = [];
    internal byte[] Strings = [];
    /// <summary>Makes the strings of the text.</summary>
    internal readonly Utf8Text Text = new();
    /// <summary>The tape words of the last single-document parse (tests); not kept for the documents of a stream.</summary>
    internal int TapeLength;
    internal int Generation;
    /// <summary><see cref="SimdJsonParser.SkipSkippableMembers"/>, for the readers of the document.</summary>
    internal bool SkipSkippableMembers;

    /// <summary>The root value; meaningful only after a successful parse.</summary>
    internal SimdJsonElement Root => new(this, 1, Generation);

    internal void Invalidate()
    {
        TapeLength = 0;
        Generation++;
    }

    internal void SetParsed(int tapeLength) => TapeLength = tapeLength;

    /// <summary>Grows the tape to at least <paramref name="words"/> (by 1.5x at least unless <paramref name="exact"/>).</summary>
    internal void EnsureTape(int words, bool exact)
    {
        if (Tape.Length < words)
        {
            int length = exact ? words : (int)Math.Min(Math.Max(words, (long)Tape.Length * 3 / 2), Array.MaxLength);
            Tape = GC.AllocateUninitializedArray<ulong>(length);
        }
    }

    /// <summary>A new string of <paramref name="utf8"/>, a string of this document. Several threads may call it at once.</summary>
    internal string NewString(ReadOnlySpan<byte> utf8) => NewString(Strings, utf8);

    /// <summary>A new string of <paramref name="utf8"/>, valid text that is a part of <paramref name="around"/>.</summary>
    internal string NewString(ReadOnlySpan<byte> around, ReadOnlySpan<byte> utf8)
        => Ascii.IsValid(utf8) ? Encoding.Latin1.GetString(utf8) : Text.NewStringShared(around, utf8);

    internal void EnsureStrings(int bytes)
    {
        if (Strings.Length < bytes)
        {
            Strings = GC.AllocateUninitializedArray<byte>(bytes);
        }
    }
}
