using NodeDir.Core;

namespace NodeDir.Tests;

public class PlaceholderParityTests
{
    [Fact]
    public void BooleanSplitKeepsASameNameSampleSeparateFromTheRealWatchFile()
    {
        using var fixture = new Fixture();
        var real = fixture.File("input", "sample.txt");
        var folder = Path.GetDirectoryName(real)!;
        var graph = new GraphData([Node("watch-folder", "input"), Set("set-attribute", "Tag", "real"),
            Set("set-placeholder-attribute", "Tag", "sample"),
            new("read-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String" }),
            new("regex-match", 0, 0, new() { ["value"] = "", ["pattern"] = "^sample$" }),
            new("rename-attribute", 0, 0, new() { ["attribute"] = "Sample" }), Node("split", "unused"),
            Node("copy", "match"), Node("copy", "other")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "files", "files"),
                new(3, 4, "attribute", "value"), new(4, 5, "value", "input"), new(5, 6, "attribute", "condition"),
                new(0, 6, "files", "files"), new(6, 7, "matched", "files"), new(6, 8, "unmatched", "files")]);
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "sample.txt");
        Assert.Null(preview[6].Error);
        Assert.True(Assert.Single(preview[5].Series!.Rows, row => row.IsPlaceholder).Value is true);
        Assert.Equal("Sample", preview[5].Series!.Name);
        Assert.True(preview[7].IsPlaceholderAt(0));
        Assert.False(preview[8].IsPlaceholderAt(0));
        Assert.Single(preview[7].Files);
        var destination = Path.Combine(fixture.Root, "other", "sample.txt");
        Assert.Equal(destination, Assert.Single(preview[8].Files));
        Assert.False(File.Exists(destination));
        var run = new WorkflowEvaluation(fixture.Root, fixture.Root, execute: true, CancellationToken.None,
            watch: new WatchRun(0, new NodeResult([real]).WithFileRoot(folder), [folder])).Evaluate(graph);
        Assert.Empty(run[7].Files);
        Assert.Equal(destination, Assert.Single(run[8].Files));
        Assert.True(File.Exists(destination));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "match")));
    }

    [Fact]
    public void ARegexTimeoutOnAWatchSampleDoesNotBlockAConfirmedRealMatch()
    {
        using var fixture = new Fixture();
        var real = fixture.File("input", "sample.txt");
        var folder = Path.GetDirectoryName(real)!;
        var graph = new GraphData([Node("watch-folder", "input"), Set("set-attribute", "Text", "a"),
            Set("set-placeholder-attribute", "Text", new string('a', 50000) + "!"),
            new("read-attribute", 0, 0, new() { ["attribute"] = "Text", ["type"] = "String" }),
            new("regex-match", 0, 0, new() { ["value"] = "", ["pattern"] = @"\A(a+)+\z" }),
            Node("split", "unused"), Node("copy", "output")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "files", "files"),
                new(3, 4, "attribute", "value"), new(4, 5, "value", "condition"),
                new(0, 5, "files", "files"), new(5, 6, "matched", "files")]);
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "sample.txt");
        Assert.Null(preview[4].Error);
        Assert.Contains("took too long", preview[4].Warning);
        Assert.Null(Assert.Single(preview[4].Series!.Rows, row => row.IsPlaceholder).Value);
        var output = Path.Combine(fixture.Root, "output", "sample.txt");
        Assert.Equal(output, Assert.Single(preview[6].Files));
        Assert.False(preview[6].IsPlaceholderAt(0));
        Assert.False(File.Exists(output));
        var run = new WorkflowEvaluation(fixture.Root, fixture.Root, execute: true, CancellationToken.None,
            watch: new WatchRun(0, new NodeResult([real]).WithFileRoot(folder), [folder])).Evaluate(graph);
        Assert.Equal(output, Assert.Single(run[6].Files));
        Assert.True(File.Exists(output));
    }

    [Fact]
    public void OrdinarySplitDoesNotAllowAnUndeclaredPathPropertyToDriveRemove()
    {
        using var fixture = new Fixture();
        var real = fixture.File("input", "real.txt");
        var graph = new GraphData([Node("goto", "input"), Node("split", "System.FileExtension == .txt"), new("remove", 0, 0, new())],
            [new(0, 1, "files", "files"), new(1, 2, "matched", "files")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, fixture.Root, fixture.Root), WorkflowRunner.Run(graph, fixture.Root, fixture.Root) })
        {
            Assert.Contains("Unknown file attribute", result[1].Error);
            Assert.Empty(result[2].PlannedRemovals);
        }
        Assert.True(File.Exists(real));
    }

    [Theory]
    [InlineData("System.FileExtension", ".txt", "sample.txt", true)]
    [InlineData("System.FileExtension", ".png", "sample.txt", false)]
    [InlineData("Tag", "sample", "sample.txt", true)]
    public void SampleOnlySplitDoesNotRouteRealRowsToEitherPort(string attribute, string value, string sample, bool matched)
    {
        using var fixture = new Fixture();
        fixture.File("input", "real.txt");
        var graph = new GraphData([Node("watch-folder", "input"), Set("set-placeholder-attribute", "Tag", "sample"),
            Node("split", $"{attribute} == {value}"), Node("copy", "match"), Node("copy", "other")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "matched", "files"), new(2, 4, "unmatched", "files")]);
        var result = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: sample);
        Assert.Null(result[2].Error);
        Assert.Contains("Unknown file attribute", result[2].Warning);
        Assert.Empty(result[matched ? 4 : 3].Files);
        Assert.Equal(sample, Path.GetFileName(Assert.Single(result[matched ? 3 : 4].Files)));
        Assert.True(result[matched ? 3 : 4].IsPlaceholderAt(0));
    }

    [Fact]
    public void SampleOnlyGroupAttributeCannotRouteRealRowsThroughMissing()
    {
        using var fixture = new Fixture();
        var real = fixture.File("input", "real.txt");
        var watched = Path.GetDirectoryName(real)!;
        var graph = new GraphData([Node("watch-folder", "input"), Set("set-placeholder-attribute", "Tag", "sample"),
            new("group-by-attribute", 0, 0, new() { ["attribute"] = "Tag" }),
            Node("select-group", "Missing"), Node("copy", "missing"), Node("select-group", "Tag_0"), Node("copy", "sample")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "groups", "groups"),
                new(3, 4, "files", "files"), new(2, 5, "groups", "groups"), new(5, 6, "files", "files")]);
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "sample.txt");
        var run = new WorkflowEvaluation(fixture.Root, fixture.Root, execute: true, CancellationToken.None,
            watch: new WatchRun(0, new NodeResult([real]).WithFileRoot(watched), [watched])).Evaluate(graph);
        Assert.Contains("Unknown file attribute: Tag", run[2].Error);
        Assert.Empty(run[4].Files);
        Assert.Empty(preview[4].Files);
        Assert.Null(preview[2].Error);
        Assert.Contains("Unknown file attribute: Tag", preview[2].Warning);
        Assert.Equal("Tag_0", Assert.Single(preview[2].Groups).Name);
        Assert.Equal(Path.Combine(fixture.Root, "sample", "sample.txt"), Assert.Single(preview[6].Files));
        Assert.True(preview[6].IsPlaceholderAt(0));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "missing")));
    }

    [Theory]
    [InlineData("sample", false)]
    [InlineData("real", true)]
    public void GroupSelectionKeepsItsRealCopyWhenTheWatchPreviewIncludesSamples(string sampleTag, bool sharesGroup)
    {
        using var fixture = new Fixture();
        var real = fixture.File("input", "real.txt");
        var watched = Path.GetDirectoryName(real)!;
        var sample = Path.Combine(watched, "sample.txt");
        var copied = Path.Combine(fixture.Root, "output", "real.txt");
        var graph = new GraphData([Node("watch-folder", "input"), Set("set-attribute", "Tag", "real"),
            Set("set-placeholder-attribute", "Tag", sampleTag), new("group-by-attribute", 0, 0, new() { ["attribute"] = "Tag" }),
            Node("select-group", "Tag_0"), Node("copy", "output")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "files", "files"),
                new(3, 4, "groups", "groups"), new(4, 5, "files", "files")]);
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "sample.txt");
        Assert.False(File.Exists(copied));
        var run = new WorkflowEvaluation(fixture.Root, fixture.Root, execute: true, CancellationToken.None,
            watch: new WatchRun(0, new NodeResult([real]).WithFileRoot(watched), [watched])).Evaluate(graph);

        Assert.Equal("Tag_0", Assert.Single(run[3].Groups).Name);
        Assert.Equal(copied, Assert.Single(run[5].Files));
        Assert.Equal(File.ReadAllText(real), File.ReadAllText(copied));
        Assert.Equal(run[5].Files, preview[5].Files.Where((_, row) => !preview[5].IsPlaceholderAt(row)));
        var groups = preview[3].Groups;
        Assert.Equal(sharesGroup ? new[] { "Tag_0" } : new[] { "Tag_0", "Tag_1" }, groups.Select(group => group.Name));
        Assert.Equal(sharesGroup ? new[] { sample, real } : new[] { real }, groups[0].Selection.Files);
        if (!sharesGroup)
            Assert.Equal(sample, Assert.Single(groups[1].Selection.Files));
        Assert.True(groups[sharesGroup ? 0 : 1].Selection.IsPlaceholderAt(0));
    }

    [Fact]
    public void DeclaredRealAttributeWithMissingRowsUsesUnmatchedWhileSamplesCanUseTheirPath()
    {
        using var fixture = new Fixture();
        var match = fixture.File("tagged", "match.bin");
        var missing = fixture.File("input", "real.txt");
        var graph = new GraphData([Node("goto", "tagged"), Set("set-attribute", "System.FileExtension", ".txt"),
            Node("watch-folder", "input"), Append(), Node("split", "System.FileExtension == .txt")],
            [new(0, 1, "files", "files"), new(1, 3, "files", "files"), new(2, 3, "files", "files-b"), new(3, 4, "files", "files")]);
        var split = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "sample.txt")[4];
        Assert.Null(split.Error);
        Assert.Equal(new[] { match, Path.Combine(fixture.Root, "input", "sample.txt") }, split.Files);
        Assert.Equal(missing, Assert.Single(split.Ports["unmatched"].Files));
    }

    [Fact]
    public void InvalidSampleComparisonDoesNotCancelRealRouting()
    {
        using var fixture = new Fixture();
        var real = fixture.File("input", "real.txt");
        var graph = new GraphData([Node("watch-folder", "input"), Set("set-attribute", "Tag", "test"),
            Set("set-placeholder-attribute", "Tag", "3", "Number"), Node("split", "Tag == test")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "files", "files")]);
        var split = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "sample.txt")[3];
        Assert.Null(split.Error);
        Assert.Equal(real, Assert.Single(split.Files));
        Assert.Empty(split.Ports["unmatched"].Files);
        Assert.Contains("placeholder", split.Warning, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PlaceholderVisibilityDoesNotChangeRealRenameNumbering(bool visible)
    {
        using var fixture = new Fixture();
        fixture.File("input", "alpha.txt");
        fixture.File("input", "beta.txt");
        var graph = new GraphData([Node("watch-folder", "input"), Node("placeholder-visibility", visible ? "true" : "false"),
            Node("copy", "output"), Rename("number-{##}")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "files", "files")]);
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "first.txt, second.txt")[3];
        var runGraph = graph with { Nodes = [Node("goto", "input"), .. graph.Nodes.Skip(1)] };
        var run = WorkflowRunner.Run(runGraph, fixture.Root, fixture.Root)[3];
        Assert.Equal(new[] { "number-01.txt", "number-02.txt" }, run.Files.Select(Path.GetFileName));
        Assert.Equal(run.Files, preview.Files.Where((_, row) => !preview.IsPlaceholderAt(row)));
        Assert.Equal(run.Files, preview.Files.Where((_, row) => preview.IsPlaceholderAt(row)));
    }

    private static SavedNode Rename(string name) => new("rename", 0, 0, new() { ["value"] = "^.+$", ["replacement"] = name });

    [Fact]
    public void WatchPreviewDoesNotPlanRealWritesInsideAnyWatchedTree()
    {
        using var fixture = new Fixture();
        var real = fixture.File("input", "real.txt");
        fixture.File("other", "existing.log");
        var graph = new GraphData([Node("watch-folder", "input"), Node("watch-folder", "other"),
            Node("copy", "other/feedback"), Rename("renamed"), new("remove", 0, 0, new()), Node("create-folder", "other/folder"),
            Node("copy", "safe")],
            [new(0, 2, "files", "files"), new(0, 3, "files", "files"), new(0, 4, "files", "files"), new(0, 6, "files", "files")]);
        var result = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "sample.txt");
        Assert.Contains("watched folder", result[2].Error);
        Assert.DoesNotContain(Path.Combine(fixture.Root, "input", "renamed.txt"), result[3].InvalidatedPaths);
        Assert.Contains(result[3].Effect!.Diagnostics, notice => notice.Reason.Contains("watched folder"));
        Assert.DoesNotContain(real, result[4].PlannedRemovals);
        Assert.Contains(result[4].Effect!.Diagnostics, notice => notice.Reason.Contains("watched folder"));
        Assert.Contains("watched folder", result[5].Error);
        Assert.Contains(result[6].Files, path => Path.GetFileName(path) == "real.txt");
        Assert.True(File.Exists(real));

        string[] watched = [Path.GetDirectoryName(real)!, Path.Combine(fixture.Root, "other")];
        var live = new WorkflowEvaluation(fixture.Root, fixture.Root, execute: true, CancellationToken.None,
            watch: new WatchRun(0, new NodeResult([real]).WithFileRoot(watched[0]), watched)).Evaluate(graph);
        Assert.Contains("watched folder", live[2].Error);
        Assert.Empty(live[3].InvalidatedPaths);
        Assert.Empty(live[4].InvalidatedPaths);
        Assert.True(File.Exists(real));
        Assert.Equal("real.txt", System.IO.File.ReadAllText(Path.Combine(fixture.Root, "safe", "real.txt")));
    }

    [Fact]
    public void PlaceholderOnlyCopyIntoWatchedTreeRemainsAnExplicitSimulation()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "input"));
        var graph = new GraphData([Node("watch-folder", "input"), Node("copy", "input/simulation")],
            [new(0, 1, "files", "files")]);
        var result = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "sample.txt")[1];
        Assert.Null(result.Error);
        Assert.True(result.IsPlaceholderAt(0));
        Assert.True(result.IsFilePlannedAt(0));
        Assert.Equal(0, result.Effect!.Succeeded);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "input", "simulation")));
    }

    [Fact]
    public void RangeBeforeNumberedRenameKeepsTheSameRealRowsAsRun()
    {
        using var fixture = new Fixture();
        fixture.File("input", "alpha.txt");
        fixture.File("input", "beta.txt");
        var graph = new GraphData([Node("watch-folder", "input"), Node("copy", "output"),
            new("select-range", 0, 0, new() { ["value"] = "1", ["end"] = "1" }), Rename("number-{##}")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "files", "files")]);
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "first.txt, second.txt");
        var run = WorkflowRunner.Run(graph with { Nodes = [Node("goto", "input"), .. graph.Nodes.Skip(1)] }, fixture.Root, fixture.Root);
        Assert.Equal("beta.txt", Path.GetFileName(Assert.Single(preview[2].Files.Where((_, row) => !preview[2].IsPlaceholderAt(row)))));
        Assert.Equal(run[3].Files, preview[3].Files.Where((_, row) => !preview[3].IsPlaceholderAt(row)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SampleRemoveRequiresItsOwnSimulatedCopyToStillExist(bool renameCopy)
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "input"));
        var graph = new GraphData([Node("watch-folder", "input"), Node("copy", "backup"), renameCopy ? Rename("new-name") : Remove(), Remove()],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(1, 3, "copied-sources", "files")]);
        var result = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "sample.txt");
        if (renameCopy)
            Assert.True(result[2].IsFilePlannedAt(0));
        else
            Assert.True(result[2].IsPlaceholderRemovalAt(0));
        Assert.Equal(0, result[2].Effect!.Succeeded);
        Assert.Empty(result[3].PlannedRemovals);
        Assert.Contains(result[3].Effect!.Diagnostics, notice => notice.Reason.Contains("related copy is no longer available"));
    }

    [Fact]
    public void AProjectedSampleDoesNotLendARealCopyWitnessToAFreshRealRow()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "input"));
        var real = fixture.File("stage", "shared.txt");
        var graph = new GraphData([Node("watch-folder", "input"), Node("copy", "stage"), Node("goto", "stage"), Append(),
            Node("copy", "backup"), Set("set-placeholder-attribute", "Tag", "sample"), Node("split", "Tag == sample"),
            Append(), Rename("fresh")],
            [new(0, 1, "files", "files"), new(1, 3, "files", "files"), new(2, 3, "files", "files-b"), new(3, 4, "files", "files"),
                new(4, 5, "copied-sources", "files"), new(5, 6, "files", "files"), new(6, 7, "matched", "files"),
                new(2, 7, "files", "files-b"), new(7, 8, "files", "files")]);
        var renamed = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "shared.txt")[8];
        Assert.Equal(Path.Combine(fixture.Root, "stage", "fresh.txt"), Assert.Single(renamed.Files.Where((_, row) => !renamed.IsPlaceholderAt(row))));
        Assert.Contains(real, renamed.InvalidatedPaths);
    }

    private static SavedNode Remove() => new("remove", 0, 0, new());

    [Fact]
    public void TransformedSeriesReassignsSamePathSamplesToTheirOwnOccurrences()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "input"));
        var graph = new GraphData([Node("watch-folder", "input"), Set("set-placeholder-attribute", "Tag", "left"),
            Set("set-placeholder-attribute", "Tag", "right"), Append(),
            new("read-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String" }),
            new("format-string", 0, 0, new() { ["operation"] = "1", ["value"] = "unused" }), Set("set-placeholder-attribute", "Converted", "")],
            [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(1, 3, "files", "files"), new(2, 3, "files", "files-b"),
                new(3, 4, "files", "files"), new(3, 6, "files", "files"), new(4, 5, "attribute", "value"), new(5, 6, "value", "value")]);
        var result = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "shared.txt")[6];
        Assert.Null(result.Error);
        Assert.Equal(2, result.Files.Count);
        Assert.Equal("LEFT", result.AttributesAt(0).Single(pair => pair.Key == "Converted").Value);
        Assert.Equal("RIGHT", result.AttributesAt(1).Single(pair => pair.Key == "Converted").Value);
    }

    [Fact]
    public void ARepeatedSampleDoesNotDeclareTheGeneratedDuplicateAttributeForRealRows()
    {
        using var fixture = new Fixture();
        fixture.File("input", "real.txt");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "empty"));
        var duplicateSample = new GraphData([Node("watch-folder", "empty"), Append(), Node("goto", "input"), Append(),
            Node("split", "Duplicate == false")], [new(0, 1, "files", "files"), new(0, 1, "files", "files-b"),
                new(1, 3, "files", "files"), new(2, 3, "files", "files-b"), new(3, 4, "files", "files")]);
        var result = WorkflowRunner.Preview(duplicateSample, fixture.Root, fixture.Root, watchPlaceholders: "sample.txt")[4];
        Assert.Null(result.Error);
        Assert.True(result.IsPlaceholderAt(0));
        Assert.Single(result.Files);
        Assert.Contains("Unknown file attribute", result.Warning);
    }

    [Fact]
    public void SampleOnlySortAttributeDoesNotReverseTheRealNumberedRenameOrder()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new Fixture();
        fixture.File("input", "alpha.txt");
        fixture.File("input", "beta.txt");
        var graph = new GraphData([Node("watch-folder", "input"), Set("set-placeholder-attribute", "System.FileName", "tag"),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "true" }), Node("copy", "output"), Rename("number-{##}")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "files", "files"), new(3, 4, "files", "files")]);
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "sample.txt");
        var run = WorkflowRunner.Run(graph with { Nodes = [Node("goto", "input"), .. graph.Nodes.Skip(1)] }, fixture.Root, fixture.Root);
        Assert.Equal(new[] { "beta.txt", "alpha.txt" }, run[2].Files.Select(Path.GetFileName));
        Assert.Equal(run[2].Files, preview[2].Files.Where((_, row) => !preview[2].IsPlaceholderAt(row)));
        Assert.Equal("beta.txt", System.IO.File.ReadAllText(run[4].Files[0]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SortedFilenameZipKeepsRealCopySelectionIndependentOfSamples(bool samplesOnRight)
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new Fixture();
        var alpha = fixture.File("input", "alpha.txt");
        fixture.File("input", "beta.txt");
        SavedNode Sort(bool descending) => new("sort", 0, 0, new() { ["value"] = "Name", ["descending"] = descending ? "true" : "false" });
        SavedNode ReadName() => new("read-property", 0, 0, new() { ["value"] = "Name", ["attribute"] = "Filename", ["type"] = "String" });
        var graph = new GraphData([Node("watch-folder", "input"), Node("goto", "input"), Sort(false), Sort(true), ReadName(), ReadName(),
            new("concat", 0, 0, new() { ["value"] = "", ["right"] = "" }),
            Set("set-attribute", "Tag", ""), Node("split", "Tag == alpha.txtbeta.txt"), Node("copy", "output")],
            [new(0, 2, "files", "files"), new(samplesOnRight ? 0 : 1, 3, "files", "files"),
                new(2, 4, "files", "files"), new(3, 5, "files", "files"), new(4, 6, "attribute", "value"),
                new(5, 6, "attribute", "right"), new(2, 7, "files", "files"), new(6, 7, "value", "value"),
                new(7, 8, "files", "files"), new(8, 9, "matched", "files")]);
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "middle.txt, zz-sample.txt");
        var output = Path.Combine(fixture.Root, "output", "alpha.txt");
        Assert.False(File.Exists(output));
        var run = WorkflowRunner.Run(graph with { Nodes = [Node("goto", "input"), .. graph.Nodes.Skip(1)] }, fixture.Root, fixture.Root);
        Assert.Equal(output, Assert.Single(run[9].Files));
        Assert.Equal(output, Assert.Single(preview[9].Files));
        Assert.False(preview[9].IsPlaceholderAt(0));
        Assert.Equal(File.ReadAllText(alpha), File.ReadAllText(output));

        var zipped = preview[6].Series!;
        var left = preview[4].Ports["attribute"].Series!;
        Assert.Equal(left.SourceEpoch, zipped.SourceEpoch);
        Assert.Equal(left.Rows.Select(row => (row.SourcePath, row.PlaceholderOccurrence)),
            zipped.Rows.Select(row => (row.SourcePath, row.PlaceholderOccurrence)));
        Assert.Equal(new IComparable?[] { "alpha.txtbeta.txt", "beta.txtalpha.txt", samplesOnRight ? "middle.txtzz-sample.txt" : null,
            samplesOnRight ? "zz-sample.txtmiddle.txt" : null }, zipped.Rows.Select(row => row.Value));
    }

    [Fact]
    public void ZipRejectsUnequalRealCountsEvenWhenTotalCountsMatch()
    {
        using var fixture = new Fixture();
        var context = new NodeContext(fixture.Root, fixture.Root, new Dictionary<string, string>(), null, null, CancellationToken.None)
        {
            SeriesInputs = new Dictionary<string, ValueSeries>
            {
                [ValueOperation.Left] = new("Left", [new("alpha.txt", "alpha"), new("beta.txt", "beta")]),
                [ValueOperation.Right] = new("Right", [new("alpha.txt", "alpha"), new("sample.txt", "sample") { IsPlaceholder = true }])
            }
        };
        var result = ValueOperation.Apply(context, [ValueOperation.Left, ValueOperation.Right], values => $"{values[0]}{values[1]}");
        Assert.Equal("Per-file inputs must have the same number of rows.", result.Error);
        Assert.Null(result.Series);
    }

    private static SavedNode Node(string kind, string value) => new(kind, 0, 0, new() { ["value"] = value });
    private static SavedNode Set(string kind, string name, string value, string type = "String") =>
        new(kind, 0, 0, new() { ["attribute"] = name, ["type"] = type, ["value"] = value });
    private static SavedNode Append() => new("file-set-operations", 0, 0, new() { ["operation"] = "0" });

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("nodedir-parity-").FullName;
        public string File(string directory, string name)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, directory)).FullName, name);
            System.IO.File.WriteAllText(path, name);
            return path;
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
