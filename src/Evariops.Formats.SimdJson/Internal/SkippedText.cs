using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// Goes over an array or an object that nobody reads: checks it as the tape builder does, since a document has to be valid as
/// a whole, and finds its end, without a look at each token.
/// </summary>
/// <remarks>
/// The first characters of 32 tokens are put side by side in a register. What may follow each of them is a set of eight kinds
/// of tokens, a bit each, that two shuffles give: one test then checks 32 pairs. Two things depend on more than a pair: a
/// comma is followed by a name in an object and by a value in an array, and a bracket closes one of its kind. The brackets,
/// taken one by one, tell where each container starts and ends, and a mask checks the commas between two of them at once.
/// </remarks>
internal static class SkippedText
{
    /// <summary>The tokens checked at once.</summary>
    private const int Block = 32;

    /// <summary>The properties or elements looked at one by one before that.</summary>
    private const int OneByOne = 4;

    /// <summary>The containers open at once, a bit each.</summary>
    private const int MaxOpen = 64;

    // The kinds of tokens.
    private const byte Quote = 1, Colon = 2, Comma = 4, OpenArray = 8, OpenObject = 16, CloseArray = 32, CloseObject = 64, Scalar = 128;

    // What may follow them.
    private const byte Values = Quote | Scalar | OpenArray | OpenObject, Ends = Comma | CloseArray | CloseObject;

