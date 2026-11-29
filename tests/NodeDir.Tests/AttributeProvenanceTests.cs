using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class AttributeProvenanceTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("nodedir-attribute-");
    private string Folder => _folder.FullName;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TransformedSeriesCannotTagReplacementAtTheSamePath(bool copy)
    {
        var target = _folder.CreateSubdirectory("target").FullName;
        var source = copy ? _folder.CreateSubdirectory("incoming").FullName : target;
        var original = Path.Combine(target, "a.txt");
        var replacement = Path.Combine(source, copy ? "a.txt" : "b.txt");
        var archived = Path.Combine(target, "archived.txt");
        File.WriteAllText(original, "original");
        File.WriteAllText(replacement, "replacement");
        var graph = new GraphData([
            Node("goto", ("value", target)), Node("select-range", ("value", "0"), ("end", "0")),
            SetTag("old"), Node("read-attribute", ("attribute", "Tag"), ("type", "String")),
            Rename("^a$", "archived"), Node("goto", ("value", source)),
            copy ? Node("copy", ("value", target)) : Rename("^b$", "a"),
            Node("concat", ("value", ""), ("right", "!")), SetTag(""),
            Node("split", ("value", "Tag == old!")), Node("remove")
        ], [Files(0, 1), Files(1, 2), Files(2, 3), Files(1, 4), Files(copy ? 5 : 0, 6),
            new(3, 7, "attribute", "value"), Files(6, 8), new(7, 8, "value", "value"), Files(8, 9),
            new(9, 10, "matched", "files")]);

        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal("original", File.ReadAllText(original));
        Assert.Equal("replacement", File.ReadAllText(replacement));
        Assert.False(File.Exists(archived));
        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.True(File.Exists(original), "The old file's tag must not select the replacement for Remove.");
        Assert.Equal("replacement", File.ReadAllText(original));
        Assert.Equal("original", File.ReadAllText(archived));
        foreach (var result in new[] { preview, run })
        {
            Assert.Equal(original, Assert.Single(result[6].Files));
            Assert.Equal("old!", Assert.Single(result[7].Series!.Rows).Value);
            Assert.Contains("no longer current", result[8].Error);
            Assert.Empty(result[10].PlannedRemovals);
        }
    }

    [Fact]
    public void WindowsNumberAgreesBetweenAttributeMapAndWire()
    {
        if (!OperatingSystem.IsWindows())
            return;
        // A 16x16 JPEG with EXIF ExposureTime set to the rational 1/3.
        var photo = Path.Combine(Folder, "photo.jpg");
        File.WriteAllBytes(photo, Convert.FromBase64String(
            "/9j/4QA8RXhpZgAASUkqAAgAAAABAGmHBAABAAAAGgAAAAAAAAABAJqCBQABAAAALAAAAAAAAAABAAAAAwAAAP/gABBKRklGAAECAAABAAEAAP/+AA9MYXZjNjMuMS4xMDEA/9sAQwAIBAQEBAQFBQUFBQUGBgYGBgYGBgYGBgYGBwcHCAgIBwcHBgYHBwgICAgJCQkICAgICQkKCgoMDAsLDg4OEREU/8QATAABAQAAAAAAAAAAAAAAAAAAAAYBAQEAAAAAAAAAAAAAAAAAAAYHEAEAAAAAAAAAAAAAAAAAAAAAEQEAAAAAAAAAAAAAAAAAAAAA/8AAEQgAEAAQAwEiAAIRAAMRAP/aAAwDAQACEQMRAD8AiwBNf3//2Q=="));
        const string expected = "0.333333333333333";
        var graph = new GraphData([
            Node("goto", ("value", Folder)),
            Node("read-property", ("value", "System.Photo.ExposureTime"), ("attribute", "Exposure")),
            Node("split", ("value", $"Exposure == {expected}")),
            Node("read-attribute", ("attribute", "Exposure"), ("type", "Number"))
        ], [Files(0, 1), Files(1, 2), Files(1, 3)]);
        var result = WorkflowRunner.Preview(graph, Folder, Folder);
        var row = Assert.Single(result[1].Ports["attribute"].Series!.Rows);
        Assert.Equal(0.333333333333333m, Assert.IsType<decimal>(row.Value));
        Assert.Equal(photo, Assert.Single(result[2].Files));
        Assert.Equal(row, Assert.Single(result[3].Ports["attribute"].Series!.Rows));
        Assert.Equal(expected, Assert.Single(result[1].AttributesFor(photo)).Value);
    }

    private static SavedNode SetTag(string value) => Node("set-attribute", ("attribute", "Tag"), ("value", value), ("type", "String"));
    private static SavedNode Rename(string pattern, string replacement) => Node("rename", ("value", pattern), ("replacement", replacement));
    private static SavedNode Node(string kind, params (string Id, string Value)[] parameters) =>
        new(kind, 0, 0, parameters.ToDictionary(parameter => parameter.Id, parameter => parameter.Value));
    private static SavedLink Files(int from, int to) => new(from, to, "files", "files");
    public void Dispose() => _folder.Delete(recursive: true);
}
