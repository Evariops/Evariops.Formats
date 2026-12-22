using System.Globalization;
using System.Text;

namespace Evariops.Formats.SimdJson.SourceGeneration;

/// <summary>
/// The naming policies of System.Text.Json (<c>JsonKnownNamingPolicy</c>), applied at build time. Ported from
/// <c>JsonCamelCaseNamingPolicy</c> and <c>JsonSeparatorNamingPolicy</c>, and tested against them.
/// </summary>
internal static class NamingPolicies
{
    // JsonKnownNamingPolicy values.
    public const int Unspecified = 0;
    public const int CamelCase = 1;
    public const int SnakeCaseLower = 2;
    public const int SnakeCaseUpper = 3;
    public const int KebabCaseLower = 4;
    public const int KebabCaseUpper = 5;

    /// <summary>Whether <see cref="Apply"/> has the algorithm of <paramref name="policy"/> (.NET 11 adds <c>PascalCase</c>, 6, which it does not have).</summary>
    public static bool IsKnown(int policy) => policy is >= Unspecified and <= KebabCaseUpper;

    public static string Apply(int policy, string name) => policy switch
    {
        CamelCase => ToCamelCase(name),
        SnakeCaseLower => ToSeparated(name, '_', lowercase: true),
        SnakeCaseUpper => ToSeparated(name, '_', lowercase: false),
        KebabCaseLower => ToSeparated(name, '-', lowercase: true),
        KebabCaseUpper => ToSeparated(name, '-', lowercase: false),
        _ => name,
    };

    private static string ToCamelCase(string name)
    {
        if (name.Length == 0 || !char.IsUpper(name[0]))
        {
            return name;
        }
        char[] chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (i == 1 && !char.IsUpper(chars[i]))
            {
                break;
            }
            bool hasNext = i + 1 < chars.Length;
            // Stop when the next character is already lowercase.
            if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
            {
                // If the next character is a space, lowercase the current one before stopping.
                if (chars[i + 1] == ' ')
                {
                    chars[i] = char.ToLowerInvariant(chars[i]);
                }
                break;
            }
            chars[i] = char.ToLowerInvariant(chars[i]);
        }
        return new string(chars);
    }

    private enum SeparatorState
    {
        NotStarted,
        UppercaseLetter,
        LowercaseLetterOrDigit,
        SpaceSeparator,
    }

    private static string ToSeparated(string name, char separator, bool lowercase)
    {
        var result = new StringBuilder(name.Length + (name.Length / 4));
        SeparatorState state = SeparatorState.NotStarted;
        for (int i = 0; i < name.Length; i++)
        {
            char current = name[i];
            UnicodeCategory category = char.GetUnicodeCategory(current);
            switch (category)
            {
                case UnicodeCategory.UppercaseLetter:
                    switch (state)
                    {
                        case SeparatorState.LowercaseLetterOrDigit:
                        case SeparatorState.SpaceSeparator:
                            result.Append(separator);
                            break;
                        case SeparatorState.UppercaseLetter:
                            // A run of uppercase letters stays together, except its last letter when a lowercase one
                            // follows: XMLReader -> xml_reader, SHA512Hash -> sha512_hash.
                            if (i + 1 < name.Length && char.IsLower(name[i + 1]))
                            {
                                result.Append(separator);
                            }
                            break;
                    }
                    if (lowercase)
                    {
                        current = char.ToLowerInvariant(current);
                    }
                    result.Append(current);
                    state = SeparatorState.UppercaseLetter;
                    break;

                case UnicodeCategory.LowercaseLetter:
                case UnicodeCategory.DecimalDigitNumber:
                    if (state == SeparatorState.SpaceSeparator)
                    {
                        result.Append(separator);
                    }
                    if (!lowercase && category == UnicodeCategory.LowercaseLetter)
                    {
                        current = char.ToUpperInvariant(current);
                    }
                    result.Append(current);
                    state = SeparatorState.LowercaseLetterOrDigit;
                    break;

                case UnicodeCategory.SpaceSeparator:
                    // Spaces are trimmed at both ends and become one separator between words.
                    if (state != SeparatorState.NotStarted)
                    {
                        state = SeparatorState.SpaceSeparator;
                    }
                    break;

                default:
                    // Other characters (the separator itself, surrogates...) are kept and reset the state.
                    result.Append(current);
                    state = SeparatorState.NotStarted;
                    break;
            }
        }
        return result.ToString();
    }
}