    /// <summary>Whether this CPU has the instructions.</summary>
    public static bool IsSupported
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Avx2.IsSupported || AdvSimd.Arm64.IsSupported;
    }

    /// <summary>Finds the end of the array or object that <paramref name="index"/> starts with.</summary>
    /// <param name="input">The text.</param>
    /// <param name="index">The offsets of the structurals, from the opening bracket to the last one of the text.</param>
    /// <param name="maxDepth">The containers that may be open at once, this one included.</param>
    /// <param name="mayEscape">Whether the text may have a backslash.</param>
    /// <param name="end">The structural of the closing bracket, in <paramref name="index"/>.</param>
    /// <returns>false when the value is not valid, or too deep to tell.</returns>
    public static bool TryFindEnd(ReadOnlySpan<byte> input, ReadOnlySpan<uint> index, int maxDepth, bool mayEscape, out int end)
    {
        int room = Math.Min(maxDepth, MaxOpen);
        if (room <= 0)
        {
            end = 0;
            return false;
        }
        bool isArray = input[(int)index[0]] == (byte)'[';
        int start = isArray ? SkipElements(input, index, out bool ended) : SkipProperties(input, index, out ended);
        if (ended)
        {
            end = start;
            return start > 0 && (!mayEscape || HasValidEscapes(input.Slice(0, (int)index[start]), (int)index[0]));
        }
        ulong arrays = isArray ? 1UL : 0;   // the containers open, one bit each: whether it is an array
        int open = 1;
        for (; start < index.Length; start += Block)
        {
            ReadOnlySpan<uint> tokens = index.Slice(start);
            Vector256<byte> characters;
            uint after = 0;
            if (tokens.Length >= Block + 2)
            {
                tokens = tokens.Slice(0, Block + 2);
                characters = Vector256.Create(
                    Eight(input, tokens.Slice(0, 8)), Eight(input, tokens.Slice(8, 8)), Eight(input, tokens.Slice(16, 8)), Eight(input, tokens.Slice(24, 8))).AsByte();
                after = input[(int)tokens[Block]] | ((uint)input[(int)tokens[Block + 1]] << 8);
            }
            else
            {
                characters = Vector256.Create(UpToEight(input, tokens, 0), UpToEight(input, tokens, 8), UpToEight(input, tokens, 16), UpToEight(input, tokens, 24)).AsByte();
                after = (uint)UpToEight(input, tokens, Block);
            }
            int last = CheckBlock(input, tokens, characters, Vector256.CreateScalar(after).AsByte(), ref arrays, ref open, room);
            if (last != Block)
            {
                end = start + last;
                return last >= 0 && (!mayEscape || HasValidEscapes(input.Slice(0, (int)index[end]), (int)index[0]));
            }
        }
        end = 0;
        return false;
    }

    /// <summary>Skips the first properties of an object, one by one: many objects have few, and no container in them.</summary>
    /// <param name="input">The text.</param>
    /// <param name="index">The offsets of the structurals, from the opening bracket.</param>
    /// <param name="ended">Whether the object is over.</param>
    /// <returns>The structural where it ends, 0 if it is not valid, or the one to go on from.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SkipProperties(ReadOnlySpan<byte> input, ReadOnlySpan<uint> index, out bool ended)
    {
        ended = true;
        if (index.Length > 1 && input[(int)index[1]] == (byte)'}')
        {
            return 1;
        }
        int at = 0;
        for (; at < 4 * OneByOne && at + 5 <= index.Length; at += 4)
        {
            ReadOnlySpan<uint> tokens = index.Slice(at + 1, 4);
            if (input[(int)tokens[0]] != (byte)'"' || input[(int)tokens[1]] != (byte)':')
            {
                return 0;
            }
            byte first = input[(int)tokens[2]];
            if (first is (byte)'{' or (byte)'[')
            {
                at += 3;
                break;
            }
            if (first != (byte)'"' && !IsScalar(input, (int)tokens[2]))
            {
                return 0;
            }
            byte separator = input[(int)tokens[3]];
            if (separator != (byte)',')
            {
                return separator == (byte)'}' ? at + 4 : 0;
            }
        }
        ended = at == 0;   // too few structurals for a value and an end
        return at;
    }

    /// <summary>Skips the first elements of an array, as <see cref="SkipProperties"/> does for an object.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SkipElements(ReadOnlySpan<byte> input, ReadOnlySpan<uint> index, out bool ended)
    {
        ended = true;
        if (index.Length > 1 && input[(int)index[1]] == (byte)']')
        {
            return 1;
        }
        int at = 0;
        for (; at < 2 * OneByOne && at + 3 <= index.Length; at += 2)
        {
            ReadOnlySpan<uint> tokens = index.Slice(at + 1, 2);
            byte first = input[(int)tokens[0]];
            if (first is (byte)'{' or (byte)'[')
            {
                at++;
                break;
            }
            if (first != (byte)'"' && !IsScalar(input, (int)tokens[0]))
            {
                return 0;
            }
            byte separator = input[(int)tokens[1]];
            if (separator != (byte)',')
            {
                return separator == (byte)']' ? at + 2 : 0;
            }
        }
        ended = at == 0;   // too few structurals for a value and an end
        return at;
    }

    /// <summary>The first characters of eight tokens.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Eight(ReadOnlySpan<byte> input, ReadOnlySpan<uint> tokens)
    {
        uint low = input[(int)tokens[0]] | ((uint)input[(int)tokens[1]] << 8) | ((uint)input[(int)tokens[2]] << 16) | ((uint)input[(int)tokens[3]] << 24);
        uint high = input[(int)tokens[4]] | ((uint)input[(int)tokens[5]] << 8) | ((uint)input[(int)tokens[6]] << 16) | ((uint)input[(int)tokens[7]] << 24);
        return low | ((ulong)high << 32);
    }

    /// <summary>The first characters of the eight tokens from <paramref name="start"/>, and zeros after the last token.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong UpToEight(ReadOnlySpan<byte> input, ReadOnlySpan<uint> tokens, int start)
    {
        ulong characters = 0;
        for (int i = Math.Min(start + 8, tokens.Length) - 1; i >= start; i--)
        {
            characters = (characters << 8) | input[(int)tokens[i]];
        }
        return characters;
    }

    /// <summary>Checks 32 tokens.</summary>
    /// <remarks>Zeros follow the last tokens of a text: scalars, which are not valid if the value goes on up to them.</remarks>
    /// <returns>The place of the bracket that closes the value, 32 when it is further, or -1 when the value is not valid.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CheckBlock(ReadOnlySpan<byte> input, ReadOnlySpan<uint> tokens, Vector256<byte> characters, Vector256<byte> after, ref ulong openArrays, ref int openCount, int room)
    {
        ulong arrays = openArrays;
        int open = openCount;
        uint openingArrays, openingObjects, closingArrays, closingObjects, commas, names, wrong, scalars;
        if (Avx2.IsSupported)
        {
            Classify256(characters, after, out openingArrays, out openingObjects, out closingArrays, out closingObjects, out commas, out names, out wrong, out scalars);
        }
        else
        {
            ClassifyNeon(characters.GetLower(), characters.GetUpper(), after.GetLower(), out openingArrays, out openingObjects, out closingArrays, out closingObjects, out commas, out names, out wrong, out scalars);
        }
        uint opening = openingArrays | openingObjects, ofArrays = openingArrays | closingArrays, brackets = opening | closingArrays | closingObjects;
        uint inObjects = commas & names, inArrays = commas & ~names;

        // The commas up to each bracket belong to the container open before it.
        uint before = 0, bad = 0;
        int last = Block, deepest = open;
        for (; brackets != 0; brackets &= brackets - 1)
        {
            int i = BitOperations.TrailingZeroCount(brackets);
            uint upTo = (1u << i) - 1;
            bad |= (upTo & ~before) & ((arrays & 1) != 0 ? inObjects : inArrays);
            before = upTo;
            uint ofArray = (ofArrays >> i) & 1;
            if (((opening >> i) & 1) != 0)
            {
                arrays = (arrays << 1) | ofArray;
                open++;
                deepest = Math.Max(deepest, open);
            }
            else
            {
                bad |= ((uint)arrays ^ ofArray) & 1;
                arrays >>= 1;
                if (--open == 0)
                {
                    last = i;
                    break;
                }
            }
        }
        // What follows the end is not of this value.
        uint inside = uint.MaxValue;
        if (last != Block)
        {
            inside = (1u << last) - 1;
        }
        else
        {
            bad |= ~before & ((arrays & 1) != 0 ? inObjects : inArrays);
        }
        if ((bad | (wrong & inside)) != 0 || deepest > room)
        {
            return -1;
        }
        for (scalars &= inside; scalars != 0; scalars &= scalars - 1)
        {
            if (!IsScalar(input, (int)tokens[BitOperations.TrailingZeroCount(scalars)]))
            {
                return -1;
            }
        }
        openArrays = arrays;
        openCount = open;
        return last;
    }

    // ------------------------------------------------------------------ masks of 32 tokens, a bit each

    // By the two halves of a character: 22 is a quote, 3A a colon, 2C a comma, 5B and 5D, 7B and 7D the brackets.

    private static Vector128<byte> KindsByLow
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector128.Create(0, 0, Quote, 0, 0, 0, 0, 0, 0, 0, Colon, OpenArray | OpenObject, Comma, CloseArray | CloseObject, 0, 0);
    }

    private static Vector128<byte> KindsByHigh
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector128.Create(0, 0, Quote | Comma, Colon, 0, OpenArray | CloseArray, 0, OpenObject | CloseObject, 0, 0, 0, 0, 0, 0, 0, 0);
    }

    // By the two halves of a kind.

    private static Vector128<byte> NextByLow
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector128.Create(0, Colon | Ends, Values, 0, Values, 0, 0, 0, Values | CloseArray, 0, 0, 0, 0, 0, 0, 0);
    }

    private static Vector128<byte> NextByHigh
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector128.Create(0, Quote | CloseObject, Ends, 0, Ends, 0, 0, 0, Ends, 0, 0, 0, 0, 0, 0, 0);
    }

    /// <summary>The brackets and the commas, the commas before a name, the tokens that may not follow the one before, and the scalars.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Classify256(Vector256<byte> characters, Vector256<byte> after,
        out uint openingArrays, out uint openingObjects, out uint closingArrays, out uint closingObjects, out uint commas, out uint names, out uint wrong, out uint scalars)
    {
        Vector256<byte> seam = Avx2.Permute2x128(characters, after, 0x21);
        Vector256<byte> kinds = Kinds(characters), next = Kinds(Avx2.AlignRight(seam, characters, 1));
        Vector256<byte> isComma = Vector256.Equals(kinds, Vector256.Create(Comma));
        // The colon after the next token makes it a name: always in the first place of an object, never but there and after a comma.
        Vector256<byte> beforeName = Vector256.Equals(Avx2.AlignRight(seam, characters, 2), Vector256.Create((byte)':'));
        Vector256<byte> firstName = Vector256.Equals(kinds, Vector256.Create(OpenObject)) & Vector256.Equals(next, Vector256.Create(Quote));
        wrong = (Vector256.Equals(MayFollow(kinds) & next, Vector256<byte>.Zero) | Vector256.AndNot(beforeName ^ firstName, isComma)).ExtractMostSignificantBits();
        openingArrays = Mask(kinds, 4);
        openingObjects = Mask(kinds, 3);
        closingArrays = Mask(kinds, 2);
        closingObjects = Mask(kinds, 1);
        commas = isComma.ExtractMostSignificantBits();
        names = beforeName.ExtractMostSignificantBits();
        scalars = kinds.ExtractMostSignificantBits();
    }

    /// <summary>The kind of each token, from its first character: <see cref="Scalar"/> for all that are not of the others.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Kinds(Vector256<byte> characters)
    {
        Vector256<byte> low = Avx2.Shuffle(Vector256.Create(KindsByLow), characters);
        Vector256<byte> high = Avx2.Shuffle(Vector256.Create(KindsByHigh), (characters.AsUInt16() >>> 4).AsByte() & Vector256.Create((byte)0x0F));
        Vector256<byte> kinds = low & high;
        return kinds | (Vector256.Equals(kinds, Vector256<byte>.Zero) & Vector256.Create(Scalar));
    }

    /// <summary>The kinds of tokens that may follow each token.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> MayFollow(Vector256<byte> kinds)
    {
        Vector256<byte> four = Vector256.Create((byte)0x0F);
        return Avx2.Shuffle(Vector256.Create(NextByLow), kinds & four) | Avx2.Shuffle(Vector256.Create(NextByHigh), (kinds.AsUInt16() >>> 4).AsByte() & four);
    }

    /// <summary>The tokens of the kind whose bit <paramref name="shift"/> brings to the top of the byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Mask(Vector256<byte> kinds, [ConstantExpected] int shift) => (kinds.AsUInt16() << shift).AsByte().ExtractMostSignificantBits();

    /// <summary><see cref="Classify256"/> in two registers of NEON.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClassifyNeon(Vector128<byte> first, Vector128<byte> second, Vector128<byte> after,
        out uint openingArrays, out uint openingObjects, out uint closingArrays, out uint closingObjects, out uint commas, out uint names, out uint wrong, out uint scalars)
    {
        Vector128<byte> kinds = KindsNeon(first), kinds2 = KindsNeon(second);
        Vector128<byte> next = AdvSimd.ExtractVector128(kinds, kinds2, 1), next2 = AdvSimd.ExtractVector128(kinds2, KindsNeon(after), 1);
        Vector128<byte> isComma = Vector128.Equals(kinds, Vector128.Create(Comma)), isComma2 = Vector128.Equals(kinds2, Vector128.Create(Comma));
        Vector128<byte> colon = Vector128.Create((byte)':');
        Vector128<byte> beforeName = Vector128.Equals(AdvSimd.ExtractVector128(first, second, 2), colon), beforeName2 = Vector128.Equals(AdvSimd.ExtractVector128(second, after, 2), colon);
        wrong = Mask(WrongNeon(kinds, next, isComma, beforeName), WrongNeon(kinds2, next2, isComma2, beforeName2));
        openingArrays = Mask(AdvSimd.CompareTest(kinds, Vector128.Create(OpenArray)), AdvSimd.CompareTest(kinds2, Vector128.Create(OpenArray)));
        openingObjects = Mask(AdvSimd.CompareTest(kinds, Vector128.Create(OpenObject)), AdvSimd.CompareTest(kinds2, Vector128.Create(OpenObject)));
        closingArrays = Mask(AdvSimd.CompareTest(kinds, Vector128.Create(CloseArray)), AdvSimd.CompareTest(kinds2, Vector128.Create(CloseArray)));
        closingObjects = Mask(AdvSimd.CompareTest(kinds, Vector128.Create(CloseObject)), AdvSimd.CompareTest(kinds2, Vector128.Create(CloseObject)));
        scalars = Mask(AdvSimd.CompareTest(kinds, Vector128.Create(Scalar)), AdvSimd.CompareTest(kinds2, Vector128.Create(Scalar)));
        commas = Mask(isComma, isComma2);
        names = Mask(beforeName, beforeName2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> KindsNeon(Vector128<byte> characters)
    {
        // An index beyond the table reads zero: no character beyond ASCII has a kind.
        Vector128<byte> kinds = AdvSimd.Arm64.VectorTableLookup(KindsByLow, characters & Vector128.Create((byte)0x8F)) & AdvSimd.Arm64.VectorTableLookup(KindsByHigh, characters >>> 4);
        return kinds | (Vector128.Equals(kinds, Vector128<byte>.Zero) & Vector128.Create(Scalar));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> WrongNeon(Vector128<byte> kinds, Vector128<byte> next, Vector128<byte> isComma, Vector128<byte> beforeName)
    {
        Vector128<byte> mayFollow = AdvSimd.Arm64.VectorTableLookup(NextByLow, kinds & Vector128.Create((byte)0x0F)) | AdvSimd.Arm64.VectorTableLookup(NextByHigh, kinds >>> 4);
        Vector128<byte> firstName = Vector128.Equals(kinds, Vector128.Create(OpenObject)) & Vector128.Equals(next, Vector128.Create(Quote));
        return Vector128.Equals(mayFollow & next, Vector128<byte>.Zero) | Vector128.AndNot(beforeName ^ firstName, isComma);
    }

    /// <summary>A bit for each byte of two comparisons.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Mask(Vector128<byte> first, Vector128<byte> second)
    {
        Vector128<byte> bits = Vector128.Create(0x8040201008040201UL).AsByte();
        Vector128<byte> sums = AdvSimd.Arm64.AddPairwise(first & bits, second & bits);
        sums = AdvSimd.Arm64.AddPairwise(sums, sums);
        return AdvSimd.Arm64.AddPairwise(sums, sums).AsUInt32().ToScalar();
    }

    /// <summary>Whether a number or a literal starts at <paramref name="at"/>, and what may follow a value comes after it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsScalar(ReadOnlySpan<byte> input, int at)
    {
        if ((ulong)(uint)at + 32 > (ulong)(uint)input.Length)
        {
            return IsOtherScalar(input, at);
        }
        ReadOnlySpan<byte> text = input.Slice(at, 32);
        if (text[0] >= (byte)'a')
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(text);
            return word == 0x736C6166   // fals
                ? text[4] == (byte)'e' && CharTables.IsStructuralOrWhitespace(text[5])
                : word is 0x65757274 or 0x6C6C756E && CharTables.IsStructuralOrWhitespace(text[4]);   // true, null
        }
        int sign = text[0] == (byte)'-' ? 1 : 0;
        if (!Avx2.IsSupported)
        {
            return IsNumberNeon(text, sign) || IsOtherScalar(input, at);
        }
        Vector256<byte> bytes = Vector256.Create(text);
        uint digits = Vector256.LessThan(bytes - Vector256.Create((byte)'0'), Vector256.Create((byte)10)).ExtractMostSignificantBits();
        uint periods = Vector256.Equals(bytes, Vector256.Create((byte)'.')).ExtractMostSignificantBits();
        int length = BitOperations.TrailingZeroCount(~(digits | periods | (uint)sign) | 0x80000000);
        // One period at most, a digit before it and one after it, and no zero in front of other digits. Without an exponent, no
        // number this short is out of range: an integer beyond 64 bits is a double.
        periods &= (1u << length) - 1;
        int whole = BitOperations.TrailingZeroCount(periods | (1u << length));
        return ((periods & (periods - 1)) == 0 && whole > sign && whole != length - 1
            && !(text[sign] == (byte)'0' && whole - sign > 1) && CharTables.IsStructuralOrWhitespace(text[length])) || IsOtherScalar(input, at);
    }

    /// <summary>The same test of a number of 31 bytes at most, with NEON; false for a longer one, and for one with an exponent.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsNumberNeon(ReadOnlySpan<byte> text, int sign)
    {
        Vector128<byte> bytes = Vector128.Create(text);
        ulong digits = ByteMask.Of(Vector128.LessThan(bytes - Vector128.Create((byte)'0'), Vector128.Create((byte)10)));
        ulong other = ~(digits | (0xFUL & (0 - (ulong)sign)));   // the first one ends the integer part
        ulong periods = ByteMask.Of(Vector128.Equals(bytes, Vector128.Create((byte)'.')));
        int whole = ByteMask.First(other);
        ulong end = other & ~(periods & (0xFUL << (4 * whole)));   // no more than one period: another one ends the number, and may not
        int length = ByteMask.First(end);
        if (length == 16)
        {
            Vector128<byte> more = Vector128.Create(text.Slice(16));
            ulong rest = ~ByteMask.Of(Vector128.LessThan(more - Vector128.Create((byte)'0'), Vector128.Create((byte)10)));
            if (whole == 16 || rest == 0)
            {
                return false;   // an integer of 16 digits or more, or a number of 32 bytes or more
            }
            length += ByteMask.First(rest);
        }
        return whole > sign && whole != length - 1 && !(text[sign] == (byte)'0' && whole - sign > 1) && CharTables.IsStructuralOrWhitespace(text[length]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsOtherScalar(ReadOnlySpan<byte> input, int at)
    {
        ReadOnlySpan<byte> text = input.Slice(at);
        byte first = text[0];
        if (first == (byte)'-' || (uint)(first - '0') <= 9)
        {
            return NumberParser.Parse(input, at, out _, out _) == SimdJsonError.None;
        }
        int length = text.StartsWith("false"u8) ? 5 : text.StartsWith("true"u8) || text.StartsWith("null"u8) ? 4 : 0;
        return length != 0 && text.Length > length && CharTables.IsStructuralOrWhitespace(text[length]);
    }

    /// <summary>Whether the escapes of the text from <paramref name="start"/> are valid.</summary>
    private static bool HasValidEscapes(ReadOnlySpan<byte> input, int start)
    {
        int lowSurrogate = -1;   // where the high one before asks for it
        while (true)
        {
            int next = input.Slice(start).IndexOf((byte)'\\');
            if (next < 0)
            {
                return lowSurrogate < 0;
            }
            start += next;
            if (start + 1 >= input.Length)
            {
                return false;
            }
            if (CharTables.Unescape(input[start + 1]) != 0)
            {
                if (lowSurrogate >= 0)
                {
                    return false;
                }
                start += 2;
                continue;
            }
            if (input[start + 1] != (byte)'u' || input.Length - start < 6)
            {
                return false;
            }
            int code = CharTables.HexToInt(input.Slice(start + 2, 4));
            bool isLow = (uint)(code - 0xDC00) < 0x400;
            if (code < 0 || isLow != (lowSurrogate >= 0) || (isLow && lowSurrogate != start))
            {
                return false;
            }
            start += 6;
            lowSurrogate = (uint)(code - 0xD800) < 0x400 ? start : -1;
        }
    }
}
