using NodeDir.Core;

namespace NodeDir.Tests;

public class FileWorkflowTests
{
    [Theory]
    [InlineData(".txt", true)]
    [InlineData(".jpg", false)]
    public void BranchRoutesCountComparisonAndDoesNotEvaluateTheOtherArm(string extension, bool hasFiles)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var source = folder.CreateSubdirectory("source");
            var file = Path.Combine(source.FullName, "notes.txt");
            File.WriteAllText(file, "notes");
            var graph = new GraphData([
                new("read-property", 0, 0, new() { ["value"] = "not-a-property", ["attribute"] = "Name", ["type"] = "String" }),
                new("copy", 0, 0, new() { ["value"] = "dest" }),
                new("remove", 0, 0, new()),
                new("run-queue", 0, 0, new() { ["value"] = "-5" }),
                new("branch", 0, 0, new() { ["condition"] = "false" }),
                new("count-files", 0, 0, new()),
                new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA > 0" }),
                new("goto", 0, 0, new() { ["value"] = "source" }),
                new("scan", 0, 0, new() { ["value"] = extension }),
                new("file-set-operations", 0, 0, new() { ["operation"] = "2" }),
                new("count-files", 0, 0, new()),
                new("goto", 0, 0, new() { ["value"] = "missing" }),
                new("run-queue", 0, 0, new() { ["value"] = "-10" })
            ], [new(11, 12, "files", "files"), new(12, 0, "files", "files"), new(0, 1, "attribute", "value"), new(3, 2, "files", "files"),
                new(4, 3, "false", "files"), new(4, 9, "true", "files"), new(4, 9, "false", "files-b"),
                new(7, 8, "files", "files"), new(8, 5, "files", "files"), new(5, 6, "value", "value"),
                new(6, 4, "value", "condition"), new(7, 4, "files", "files"), new(9, 10, "files", "files"),
                new(4, 1, "true", "files")]);

