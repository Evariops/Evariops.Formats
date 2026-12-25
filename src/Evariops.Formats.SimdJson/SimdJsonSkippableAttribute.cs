namespace Evariops.Formats.SimdJson;

/// <summary>
/// Marks a member that some callers do without: a parser created with <see cref="SimdJsonParser.SkipSkippableMembers"/> skips it,
/// and the others read it.
/// </summary>
/// <remarks>
/// For a member that is large and seldom needed, so that one type serves both the caller who wants all of it and the one who
/// would drop that member as soon as it is read. The object is then as if the JSON did not have the property, whose value is
/// still validated as JSON. A required member cannot be skipped: marking one is a build error.
/// </remarks>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, Inherited = false, AllowMultiple = false)]
public sealed class SimdJsonSkippableAttribute : Attribute;
