namespace Evariops.Formats.SimdJson;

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
