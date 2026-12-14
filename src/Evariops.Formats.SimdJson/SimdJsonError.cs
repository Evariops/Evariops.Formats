namespace Evariops.Formats.SimdJson;

/// <summary>
/// Error codes: invalid JSON, reported by <see cref="SimdJsonParser"/> without allocating, then the errors of typed
/// reads (<see cref="SimdJsonParser.Deserialize{T}"/>), where valid JSON does not fit the target type.
/// </summary>
public enum SimdJsonError
{
    /// <summary>No error.</summary>
    None = 0,

    /// <summary>The input contains no JSON value (empty or only whitespace).</summary>
    Empty = 1,

    /// <summary>The input is larger than the parser supports (2^30 - 1 bytes).</summary>
    InputTooLarge = 2,

    /// <summary>
    /// The document nests objects/arrays deeper than the configured maximum depth; when writing, the object graph is
    /// deeper than the maximum (usually a cycle). Typed reads and writes also report it when the thread is short of
    /// stack, rather than overflow it.
    /// </summary>
    DepthExceeded = 3,

    /// <summary>A string is opened but never closed.</summary>
    UnclosedString = 4,

    /// <summary>A string contains an unescaped control character (below U+0020).</summary>
    UnescapedControlCharacter = 5,

    /// <summary>The input is not valid UTF-8.</summary>
    InvalidUtf8 = 6,

    /// <summary>The document structure is invalid (unexpected character, missing comma, colon or bracket...).</summary>
    InvalidStructure = 7,

    /// <summary>A string contains an invalid escape sequence or an invalid surrogate pair.</summary>
    InvalidEscape = 8,

    /// <summary>Invalid literal: a value starting with 't', 'f' or 'n' is not <c>true</c>, <c>false</c> or <c>null</c>.</summary>
    InvalidLiteral = 9,

    /// <summary>Invalid or out-of-range number.</summary>
    InvalidNumber = 10,

    /// <summary>Unexpected content after the root value.</summary>
    TrailingContent = 11,

    /// <summary>The document ends before an array or object is closed.</summary>
    IncompleteArrayOrObject = 12,

    /// <summary>Typed read: the JSON value is of another kind than the target expects (a string for an <c>int</c>, <c>null</c> for a struct...).</summary>
    UnexpectedType = 13,

    /// <summary>Typed read: the number does not fit the target type (out of range, or not an integer for an integer type).</summary>
    NumberOutOfRange = 14,

    /// <summary>Typed read: the string is not a valid value of the target type (a date, a <see cref="Guid"/>, Base64, an enum name...).</summary>
    InvalidValue = 15,

    /// <summary>Typed read: a required property (C# <c>required</c>, or <c>[JsonRequired]</c>) is missing.</summary>
    MissingRequiredProperty = 16,

    /// <summary>Typed read: the object has a property the type does not have, and the type disallows them.</summary>
    UnknownProperty = 17,
}

/// <summary>Exception thrown by the throwing parse, read and write methods.</summary>
public sealed class SimdJsonException : Exception
{
    /// <summary>Creates an exception for the given error code (only the library throws this exception).</summary>
    internal SimdJsonException(SimdJsonError error)
        : base(GetMessage(error))
    {
        Error = error;
    }

    /// <summary>An exception with the JSON path of the value at fault and a message of its own.</summary>
    internal SimdJsonException(SimdJsonError error, string? path, string message)
        : base(message)
    {
        Error = error;
        Path = path;
    }

    /// <summary>The error code.</summary>
    public SimdJsonError Error { get; }

    /// <summary>
    /// For a typed read, the JSON path of the value at fault (<c>$.statuses[3].user.id</c>); <c>null</c> for invalid
    /// JSON, which has no tree to point into.
    /// </summary>
    public string? Path { get; }

    internal static string GetMessage(SimdJsonError error) => error switch
    {
        SimdJsonError.None => "No error.",
        SimdJsonError.Empty => "The input contains no JSON value.",
        SimdJsonError.InputTooLarge => "The input is too large.",
        SimdJsonError.DepthExceeded => "The document exceeds the maximum nesting depth.",
        SimdJsonError.UnclosedString => "A string is not closed.",
        SimdJsonError.UnescapedControlCharacter => "A string contains an unescaped control character.",
        SimdJsonError.InvalidUtf8 => "The input is not valid UTF-8.",
        SimdJsonError.InvalidStructure => "The JSON document has an invalid structure.",
        SimdJsonError.InvalidEscape => "A string contains an invalid escape sequence.",
        SimdJsonError.InvalidLiteral => "Invalid literal (expected 'true', 'false' or 'null').",
        SimdJsonError.InvalidNumber => "Invalid number.",
        SimdJsonError.TrailingContent => "Unexpected content after the root value.",
        SimdJsonError.IncompleteArrayOrObject => "The document ends inside an array or object.",
        SimdJsonError.UnexpectedType => "The JSON value is of another kind than the target type expects.",
        SimdJsonError.NumberOutOfRange => "The number does not fit the target type.",
        SimdJsonError.InvalidValue => "The JSON string is not a valid value of the target type.",
        SimdJsonError.MissingRequiredProperty => "A required property is missing.",
        SimdJsonError.UnknownProperty => "The object has a property that the target type does not have.",
        _ => "Unknown error.",
    };
}
