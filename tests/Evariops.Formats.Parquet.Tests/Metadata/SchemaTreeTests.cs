namespace Evariops.Formats.Parquet.Tests;

/// <summary>The schema's tree out of its depth-first list, and each list that is no tree refused.</summary>
public sealed class SchemaTreeTests
{
    /// <summary>A list and a map as the standard structures them, between two flat columns.</summary>
    [Fact]
    public void EachElementHasItsPlaceAndItsLevels()
    {
        SchemaTree tree = new(
        [
            Root(4),
            Leaf("id", FieldRepetition.Required),
            Group("tags", FieldRepetition.Optional, 1),
            Group("list", FieldRepetition.Repeated, 1),
            Leaf("element", FieldRepetition.Optional),
            Group("sizes", FieldRepetition.Required, 1),
            Group("key_value", FieldRepetition.Repeated, 2),
            Leaf("key", FieldRepetition.Required),
            Leaf("value", FieldRepetition.Optional),
            Leaf("note", FieldRepetition.Optional),
        ]);

        Assert.Equal([1, 4, 7, 8, 9], tree.Leaves);
        Assert.Equal(["id", "tags.list.element", "sizes.key_value.key", "sizes.key_value.value", "note"], tree.Leaves.ToArray().Select(leaf => string.Join('.', tree.Path(leaf))));
        Assert.Empty(tree.Path(0));
        Assert.Equal([(0, 0), (3, 1), (1, 1), (2, 1), (1, 0)], tree.Leaves.ToArray().Select(leaf => (tree.Nodes[leaf].DefinitionLevel, tree.Nodes[leaf].RepetitionLevel)));
        Assert.Equal([-1, 0, 0, 2, 3, 0, 5, 6, 6, 0], tree.Nodes.ToArray().Select(node => node.Parent));
        Assert.Equal([10, 2, 5, 5, 5, 9, 9, 8, 9, 10], tree.Nodes.ToArray().Select(node => node.End));
        Assert.Equal([(0, 5), (0, 1), (1, 1), (1, 1), (1, 1), (2, 2), (2, 2), (2, 1), (3, 1), (4, 1)], tree.Nodes.ToArray().Select(node => (node.FirstLeaf, node.LeafCount)));

        // The children of a group, met as the type says.
        List<string> fields = [];
        for (int child = 1; child < tree.Nodes[0].End; child = tree.Nodes[child].End)
        {
            fields.Add(tree.Elements[child].Name);
        }

        Assert.Equal(["id", "tags", "sizes", "note"], fields);
    }

    /// <summary>A file of rows without columns, and a group without a field: trees, which a reader of values has nothing to read from.</summary>
    [Fact]
    public void AGroupWithoutAFieldHasNoLeaf()
    {
        Assert.Equal((1, 0), (new SchemaTree([Root(0)]).Nodes[0].End, new SchemaTree([Root(0)]).Leaves.Length));
        SchemaTree tree = new([Root(2), Group("empty", FieldRepetition.Optional, 0), Leaf("a", FieldRepetition.Required)]);
        Assert.Equal((2, 0, 0), (tree.Nodes[1].End, tree.Nodes[1].FirstLeaf, tree.Nodes[1].LeafCount));
        Assert.Equal([2], tree.Leaves);
    }

    [Fact]
    public void AListThatIsNoTreeIsRefused()
    {
        SchemaElement leaf = Leaf("a", FieldRepetition.Required);
        Refuses([]);
        Refuses([leaf]);
        Refuses([Root(-1)]);
        Refuses([Root(1)]);
        Refuses([Root(int.MaxValue), leaf]);
        Refuses([Root(1), leaf, leaf]);
        Refuses([Root(1), Group("g", FieldRepetition.Required, 2), leaf]);
        Refuses([Root(1), leaf with { ChildCount = 1 }, leaf]);
        Refuses([Root(1), leaf with { HasType = false }]);
        Refuses([Root(1), leaf with { HasRepetition = false }]);
        Refuses([Root(1), leaf with { Repetition = (FieldRepetition)3 }]);
        Refuses([Root(1), leaf with { Repetition = (FieldRepetition)(-1) }]);

        static void Refuses(SchemaElement[] elements) => Assert.Throws<ParquetFormatException>(() => new SchemaTree(elements));
    }

    [Theory]
    [InlineData(SchemaTree.MaxDepth, true)]
    [InlineData(SchemaTree.MaxDepth + 1, false)]
    [InlineData(100_000, false)]
    public void GroupsNestToADepthAndNoFurther(int groups, bool read)
    {
        SchemaElement[] elements = [Root(1), .. Enumerable.Repeat(Group("g", FieldRepetition.Repeated, 1), groups), Leaf("a", FieldRepetition.Optional)];
        if (read)
        {
            Assert.Equal((groups + 1, groups), (new SchemaTree(elements).Nodes[^1].DefinitionLevel, new SchemaTree(elements).Nodes[^1].RepetitionLevel));
        }
        else
        {
            Assert.Throws<ParquetFormatException>(() => new SchemaTree(elements));
        }
    }

    private static SchemaElement Root(int children) => new() { Name = "schema", ChildCount = children };

    private static SchemaElement Group(string name, FieldRepetition repetition, int children) => new() { Name = name, HasRepetition = true, Repetition = repetition, ChildCount = children };

    private static SchemaElement Leaf(string name, FieldRepetition repetition) => new() { Name = name, HasRepetition = true, Repetition = repetition, HasType = true, Type = PhysicalType.Int32, ChildCount = -1 };
}
