using System.Globalization;
using System.Text;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// The JSON path of a tape position (<c>$.statuses[3].user.id</c>), for the messages of typed reads. Rebuilt from the
/// tape when an error is reported, so that reading tracks nothing.
/// </summary>
internal static class TapePath
{
    /// <summary>The longest property name written into a path, in UTF-16 characters.</summary>
    private const int MaxNameLength = 64;

    /// <summary>
    /// The path from the root of its document to the value, property name or closing bracket at
    /// <paramref name="target"/>. The root is at tape index 1, or follows the closing root word of the document before
    /// it among those that the tape builder of streams built together (see <see cref="TapeBuilder.BuildNext{TOffsets}"/>).
    /// </summary>
    public static string Build(ulong[] tape, byte[] strings, int target)
    {
        var path = new StringBuilder("$");
        if ((uint)target >= (uint)tape.Length)
        {
            return path.ToString();
        }
        // A closing bracket stands for its container (a missing required property, for instance).
        byte type = SimdJsonElement.TypeOf(tape[target]);
        if (type is TapeType.EndObject or TapeType.EndArray)
        {
            target = (int)(uint)tape[target];
        }

        // The document's root: each root points at its closing root word, which the next document's root follows.
        int i = 1;
        while ((uint)i < (uint)tape.Length)
        {
            int after = (int)(uint)tape[i];
            if (target <= after || (uint)(after + 1) >= (uint)tape.Length || SimdJsonElement.TypeOf(tape[i]) is not (TapeType.StartObject or TapeType.StartArray))
            {
                break;
            }
            i = after + 1;
        }

        while (i != target && (uint)i < (uint)tape.Length)
        {
            ulong word = tape[i];
            type = SimdJsonElement.TypeOf(word);
            int end = (int)(uint)word - 1; // the closing bracket
            if (type == TapeType.StartObject)
            {
                int j = i + 1;
                while (j < end)
                {
                    int next = SimdJsonElement.NextIndex(tape, j + 1);
                    if (target >= j && target < next)
                    {
                        break;
                    }
                    j = next;
                }
                if (j >= end)
                {
                    break;
                }
                AppendName(path, SimdJsonElement.StringAt(strings, tape[j]));
                if (target == j)
                {
                    break; // the property name itself
                }
                i = j + 1;
            }
            else if (type == TapeType.StartArray)
            {
                int j = i + 1;
                int k = 0;
                while (j < end)
                {
                    int next = SimdJsonElement.NextIndex(tape, j);
                    if (target >= j && target < next)
                    {
                        break;
                    }
                    j = next;
                    k++;
                }
                if (j >= end)
                {
                    break;
                }
                path.Append('[').Append(k.ToString(CultureInfo.InvariantCulture)).Append(']');
                i = j;
            }
            else
            {
                break;
            }
        }
        return path.ToString();
    }

    /// <summary>
    /// <c>.name</c>, or <c>['name']</c> when the name has characters that would make the dotted form ambiguous. The name
    /// comes from the input and ends up in messages and logs: it is cut after <see cref="MaxNameLength"/> characters
    /// (<c>...</c> marks the cut), and in the bracket form its quotes, backslashes and invisible characters (controls,
    /// DEL, U+2028, U+2029) are escaped.
    /// </summary>
    private static void AppendName(StringBuilder path, ReadOnlySpan<byte> utf8)
    {
        // No more than what is kept is decoded, however long the name: a character takes 3 bytes at most (one outside the
        // BMP takes 4, and counts for two), so that what is left here still has more than MaxNameLength characters.
        const int MaxBytes = 3 * (MaxNameLength + 2);
        if (utf8.Length > MaxBytes)
        {
            int length = MaxBytes;
            while ((utf8[length] & 0xC0) == 0x80)
            {
                length--; // not in the middle of a character
            }
            utf8 = utf8.Slice(0, length);
        }
        string name = Encoding.UTF8.GetString(utf8);
        bool cut = name.Length > MaxNameLength;
        if (cut)
        {
            name = name.Substring(0, char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength);
        }
        bool plain = name.Length > 0 && !cut;
        foreach (char c in name)
        {
            if (c is '.' or ' ' or '\'' or '"' or '[' or ']' or '(' or ')' or '\\' or '/' or < ' ' or (char)0x7F or (char)0x2028 or (char)0x2029)
            {
                plain = false;
                break;
            }
        }
        if (plain)
        {
            path.Append('.').Append(name);
            return;
        }
        path.Append("['");
        foreach (char c in name)
        {
            switch (c)
            {
                case '\'': path.Append("\\'"); break;
                case '\\': path.Append("\\\\"); break;
                case '\n': path.Append("\\n"); break;
                case '\r': path.Append("\\r"); break;
                case '\t': path.Append("\\t"); break;
                default:
                    if (c < ' ' || c is (char)0x7F or (char)0x2028 or (char)0x2029)
                    {
                        path.Append('\\').Append('u').Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        path.Append(c);
                    }
                    break;
            }
        }
        if (cut)
        {
            path.Append("...");
        }
        path.Append("']");
    }
}
