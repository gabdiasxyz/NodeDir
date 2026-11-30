using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class FileGroupsTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("nodedir-groups-");

    [Fact]
    public void MergeFilesSavesItsCanonicalIdAndRejectsTheOldId()
    {
        Assert.Equal("Merge Files", NodeRegistry.Get("merge-files").Name);
        var project = Path.Combine(_folder.FullName, "merge.ndir");
        var graph = new GraphData([Node("merge-files")], []);
        ProjectFile.Save(project, graph, new(), _folder.FullName);
        Assert.Equal("merge-files", Assert.Single(ProjectFile.Load(project).Graph.Nodes).Kind);
        File.WriteAllText(project, File.ReadAllText(project).Replace("\"merge-files\"", "\"merge\"", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => ProjectFile.Load(project));
    }

    [Fact]
    public void NamedEmptyGroupCanBeSelectedButUnknownNameFails()
    {
        var graph = new GraphData([
            Node("goto", "."), Node("group", "Empty"), Node("select-group", "empty"), Node("select-group", "Other")
        ], [Files(0, 1), Groups(1, 2), Groups(1, 3)]);

        var results = Preview(graph);
        Assert.Null(results[2].Error);
        Assert.Empty(results[2].Files);
        Assert.Contains("Unknown group: Other", results[3].Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GroupSelectionPreservesTheEpochOfCachedFiles(bool combineNames)
    {
        var first = Write("002.txt", "first");
        var second = Write("x.txt", "second");
        var third = Write("sub/keep.txt", "third");
        var graph = new GraphData([
            Node("goto", "."), Node("group", "Cached"), Rename("{###}"), Node("goto", "sub"),
            Node("group", combineNames ? "cached" : "Other"), Node("merge-groups"), Node("select-group", "CACHED"), Rename("wrong-{###}")
        ], [Files(0, 1), Files(0, 2), Files(3, 4), Groups(1, 5), new(4, 5, "groups", "groups-b"), Groups(5, 6), Files(6, 7)]);

        var preview = Preview(graph);
        Assert.Equal("first", File.ReadAllText(first));
        Assert.Equal("second", File.ReadAllText(second));
        Assert.Equal("third", File.ReadAllText(third));
        var run = Run(graph);
        Assert.All(run.Values, result => Assert.Null(result.Error));
        Assert.Equal(combineNames ? new[] { third } : Array.Empty<string>(), run[6].Files);
        Assert.Equal(run[6].Files, preview[6].Files);
        Assert.Equal(combineNames ? 1 : 0, run[7].Effect!.Succeeded);
        Assert.Equal(preview[7].Files, run[7].Files);
        Assert.Equal("second", File.ReadAllText(first));
        Assert.Equal("first", File.ReadAllText(Path.Combine(_folder.FullName, "001.txt")));
        Assert.False(File.Exists(Path.Combine(_folder.FullName, "wrong-001.txt")));
        if (combineNames)
        {
            Assert.Contains("already renamed", run[5].Warning);
            Assert.Equal("third", File.ReadAllText(Assert.Single(run[7].Files)));
        }
        else
            Assert.Contains("already renamed", run[6].Warning);
    }

    [Fact]
    public void GroupByAttributeUsesTypedEqualityAndFirstAppearanceIncludingMissing()
    {
        var missing = Write("a/missing.txt", "a");
        var text = Write("b/text.txt", "b");
        var sameText = Write("b/other.txt", "b2");
        var number = Write("c/number.txt", "c");
        var flag = Write("d/flag.txt", "d");
        var graph = new GraphData([
            Node("goto", "a"), Node("goto", "b"), Set("Extension", "String", "1"), Node("merge-files"),
            Node("goto", "c"), Set("Extension", "Number", "1.0"), Node("merge-files"),
            Node("goto", "d"), Set("Extension", "Boolean", "true"), Node("merge-files"),
            AttributeGroup("Extension"), AttributeGroup("Name")
        ], [Files(0, 3), Files(1, 2), new(2, 3, "files", "files-b"), Files(3, 6), Files(4, 5), new(5, 6, "files", "files-b"),
            Files(6, 9), Files(7, 8), new(8, 9, "files", "files-b"), Files(9, 10), Files(9, 11)]);

        var results = Preview(graph);
        Assert.Null(results[10].Error);
        Assert.Collection(results[10].Groups,
            group => AssertGroup(group, "Missing", missing),
            group => AssertGroup(group, "Extension_0", sameText, text),
            group => AssertGroup(group, "Extension_1", number),
            group => AssertGroup(group, "Extension_2", flag));
        Assert.Contains("Unknown file attribute: Name", results[11].Error);
    }

    [Theory]
    [InlineData("draft", "DRAFT", null)]
    [InlineData("draft", "Approved Set", null)]
    [InlineData("draft", "Other", "already exists")]
    [InlineData("missing", "Approved", "Unknown group")]
    [InlineData("  ", "Approved", "Enter a group name")]
    [InlineData("draft", "  ", "Enter a new group name")]
    public void RenameGroupChangesOnlyTheMatchingName(string name, string replacement, string? error)
    {
        var file = Write("a/input.txt", "contents");
        var other = Write("b/other.txt", "other");
        var graph = new GraphData([
            Node("goto", "a"), Node("group", "Draft"), Node("goto", "b"), Node("group", "other"), Node("merge-groups"),
            RenameGroup(name, replacement), Node("select-group", replacement)
        ], [Files(0, 1), Files(2, 3), Groups(1, 4), new(3, 4, "groups", "groups-b"), Groups(4, 5), Groups(5, 6)]);

        var results = Preview(graph);
        if (error is not null)
        {
            Assert.Contains(error, results[5].Error);
            Assert.Empty(results[6].Files);
            return;
        }
        Assert.Null(results[5].Error);
        Assert.Collection(results[5].Groups, group => AssertGroup(group, replacement, file), group => AssertGroup(group, "other", other));
        Assert.Equal(file, Assert.Single(results[6].Files));
        Assert.Equal("Draft", results[4].Groups[0].Name);
    }

    [Fact]
    public void SavedGroupSubnetRoundTripsCopyProvenanceAndAttributes()
    {
        var file = Write("input/original.txt", "source");
        var copy = Path.Combine(_folder.FullName, "output", "original.txt");
        var graph = new GraphData([
            Node("goto", "input"), Set("Tag", "String", "keep"), Node("copy", "output"), Node("group", "Sources"),
            GroupSubnet(), RenameGroup("Sources", "Copied"), Node("select-group", "copied"), Node("remove")
        ], [Files(0, 1), Files(1, 2), new(2, 3, "copied-sources", "files"), Groups(3, 4), Groups(4, 5), Groups(5, 6), Files(6, 7)]);
        var project = Path.Combine(_folder.FullName, "copy.ndir");
        ProjectFile.Save(project, graph, new(), _folder.FullName);
        Assert.Contains("\"FileGroups\"", File.ReadAllText(project));
        var loaded = ProjectFile.Load(project).Graph;
        Assert.Equal("FileGroups", Assert.Single(GraphPorts.Inputs(loaded.Nodes[4])).Type.ToString());
        Assert.Equal("FileGroups", Assert.Single(GraphPorts.Outputs(loaded.Nodes[4])).Type.ToString());

        var preview = Preview(loaded);
        Assert.Equal(file, Assert.Single(preview[7].PlannedRemovals));
        Assert.Contains(copy, preview[7].PlannedFiles!);
        Assert.Equal(KeyValuePair.Create("Tag", "keep"), Assert.Single(preview[4].Groups[0].Selection.AttributesFor(file)));
        Assert.Equal("source", File.ReadAllText(file));
        Assert.False(File.Exists(copy));

        var result = Run(loaded)[7];
        Assert.Empty(result.Effect!.Diagnostics);
        Assert.Equal(copy, Assert.Single(result.Files));
        Assert.False(File.Exists(file));
        Assert.Equal("source", File.ReadAllText(copy));
    }

    [Fact]
    public void GroupMergeKeepsFirstSpellingPortOrderAndDuplicateFiles()
    {
        var a = Write("a/a.txt", "a");
        var b = Write("b/b.txt", "b");
        var graph = new GraphData([
            Node("goto", "a"), Node("group", "BATCH"), Node("merge-groups"), Node("goto", "b"), Node("group", "batch"),
            Node("merge-groups"), Node("select-group", "Batch")
        ], [Files(0, 1), Groups(1, 2), new(1, 2, "groups", "groups-b"), Files(3, 4),
            new(4, 5, "groups", "groups-b"), Groups(2, 5), Groups(5, 6)]);
        var results = Preview(graph);
        AssertGroup(Assert.Single(results[5].Groups), "BATCH", a, a, b);
        Assert.Equal(new[] { a, a, b }, results[6].Files);
    }

    [Fact]
    public void MergedGroupDoesNotMakeAReplacedRelatedCopyCurrent()
    {
        var original = Write("source/original.txt", "source");
        var replacement = Write("replacement/original.txt", "replacement");
        var copied = Path.Combine(_folder.FullName, "copies", "original.txt");
        var movedCopy = Path.Combine(_folder.FullName, "copies", "moved.txt");
        var graph = new GraphData([
            Node("goto", "source"), Node("copy", "copies"), Node("group", "Sources"), Rename("moved"),
            Node("goto", "replacement"), Node("copy", "copies"), Node("goto", "empty"), Node("group", "sources"),
            Node("merge-groups"), Node("select-group", "Sources"), Node("remove")
        ], [Files(0, 1), new(1, 2, "copied-sources", "files"), Files(1, 3), Files(4, 5), Files(6, 7),
            Groups(2, 8), new(7, 8, "groups", "groups-b"), Groups(8, 9), Files(9, 10)]);
        _folder.CreateSubdirectory("empty");

        var preview = Preview(graph);
        Assert.Empty(preview[10].PlannedRemovals);
        Assert.Contains("related copy is no longer available", Assert.Single(preview[10].Effect!.Diagnostics).Reason);
        Assert.False(Directory.Exists(Path.GetDirectoryName(copied)));
        var run = Run(graph);
        Assert.Contains("related copy is no longer available", Assert.Single(run[10].Effect!.Diagnostics).Reason);
        Assert.Equal("source", File.ReadAllText(original));
        Assert.Equal("source", File.ReadAllText(movedCopy));
        Assert.Equal("replacement", File.ReadAllText(replacement));
        Assert.Equal("replacement", File.ReadAllText(copied));
    }

    [Fact]
    public void QueuePriorityReachesAnEffectThroughAFileGroupsSubnet()
    {
        var other = Write("other/same.txt", "other");
        var priority = Write("priority/same.txt", "priority");
        var output = Path.Combine(_folder.FullName, "output", "same.txt");
        var graph = new GraphData([
            Node("goto", "other"), Node("copy", "output"), Node("goto", "priority"), Node("run-queue", "-1"),
            Node("group", "Ready"), GroupSubnet(), Node("select-group", "Ready"), Node("copy", "output")
        ], [Files(0, 1), Files(2, 3), Files(3, 4), Groups(4, 5), Groups(5, 6), Files(6, 7)]);
        var preview = Preview(graph);
        Assert.Equal(output, Assert.Single(preview[7].Files));
        Assert.Empty(preview[1].Files);
        Assert.False(File.Exists(output));
        var run = Run(graph);
        Assert.Equal(output, Assert.Single(run[7].Files));
        Assert.Empty(run[1].Files);
        Assert.Equal("priority", File.ReadAllText(output));
        Assert.Equal("priority", File.ReadAllText(priority));
        Assert.Equal("other", File.ReadAllText(other));
    }

    private IReadOnlyDictionary<int, NodeResult> Preview(GraphData graph) => WorkflowRunner.Preview(graph, _folder.FullName, _folder.FullName);
    private IReadOnlyDictionary<int, NodeResult> Run(GraphData graph) => WorkflowRunner.Run(graph, _folder.FullName, _folder.FullName);
    private string Write(string name, string contents)
    {
        var path = Path.GetFullPath(name, _folder.FullName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
        return path;
    }
    private static SavedNode Node(string kind, string? value = null) => new(kind, 0, 0, value is null ? new() : new() { ["value"] = value });
    private static SavedNode Rename(string replacement) => new("rename", 0, 0, new() { ["value"] = "^.+$", ["replacement"] = replacement });
    private static SavedNode RenameGroup(string name, string replacement) => new("rename-group", 0, 0, new() { ["value"] = name, ["new-name"] = replacement });
    private static SavedNode Set(string name, string type, string value) => new("set-attribute", 0, 0,
        new() { ["attribute"] = name, ["type"] = type, ["value"] = value });
    private static SavedNode AttributeGroup(string name) => new("group-by-attribute", 0, 0, new() { ["attribute"] = name });
    private static SavedNode GroupSubnet() => new("subnet", 0, 0, new(), Name: "Pass groups", Network: new([
        new("input", 0, 0, new(), Port: new("groups", "Groups", PortType.FileGroups)),
        new("output", 0, 0, new(), Port: new("groups", "Groups", PortType.FileGroups))
    ], [new(0, 1, "port", "port")]));
    private static void AssertGroup(FileGroup group, string name, params string[] files)
    {
        Assert.Equal(name, group.Name);
        Assert.Equal(files, group.Selection.Files);
    }
    private static SavedLink Files(int from, int to) => new(from, to, "files", "files");
    private static SavedLink Groups(int from, int to) => new(from, to, "groups", "groups");
    public void Dispose() => _folder.Delete(recursive: true);
}
