using NodeDir.Core;
using Xunit;

namespace NodeDir.Tests;

public sealed class AttributeSeriesTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private string Folder => _folder.FullName;
    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public void SeriesZipPositionallyUsingFirstSourcesAndRejectUnequalLengths()
    {
        var a = FileIn("left", "a.png");
        var b = FileIn("left", "b.png");
        FileIn("right", "x.gif");
        FileIn("right", "y.txt");
        var nodes = new[] { Source("left"), Sort(), ReadProperty("System.FileName", "Name"), Source("right"), Sort(), ReadProperty("System.FileExtension", "Extension"),
            Node("concat", ("value", ""), ("right", "")) };
        var links = new[] { FileLink(0, 1), FileLink(1, 2), FileLink(3, 4), FileLink(4, 5),
            new SavedLink(2, 6, "attribute", "value"), new SavedLink(5, 6, "attribute", "right") };
        Assert.Equal([new ValueRow(a, "a.png.gif"), new ValueRow(b, "b.png.txt")], Preview(nodes, links)[6].Series!.Rows);
        FileIn("right", "z.jpg");
        Assert.Contains("same number of rows", Preview(nodes, links)[6].Error);
    }

    [Fact]
    public void RegexNoMatchSurvivesSetReadAndRemoveWithoutBecomingAnEmptyString()
    {
        var a = FileIn("left", "a.png");
        var b = FileIn("left", "b.png");
        var nodes = new[] { Source("left"), Sort(), ReadProperty("System.FileName", "Name"), Node("regex", ("value", ""), ("pattern", "^a()"), ("group", "1")),
            Set("Captured"), Read("Captured"), Node("remove-attribute", ("attribute", "captured")), Read("Captured") };
        var links = new[] { FileLink(0, 1), FileLink(1, 2), new SavedLink(2, 3, "attribute", "value"),
            FileLink(2, 4), new SavedLink(3, 4, "value", "value"), FileLink(4, 5), FileLink(5, 6), FileLink(6, 7) };
        var results = Preview(nodes, links);
        Assert.Equal([new ValueRow(a, ""), new ValueRow(b, null)], results[3].Series!.Rows);
        Assert.Equal(results[3].Series!.Rows, results[5].Ports["attribute"].Series!.Rows);
        Assert.Contains(results[4].AttributesFor(a), attribute => attribute.Key == "Captured" && attribute.Value == "");
        Assert.DoesNotContain(results[4].AttributesFor(b), attribute => attribute.Key == "Captured");
        Assert.All(results[7].Ports["attribute"].Series!.Rows, row => Assert.Null(row.Value));
        Assert.Equal("a.png", File.ReadAllText(a));
        Assert.Equal("b.png", File.ReadAllText(b));
    }

    [Theory]
    [InlineData("Number", "0")]
    [InlineData("Boolean", "false")]
    public void ScalarAttributeValuesAreNotMissing(string type, string literal)
    {
        var path = FileIn("left", "a.png");
        var results = Preview([Source("left"), Set("Flag", type, literal), Read("Flag", type)], [FileLink(0, 1), FileLink(1, 2)]);
        Assert.Contains(results[1].AttributesFor(path), attribute => attribute.Key == "Flag" && attribute.Value == literal);
        Assert.Equal(literal, Assert.Single(results[2].Ports["attribute"].Series!.Rows).DisplayValue);
    }

    [Fact]
    public void OrdinaryFieldsDoNotAcceptEvenASingleValueSeries()
    {
        FileIn("left", "a.png");
        var results = Preview([Source("left"), ReadProperty("System.FileName", "Name"), Source("unused")], [FileLink(0, 1), new(1, 2, "attribute", "value")]);
        Assert.Contains("requires a scalar value", results[2].Error);
    }

    [Fact]
    public void SetAttributeRejectsConflictingDuplicateSourceRows()
    {
        FileIn("left", "a.png");
        FileIn("right", "x.gif");
        FileIn("right", "y.txt");
        var nodes = new[] { Source("left"), Node("merge-files"), ReadProperty("System.FileExtension", "Extension"), Source("right"), Sort(), ReadProperty("System.FileExtension", "Extension"),
            Node("concat", ("value", ""), ("right", "")), Set("Combined") };
        var links = new[] { FileLink(0, 1), new SavedLink(0, 1, "files", "files-b"), FileLink(1, 2), FileLink(3, 4), FileLink(4, 5),
            new SavedLink(2, 6, "attribute", "value"), new SavedLink(5, 6, "attribute", "right"), FileLink(0, 7), new SavedLink(6, 7, "value", "value") };
        Assert.Contains("Conflicting values", Preview(nodes, links)[7].Error);
    }

    [Fact]
    public void SetAttributeRejectsUnmatchedSourceRows()
    {
        FileIn("left", "a.png");
        FileIn("right", "a.png");
        var nodes = new[] { Source("left"), ReadProperty("System.FileName", "Name"), Source("right"), Set("Foreign") };
        var links = new[] { FileLink(0, 1), FileLink(2, 3), new SavedLink(1, 3, "attribute", "value") };
        Assert.Contains("No selected file matches", Preview(nodes, links)[3].Error);
    }

    [Fact]
    public void SaveAsCannotSilentlyChangeTheBaseOfAComputedFolder()
    {
        var actual = _folder.CreateSubdirectory("actual");
        var other = _folder.CreateSubdirectory("projects");
        var graph = new GraphData([Node("concat", ("value", "act"), ("right", "ual")), Source("default")], [new(0, 1, "value", "value")]);
        var path = Path.Combine(other.FullName, "flow.ndir");
        Assert.Throws<InvalidDataException>(() => ProjectFile.Save(path, graph, new(), Folder));
        Assert.False(File.Exists(path));
        Assert.True(actual.Exists);
    }

    private string FileIn(string folder, string name)
    {
        var path = Path.Combine(_folder.CreateSubdirectory(folder).FullName, name);
        File.WriteAllText(path, name);
        return path;
    }

    private SavedNode Source(string folder) => Node("goto", ("value", Path.Combine(Folder, folder)));
    private static SavedNode Sort() => Node("sort", ("value", "System.FileName"), ("descending", "false"));
    private static SavedNode ReadProperty(string property, string name) => Node("read-property", ("value", property), ("attribute", name));
    private static SavedNode Read(string name, string type = "String") => Node("read-attribute", ("attribute", name), ("type", type));
    private static SavedNode Set(string name, string type = "String", string literal = "") => Node("set-attribute", ("attribute", name), ("type", type), ("value", literal));
    private static SavedNode Node(string kind, params (string Id, string Value)[] parameters) => new(kind, 0, 0, parameters.ToDictionary(p => p.Id, p => p.Value));
    private static SavedLink FileLink(int from, int to) => new(from, to, "files", "files");
    private IReadOnlyDictionary<int, NodeResult> Preview(SavedNode[] nodes, SavedLink[] links) => WorkflowRunner.Preview(new(nodes, links), Folder, Folder);
}
