using System;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>Where one <see cref="SchemaElement"/> stands in the schema's tree, and the levels it is read at.</summary>
public readonly struct SchemaNode
{
    /// <summary>The index of the group that holds the element, or -1 for the root.</summary>
    public int Parent { get; init; }

    /// <summary>The index past the element and everything under it: its next sibling's, where it has one.</summary>
    public int End { get; init; }

    /// <summary>The definition level at which the element is there: how many of the fields from the root down to it may be absent.</summary>
    public int DefinitionLevel { get; init; }

    /// <summary>The repetition level at which the element starts again: how many of the fields from the root down to it repeat.</summary>
    public int RepetitionLevel { get; init; }

    /// <summary>The ordinal of the first leaf at or under the element.</summary>
    public int FirstLeaf { get; init; }

    /// <summary>The leaves at or under the element: 1 for a leaf, 0 for a group without a field.</summary>
    public int LeafCount { get; init; }
}

/// <summary>
/// A footer's schema as the tree its depth-first list tells: a group's children follow it, each with its own subtree. The leaves,
/// in their order, are the columns, and a leaf's levels are the most its pages' levels reach.
/// </summary>
/// <remarks>
/// The children of a group at <c>i</c> are met without the rest of the tree:
/// <code>for (int child = i + 1; child &lt; tree.Nodes[i].End; child = tree.Nodes[child].End)</code>
/// </remarks>
public sealed class SchemaTree
{
    /// <summary>How many groups may hold one another under the root.</summary>
    public const int MaxDepth = 64;

    private readonly SchemaElement[] _elements;
    private readonly SchemaNode[] _nodes;
    private readonly int[] _leaves;

    /// <summary>The tree of <paramref name="elements"/>, a footer's <see cref="ParquetFooter.Schema"/>, which it keeps.</summary>
    /// <exception cref="ParquetFormatException">The list is not one tree, whole and no more, or an element is neither a group nor a leaf.</exception>
    public SchemaTree(SchemaElement[] elements)
    {
        ArgumentNullException.ThrowIfNull(elements);
        if (elements.Length == 0 || elements[0].ChildCount < 0 || elements[0].HasType)
        {
            ParquetThrow.Format("The schema's root is not a group.");
        }

        _elements = elements;
        _nodes = new SchemaNode[elements.Length];
        int[] leaves = new int[elements.Length];

        // The groups still open, from the root down, each with the children it has yet to meet.
        Span<(int Group, int Children)> open = stackalloc (int, int)[MaxDepth + 1];
        open[0] = (0, elements[0].ChildCount);
        _nodes[0] = new SchemaNode { Parent = -1 };
        int depth = 0;
        int next = 1;
        int leaf = 0;
        while (depth >= 0)
        {
            ref (int Group, int Children) top = ref open[depth];
            if (top.Children == 0)
            {
                SchemaNode group = _nodes[top.Group];
                _nodes[top.Group] = group with { End = next, LeafCount = leaf - group.FirstLeaf };
                depth--;
                continue;
            }

            top.Children--;
            if (next == elements.Length)
            {
                ParquetThrow.Format("The schema's groups declare more children than the list holds.");
            }

            int index = next++;
            ref readonly SchemaElement element = ref elements[index];
            RequireField(element);
            SchemaNode parent = _nodes[top.Group];
            _nodes[index] = new SchemaNode
            {
                Parent = top.Group,
                End = next,
                DefinitionLevel = parent.DefinitionLevel + (element.Repetition == FieldRepetition.Required ? 0 : 1),
                RepetitionLevel = parent.RepetitionLevel + (element.Repetition == FieldRepetition.Repeated ? 1 : 0),
                FirstLeaf = leaf,
                LeafCount = 1,
            };
            if (element.HasType)
            {
                leaves[leaf++] = index;
                continue;
            }

            if (depth == MaxDepth)
            {
                ParquetThrow.Format($"The schema nests deeper than {MaxDepth} levels.");
            }

            open[++depth] = (index, element.ChildCount);
        }

        if (next != elements.Length)
        {
            ParquetThrow.Format("The schema list holds elements no group claims.");
        }

        _leaves = leaves.AsSpan(0, leaf).ToArray();
    }

    /// <summary>The elements, the root first, in the footer's depth-first order.</summary>
    public ReadOnlySpan<SchemaElement> Elements => _elements;

    /// <summary>The place of each element, in the same order.</summary>
    public ReadOnlySpan<SchemaNode> Nodes => _nodes;

    /// <summary>The index of each leaf's element: a row group's column chunks follow this order.</summary>
    public ReadOnlySpan<int> Leaves => _leaves;

    /// <summary>The names from the root's child down to the element at <paramref name="index"/>; none for the root.</summary>
    public string[] Path(int index)
    {
        int length = 0;
        for (int at = index; at > 0; at = _nodes[at].Parent)
        {
            length++;
        }

        string[] path = new string[length];
        for (int at = index; at > 0; at = _nodes[at].Parent)
        {
            path[--length] = _elements[at].Name;
        }

        return path;
    }

    private static void RequireField(in SchemaElement element)
    {
        if (!element.HasRepetition || element.Repetition is < FieldRepetition.Required or > FieldRepetition.Repeated)
        {
            ParquetThrow.Format($"The schema element '{element.Name}' has no repetition the standard lists.");
        }

        if (element.HasType == element.ChildCount >= 0)
        {
            ParquetThrow.Format($"The schema element '{element.Name}' is {(element.HasType ? "both a group and a leaf" : "neither a group nor a leaf")}.");
        }
    }
}
