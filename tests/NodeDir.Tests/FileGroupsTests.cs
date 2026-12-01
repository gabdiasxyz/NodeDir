using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class FileGroupsTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("nodedir-groups-");

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public void CommonFileInheritsAttributesFromBothSides(string operation)
    {
        var file = Write("shared/a.txt", "a");
        var graph = new GraphData([Node("goto", "shared"), Set("Left", "Number", "1"), Set("Right", "Boolean", "true"),
            Set("Conflict", "String", "A"), Set("conflict", "String", "B"), Operation("file-set-operations", operation)],
            [Files(0, 1), Files(0, 2), Files(1, 3), Files(2, 4), Files(3, 5), new(4, 5, "files", "files-b")]);

        var result = Preview(graph)[5];
        Assert.Equal(file, Assert.Single(result.Files));
        var attributes = result.AttributesFor(file).ToDictionary();
        Assert.Equal("1", attributes["Left"]);
        Assert.Equal("true", attributes["Right"]);
        Assert.Equal("A", attributes["Conflict"]);
        Assert.DoesNotContain("Duplicate", attributes.Keys);
    }

    [Theory]
    [InlineData("true", "false")]
    [InlineData("false", "true")]
    public void BranchAndGroupSetOperationsForwardTheWholeGroup(string condition, string inactivePort)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName, "a.txt");
            File.WriteAllText(file, "content");
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = folder.FullName }),
                new("group", 0, 0, new() { ["value"] = "Original" }),
                new("branch", 0, 0, new() { ["type"] = "File Groups", ["condition"] = condition }),
                new("group-set-operations", 0, 0, new() { ["operation"] = "2" })
            ], [new(0, 1, "files", "files"), new(1, 2, "groups", "files"), new(2, 3, "true", "groups"), new(2, 3, "false", "groups-b")]);
            var result = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            var branch = result[2];
            Assert.True((inactivePort == "true" ? branch : branch.Ports[inactivePort]).IsInactive);
            Assert.Same(Assert.Single(result[1].Groups), Assert.Single(result[3].Groups));
            Assert.Equal([file], result[3].Groups[0].Selection.Files);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("true", false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    [InlineData("false", true)]
    public void ASetJoinForwardsTheSingleActiveInputWhenOperationIsInactive(string condition, bool groups)
    {
        var file = Write("source/a.txt", "original");
        var inactive = condition == "true" ? "false" : "true";
        var selection = groups ? "groups" : "files";
        var graph = new GraphData([
            Node("goto", "source"), new("branch", 0, 0, new() { ["condition"] = condition }),
            Node("count-files"), groups ? Node("group", "Original") : Node("scan", ".txt"),
            new("branch", 0, 0, new() { ["condition"] = condition, ["type"] = groups ? "File Groups" : "Files" }),
            Operation(groups ? "group-set-operations" : "file-set-operations", "2")
        ], [Files(0, 1), new(1, 2, inactive, "files"), Files(0, 3), new(3, 4, selection, "files"),
            new(4, 5, "true", selection), new(4, 5, "false", selection + "-b"), new(2, 5, "value", "operation")]);

        foreach (var results in new[] { Preview(graph), Run(graph) })
        {
            Assert.False(results[5].IsInactive);
            Assert.Null(results[5].Error);
            Assert.Equal([file], groups ? Assert.Single(results[5].Groups).Selection.Files : results[5].Files);
        }
    }

    [Fact]
    public void AppendMarksOnlyOneOccurrencePerPathAndSplitCanSelectIt()
    {
        var shared = Write("shared/a.txt", "a");
        var unique = Write("unique/b.txt", "b");
        var graph = new GraphData([Node("goto", "shared"), Node("goto", "unique"), Operation("file-set-operations", "0"),
            Operation("file-set-operations", "0"), Operation("file-set-operations", "0"),
            Node("split", "Duplicate == true"), Set("Tag", "String", "after split"),
            Node("read-attribute") with { Parameters = new() { ["attribute"] = "Duplicate", ["type"] = "Boolean" } }],
            [Files(0, 2), new(1, 2, "files", "files-b"), Files(2, 3), new(0, 3, "files", "files-b"),
             Files(3, 4), new(0, 4, "files", "files-b"), Files(4, 5), new(5, 6, "matched", "files"), Files(6, 7)]);

        var results = Run(graph);
        Assert.DoesNotContain(results[2].AttributesFor(unique), pair => pair.Key == "Duplicate");
        Assert.Equal(new[] { shared, unique, shared, shared }, results[4].Files);
        Assert.Equal(new[] { "false", "false", "true", "false" }, Enumerable.Range(0, 4)
            .Select(row => Assert.Single(results[4].AttributesAt(row), pair => pair.Key == "Duplicate").Value));
        Assert.Equal(shared, Assert.Single(results[5].Files));
        Assert.Equal(new[] { shared, unique, shared }, results[5].Ports["unmatched"].Files);
        Assert.Equal(true, Assert.Single(results[7].Ports["attribute"].Series!.Rows).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UniqueAppendClearsGeneratedDuplicate(bool throughIntersection)
    {
        var a = Write("shared/a.txt", "a");
        var b = Write("unique/b.txt", "b");
        var graph = new GraphData([
            Node("goto", "shared"), Set("Tag", "String", "keep"), Operation("file-set-operations", "0"),
            Node("split", "Duplicate == true"), Operation("file-set-operations", "2"),
            Node("goto", "unique"), Operation("file-set-operations", "0")
        ], [Files(0, 1), Files(1, 2), new(1, 2, "files", "files-b"), Files(2, 3),
            Files(0, 4), new(3, 4, "matched", "files-b"),
            throughIntersection ? Files(4, 6) : new(3, 6, "matched", "files"), new(5, 6, "files", "files-b")]);

        var results = Run(graph);
        Assert.Equal(a, Assert.Single(results[3].Files));
        if (throughIntersection)
            Assert.Equal("true", Assert.Single(results[4].AttributesAt(0), pair => pair.Key == "Duplicate").Value);
        Assert.Equal(new[] { a, b }, results[6].Files);
        Assert.Equal(KeyValuePair.Create("Tag", "keep"), Assert.Single(results[6].AttributesAt(0)));
        Assert.Empty(results[6].AttributesAt(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AppendOverwritesExplicitDuplicateRegardlessOfCasing(bool repeats)
    {
        var a = Write("shared/a.txt", "a");
        var b = Write("unique/b.txt", "b");
        var graph = new GraphData([
            Node("goto", "shared"), Set("dUpLiCaTe", "Boolean", "true"),
            Node("goto", "unique"), Operation("file-set-operations", "0")
        ], [Files(0, 1), Files(1, 3), new(repeats ? 1 : 2, 3, "files", "files-b")]);

        var result = Run(graph)[3];
        Assert.Equal(new[] { a, repeats ? a : b }, result.Files);
        Assert.Empty(result.AttributesFor(a));
        Assert.Equal(repeats ? [KeyValuePair.Create("Duplicate", "false"), KeyValuePair.Create("Duplicate", "true")] : [],
            Enumerable.Range(0, 2).SelectMany(result.AttributesAt));
    }

    [Theory]
    [InlineData("0", "shared.common,a.left,shared.common,b.right")]
    [InlineData("1.0", "shared.common,a.left,b.right")]
    [InlineData("2", "shared.common")]
    [InlineData("3", "a.left")]
    [InlineData("4", "b.right")]
    public void FileOperationsUseConnectedNumberAndKeepInputOrder(string index, string expected)
    {
        var shared = Write("files/shared.common", "same contents");
        var a = Write("files/a.left", "same contents");
        var b = Write("files/b.right", "same contents");
        var graph = new GraphData([
            Node("goto", "files"), Node("scan", ".left"), Node("scan", ".right"), Node("scan", ".common"),
            Operation("file-set-operations", "0"), Operation("file-set-operations", "0"),
            Node("variable", index) with { VariableType = PortType.Number }, Operation("file-set-operations", "0")
        ], [Files(0, 1), Files(0, 2), Files(0, 3), Files(3, 4), new(1, 4, "files", "files-b"),
            Files(3, 5), new(2, 5, "files", "files-b"), Files(4, 7), new(5, 7, "files", "files-b"),
            new(6, 7, "value", "operation")]);

        foreach (var results in new[] { Preview(graph), Run(graph) })
        {
            Assert.Null(results[7].Error);
            Assert.Equal(expected.Split(','), results[7].Files.Select(Path.GetFileName));
        }
        Assert.All(new[] { shared, a, b }, path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData("0", "Draft,Left,Right", 2)]
    [InlineData("1", "Draft,Left,Right", 1)]
    [InlineData("2", "Draft", 1)]
    [InlineData("3", "Left", 1)]
    [InlineData("4", "Right", 1)]
    public void GroupOperationsCompareNamesAndKeepWholeGroups(string index, string expected, int firstFileCount)
    {
        var a = Write("a/a.txt", "a");
        var b = Write("b/b.txt", "b");
        var graph = new GraphData([
            Node("goto", "a"), Node("goto", "b"), Node("group", "Draft"), Node("group", "draft"),
            Node("group", "Left"), Node("group", "Right"), Operation("group-set-operations", "0"),
            Operation("group-set-operations", "0"), Operation("group-set-operations", index)
        ], [Files(0, 2), Files(1, 3), Files(0, 4), Files(1, 5), Groups(2, 6), new(4, 6, "groups", "groups-b"),
            Groups(3, 7), new(5, 7, "groups", "groups-b"), Groups(6, 8), new(7, 8, "groups", "groups-b")]);

        var result = Preview(graph)[8];
        Assert.Null(result.Error);
        Assert.Equal(expected.Split(','), result.Groups.Select(g => g.Name));
        Assert.Equal(firstFileCount, result.Groups[0].Selection.Files.Count);
        Assert.Equal(index == "4" ? b : a, result.Groups[0].Selection.Files[0]);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("5")]
    [InlineData("1.5")]
    public void ConnectedChoiceRejectsInvalidIndices(string index)
    {
        Write("a/a.txt", "a");
        var graph = new GraphData([Node("goto", "a"), Node("variable", index) with { VariableType = PortType.Number },
            Operation("file-set-operations", "0")], [Files(0, 2), new(0, 2, "files", "files-b"), new(1, 2, "value", "operation")]);
        Assert.Contains("Operation requires a whole-number index from 0 to 4", Run(graph)[2].Error);
    }

    private static SavedNode Operation(string kind, string index) => new(kind, 0, 0, new() { ["operation"] = index });

    [Theory]
    [InlineData("file-set-operations", "File Set Operations", "merge-files")]
    [InlineData("group-set-operations", "Group Set Operations", "merge-groups")]
    public void SetOperationSavesItsCanonicalIdAndRejectsTheOldId(string id, string name, string oldId)
    {
        Assert.Equal(name, NodeRegistry.Get(id).Name);
        var project = Path.Combine(_folder.FullName, "sets.ndir");
        var graph = new GraphData([Operation(id, "3")], []);
        ProjectFile.Save(project, graph, new(), _folder.FullName);
        var saved = Assert.Single(ProjectFile.Load(project).Graph.Nodes);
        Assert.Equal(id, saved.Kind);
        Assert.Equal("3", saved.Parameters["operation"]);
        File.WriteAllText(project, File.ReadAllText(project).Replace($"\"{id}\"", $"\"{oldId}\"", StringComparison.Ordinal));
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
            Node("group", combineNames ? "cached" : "Other"), Node("group-set-operations"), Node("select-group", "CACHED"), Rename("wrong-{###}")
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
            Node("goto", "a"), Node("goto", "b"), Set("Extension", "String", "1"), Node("file-set-operations"),
            Node("goto", "c"), Set("Extension", "Number", "1.0"), Node("file-set-operations"),
            Node("goto", "d"), Set("Extension", "Boolean", "true"), Node("file-set-operations"),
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
            Node("goto", "a"), Node("group", "Draft"), Node("goto", "b"), Node("group", "other"), Node("group-set-operations"),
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
    public void GroupAppendKeepsFirstSpellingPortOrderAndDuplicateFiles()
    {
        var a = Write("a/a.txt", "a");
        var b = Write("b/b.txt", "b");
        var graph = new GraphData([
            Node("goto", "a"), Node("group", "BATCH"), Node("group-set-operations"), Node("goto", "b"), Node("group", "batch"),
            Node("group-set-operations"), Node("select-group", "Batch")
        ], [Files(0, 1), Groups(1, 2), new(1, 2, "groups", "groups-b"), Files(3, 4),
            new(4, 5, "groups", "groups-b"), Groups(2, 5), Groups(5, 6)]);
        var results = Preview(graph);
        AssertGroup(Assert.Single(results[5].Groups), "BATCH", a, a, b);
        Assert.Equal(new[] { a, a, b }, results[6].Files);
        Assert.All(Enumerable.Range(0, 3), row => Assert.DoesNotContain(results[6].AttributesAt(row), pair => pair.Key == "Duplicate"));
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
            Node("group-set-operations"), Node("select-group", "Sources"), Node("remove")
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReusedCopyDestinationOnlyProtectsItsCurrentSource(bool mergeGroups, bool preview)
    {
        var stale = Write("b/x.txt", "stale");
        var current = Write("a/x.txt", "current");
        var copy = Path.Combine(_folder.FullName, "c", "x.txt");
        var renamed = Path.Combine(_folder.FullName, "c", "old.txt");
        var nodes = new List<SavedNode> { Node("goto", "b"), Node("copy", "c"), Rename("old"), Node("goto", "a"), Node("copy", "c") };
        var links = new List<SavedLink> { Files(0, 1), Files(1, 2), Files(3, 4) };
        if (mergeGroups)
        {
            nodes.AddRange([Node("group", "Sources"), Node("group", "sources"), Node("group-set-operations"),
                GroupSubnet(), Node("select-group", "Sources")]);
            links.AddRange([new(4, 5, "copied-sources", "files"), new(1, 6, "copied-sources", "files"),
                Groups(5, 7), new(6, 7, "groups", "groups-b"), Groups(7, 8), Groups(8, 9)]);
        }
        else
        {
            nodes.Add(Operation("file-set-operations", "1"));
            links.AddRange([new(4, 5, "copied-sources", "files"), new(1, 5, "copied-sources", "files-b")]);
        }
        var remove = nodes.Count;
        nodes.AddRange([new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "1" }), Node("remove")]);
        links.AddRange([Files(remove - 1, remove), Files(remove, remove + 1)]);
        var graph = new GraphData(nodes.ToArray(), links.ToArray());

        var results = preview ? Preview(graph) : Run(graph);
        Assert.Equal(new[] { current, stale }, results[remove].Files);
        var result = results[remove + 1];
        Assert.Equal(copy, Assert.Single(result.Files));
        var rejected = Assert.Single(result.Effect!.Diagnostics);
        Assert.Equal(stale, rejected.Path);
        Assert.Contains("related copy is no longer available", rejected.Reason);
        Assert.Equal("stale", File.ReadAllText(stale));
        if (preview)
        {
            Assert.Equal(current, Assert.Single(result.PlannedRemovals));
            Assert.Equal(copy, Assert.Single(result.PlannedFiles!));
            Assert.Equal("current", File.ReadAllText(current));
            Assert.False(File.Exists(copy));
            Assert.False(File.Exists(renamed));
        }
        else
        {
            Assert.False(File.Exists(current));
            Assert.Equal("current", File.ReadAllText(copy));
            Assert.Equal("stale", File.ReadAllText(renamed));
        }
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
