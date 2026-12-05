using System.Globalization;
using System.Text;

namespace SimdJson.Internal;

/// <summary>
/// The JSON path of a tape position (<c>$.statuses[3].user.id</c>), for the messages of typed reads. Rebuilt from the
/// tape when an error is reported, so that reading tracks nothing.
/// </summary>
internal static class TapePath
{
    /// <summary>The path from the root (tape index 1) to the value, property name or closing bracket at <paramref name="target"/>.</summary>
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

        int i = 1;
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

    /// <summary><c>.name</c>, or <c>['name']</c> when the name has characters that would make the dotted form ambiguous.</summary>
    private static void AppendName(StringBuilder path, ReadOnlySpan<byte> utf8)
    {
        string name = Encoding.UTF8.GetString(utf8);
        bool plain = name.Length > 0;
        foreach (char c in name)
        {
            if (c is '.' or ' ' or '\'' or '"' or '[' or ']' or '(' or ')' or '\\' or '/' or < ' ')
            {
                plain = false;
                break;
            }
        }
        if (plain)
        {
            path.Append('.').Append(name);
        }
        else
        {
            path.Append("['").Append(name.Replace("'", "\\'", StringComparison.Ordinal)).Append("']");
        }
    }
}
