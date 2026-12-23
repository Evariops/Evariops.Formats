namespace Evariops.Formats.SimdJson;

/// <summary>
/// Marks a member whose strings come again and again from one document to the next, such as a kind, a unit or the name of a
/// server: typed reads then give the same <see cref="string"/> for the same text, rather than a new one each time.
/// </summary>
/// <remarks>
/// <para>
/// For a <see cref="string"/>, a collection of strings, or a dictionary, whose keys count as well as its strings. On any other
/// member, it is a build error. It changes nothing to what is read, nor to what is written.
/// </para>
/// <para>
/// The strings are found in a table of 4,096 places, one for the whole process, which keeps the last ones read, up to 128
/// characters of ASCII each. So:
/// </para>
/// <list type="bullet">
/// <item>do not mark a member that may hold a secret: its last values would stay in memory;</item>
/// <item>do not mark a member whose values are all different, such as an identifier: looking for each of them is time lost, and
/// they would take the places of the others.</item>
/// </list>
/// <para>
/// It is worth it for objects that are kept, a cache for instance, which then hold one string instead of thousands. For objects
/// dropped as soon as they are read, a new string costs about as much as finding the last one.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, Inherited = false, AllowMultiple = false)]
public sealed class SimdJsonRepeatedAttribute : Attribute;