            var preview = WorkflowRunner.Preview(graph, source.FullName, folder.FullName);
            Assert.True(File.Exists(file));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "dest")));
            Assert.Equal(hasFiles ? "1" : "0", preview[10].Scalar); // The queued Remove already vacated the file on False.
            Assert.Equal(hasFiles, preview[2].IsInactive);
            Assert.Equal(hasFiles, preview[3].IsInactive);
            Assert.Equal(!hasFiles, preview[1].IsInactive);
            if (!hasFiles)
            {
                Assert.False(preview.ContainsKey(0));
                Assert.False(preview.ContainsKey(11));
                Assert.False(preview.ContainsKey(12));
                Assert.Null(preview[1].Error);
            }
            else
                Assert.NotNull(preview[1].Error);
            // Only run when Remove is inactive; the invalid Copy cannot touch disk either.
            if (hasFiles)
            {
                var run = WorkflowRunner.Run(graph, source.FullName, folder.FullName);
                Assert.Null(run[2].Effect);
                Assert.True(File.Exists(file));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnInactiveInputDoesNotDemandAnotherArmsEffectfulCondition(bool dynamicCondition)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(folder.CreateSubdirectory("source").FullName, "a.txt"), "content");
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = "source" }),
                new("copy", 0, 0, new() { ["value"] = "never" }), new("count-files", 0, 0, new()),
                new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA > 0" }),
                new("branch", 0, 0, new() { ["condition"] = "false" }), new("count-files", 0, 0, new()),
                new("branch", 0, 0, new() { ["condition"] = "false" }), new("count-files", 0, 0, new()),
                new("add", 0, 0, new() { ["value"] = "0", ["right"] = "0" }),
                new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "1", ["condition"] = "InputA > InputB" })
            ], [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "value", "value"),
                new(0, 4, "files", "files"), new(3, 4, "value", "condition"), new(4, 5, "true", "files"),
                new(0, 6, "files", "files"), new(6, 7, "true", "files"), new(5, 8, "value", "value"), new(7, 8, "value", "right"),
                .. (dynamicCondition ? new SavedLink[] { new(9, 6, "value", "condition") } : [])]);
            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.True(preview[8].IsInactive);
            Assert.False(preview.ContainsKey(1));
            var run = WorkflowRunner.Run(graph, folder.FullName, folder.FullName);
            Assert.True(run[8].IsInactive);
            Assert.False(run.ContainsKey(1));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "never")));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnusedSetOperationDoesNotHideAPureInactiveGate(bool execute)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var victim = Fixture("victim");
            Fixture("payload");
            var ignored = Fixture("ignored");
            var graph = new GraphData([
                Node("goto", "victim"), Node("remove"), Node("count-files"), Compare("InputA == 0"),
                Node("goto", "payload"), Branch("false"), Node("count-files"),
                Branch("true"), new("file-set-operations", 0, 0, new() { ["operation"] = "2" }),
                Node("goto", "ignored"), Node("remove"), Node("count-files"),
                Node("count-files"), Compare("InputA > 1"), Branch("false"), Node("count-files"),
                new("add", 0, 0, new() { ["value"] = "0", ["right"] = "0" })
            ], [Files(0, 1), new(1, 2, "related", "files"), new(2, 3, "value", "value"),
                Files(4, 5), new(3, 5, "value", "condition"), new(5, 6, "true", "files"),
                Files(4, 7), new(7, 8, "true", "files"), new(7, 8, "false", "files-b"),
                Files(9, 10), new(10, 11, "related", "files"), new(11, 8, "value", "operation"),
                Files(8, 12), new(12, 13, "value", "value"), Files(4, 14), new(13, 14, "value", "condition"),
                new(14, 15, "true", "files"), new(6, 16, "value", "value"), new(15, 16, "value", "right")]);

            var results = execute ? WorkflowRunner.Run(graph, folder.FullName, folder.FullName)
                : WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.True(results[16].IsInactive);
            Assert.Equal("false", results[13].Scalar);
            Assert.Empty(results.Values.SelectMany(result => result.PlannedRemovals));
            Assert.True(File.Exists(victim));
            Assert.True(File.Exists(ignored));
            Assert.False(results.ContainsKey(1));
            Assert.False(results.ContainsKey(10));

            string Fixture(string name)
            {
                var file = Path.Combine(folder.CreateSubdirectory(name).FullName, "same.txt");
                File.WriteAllText(file, name);
                return file;
            }
        }
        finally { folder.Delete(recursive: true); }

        static SavedNode Node(string kind, string? value = null) => new(kind, 0, 0,
            value is null ? new() : new() { ["value"] = value });
        static SavedNode Branch(string condition) => new("branch", 0, 0, new() { ["condition"] = condition });
        static SavedNode Compare(string condition) => new("compare", 0, 0,
            new() { ["value"] = "0", ["right"] = "0", ["condition"] = condition });
        static SavedLink Files(int from, int to) => new(from, to, "files", "files");
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public void CompareIgnoresAnUnusedWireFromAnInactiveOrFailedArm(string condition)
    {
        var graph = new GraphData([
            new("scan", 0, 0, new() { ["value"] = ".txt" }),
            new("branch", 0, 0, new() { ["condition"] = condition }),
            new("read-property", 0, 0, new() { ["value"] = "not-a-property", ["attribute"] = "Bytes", ["type"] = "Number" }),
            new("compare", 0, 0, new() { ["value"] = "2", ["right"] = "0", ["condition"] = "InputA != 1" })
        ], [new(0, 1, "files", "files"), new(1, 2, "true", "files"), new(2, 3, "attribute", "right")]);
        var folder = Path.GetTempPath();
        var preview = WorkflowRunner.Preview(graph, folder, folder);
        Assert.Equal("true", preview[3].Scalar);
        Assert.False(preview.ContainsKey(2));

        graph.Nodes[3].Parameters["condition"] = "InputA != InputB";
        preview = WorkflowRunner.Preview(graph, folder, folder);
        Assert.Equal(condition == "false", preview[3].IsInactive);
        if (condition == "true")
            Assert.Contains("Fix the upstream node", preview[3].Error);
    }

    [Fact]
    public void BranchDoesNotConfuseAnActiveEmptySelectionWithAnInactiveOutput()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = folder.FullName }),
                new("branch", 0, 0, new() { ["condition"] = "false" }),
                new("count-files", 0, 0, new()), new("count-files", 0, 0, new())
            ], [new(0, 1, "files", "files"), new(1, 2, "true", "files"), new(1, 3, "false", "files")]);
            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.True(preview[2].IsInactive);
            Assert.Null(preview[2].Scalar);
            Assert.False(preview[3].IsInactive);
            Assert.Equal("0", preview[3].Scalar);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void BranchReportsAConditionSeriesErrorWithoutReadingItsPayload()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "a.txt"), "content");
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = "missing" }),
                new("read-property", 0, 0, new() { ["value"] = "System.Size", ["attribute"] = "Bytes" }),
                new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0" }),
                new("branch", 0, 0, new() { ["condition"] = "false" }),
                new("count-files", 0, 0, new()), new("count-files", 0, 0, new()),
                new("goto", 0, 0, new() { ["value"] = folder.FullName })
            ], [new(6, 1, "files", "files"), new(0, 3, "files", "files"), new(1, 2, "attribute", "value"), new(2, 3, "value", "condition"),
                new(3, 4, "true", "files"), new(3, 5, "false", "files")]);
            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.False(preview.ContainsKey(0));
            Assert.Contains("requires a scalar", preview[3].Error);
            Assert.All(new[] { preview[4], preview[5] }, output =>
            {
                Assert.False(output.IsInactive);
                Assert.Contains("requires a scalar", output.Error);
            });
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void CountFilesCountsRowsAndRequiresAnExplicitSelection()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "notes.txt"), "notes");
            var graph = new GraphData([
                new("scan", 0, 0, new() { ["value"] = ".txt" }),
                new("file-set-operations", 0, 0, new() { ["operation"] = "0" }),
                new("count-files", 0, 0, new()),
                new("scan", 0, 0, new() { ["value"] = ".png" }),
                new("count-files", 0, 0, new()),
                new("count-files", 0, 0, new())
            ], [new(0, 1, "files", "files"), new(0, 1, "files", "files-b"),
                new(1, 2, "files", "files"), new(3, 4, "files", "files")]);
            var outputs = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.Equal(PortType.Number, GraphPorts.Outputs(graph.Nodes[2])[0].Type);
            Assert.Equal("2", outputs[2].Scalar);
            Assert.Equal("0", outputs[4].Scalar);
            Assert.Contains("Connect", outputs[5].Error);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void EmptySelectionDoesNotReloadTheDefaultFolder()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName, "notes.txt");
            File.WriteAllText(file, "notes");
            var workflow = new FileWorkflow(folder.FullName);
            Assert.Equal(new[] { file }, workflow.Files);

            workflow.Scan(".png");
            workflow.SelectRange(0, 10);
            Assert.Empty(workflow.Files);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void SortReturnsMissingAndEmptyFilesWithoutFormattingThem()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var notes = Path.Combine(folder.FullName, "notes.txt");
            var empty = Path.Combine(folder.FullName, "empty.png");
            File.WriteAllText(notes, "notes");
            File.WriteAllBytes(empty, []);
            var workflow = new FileWorkflow(folder.FullName);

            var result = workflow.Sort("System.Image.HorizontalSize", descending: true);

            Assert.Equal(new[] { notes }, result.MissingPaths);
            Assert.Equal(new[] { empty }, result.EmptyPaths);
            Assert.Equal(new[] { empty, notes }, workflow.Files);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void ListFolder_ReadsOnlyTopLevelFilesInStableOrder()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-test-");
        try
        {
            var photo = Path.Combine(folder.FullName, "image.JPG");
            var notes = Path.Combine(folder.FullName, "notes.txt");
            File.WriteAllText(notes, "notes");
            File.WriteAllText(photo, "sample");
            var child = folder.CreateSubdirectory("nested.jpg");
            File.WriteAllText(Path.Combine(child.FullName, "another.jpg"), "sample");

            Assert.Equal(new[] { photo, notes }, FileNodes.ListFolder(folder.FullName));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void FilterExtension_MatchesWithoutCaseSensitivity()
    {
        string[] input = ["image.JPG", "image.png", "notes.txt", "backup.jpg.zip"];

        Assert.Equal(new[] { "image.JPG" }, FileNodes.FilterExtension(input, ".jpg"));
    }

    [Theory]
    [InlineData(0, 2, new[] { 40, 10, 30 })]
    [InlineData(1, 2, new[] { 10, 30 })]
    [InlineData(2, 2, new[] { 30 })]
    public void SelectRange_IncludesBothEndpointsAndKeepsInputOrder(int start, int end, int[] expected)
    {
        int[] input = [40, 10, 30, 20];

        Assert.Equal(expected, ListNodes.SelectRange(input, start, end));
    }

    [Theory]
    [InlineData(1, 6, new[] { 10, 30 })]
    [InlineData(1, int.MaxValue, new[] { 10, 30 })]
    [InlineData(3, 6, new int[0])]
    public void SelectRange_SelectsOnlyIndicesThatExist(int start, int end, int[] expected)
    {
        int[] input = [40, 10, 30];

        Assert.Equal(expected, ListNodes.SelectRange(input, start, end));
    }

    [Fact]
    public void SelectRange_ReturnsEmptyForEmptyInput()
        => Assert.Empty(ListNodes.SelectRange(Array.Empty<int>(), 0, 2));

    [Theory]
    [InlineData(-1, 0, "start")]
    [InlineData(0, -1, "end")]
    [InlineData(2, 1, "end")]
    public void SelectRange_RejectsInvalidBounds(int start, int end, string parameter)
    {
        int[] input = [40, 10, 30];

        Assert.Throws<ArgumentOutOfRangeException>(parameter, () => ListNodes.SelectRange(input, start, end));
    }

    [Fact]
    public void SelectRangeRejectsAFractionalNumberWireWithoutTruncating()
    {
        var folder = Path.GetTempPath();
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = "1.5" }, PortType.Number),
            new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "2" })
        ], [new(0, 1, "value", "value")]);
        Assert.Contains("zero-based indices", WorkflowRunner.Preview(graph, folder, folder)[1].Error);
    }
}
