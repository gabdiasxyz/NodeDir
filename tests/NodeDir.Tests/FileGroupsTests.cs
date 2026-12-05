using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class FileGroupsTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("nodedir-groups-");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FindDuplicatesPreservesInputOrderAndCanBeSubtracted(bool includeOriginal)
    {
        var a = Write("input/a.txt", "abc");
        var b = Write("input/b.bin", "other");
        var c = Write("input/c.txt", "other");
        var d = Write("input/d.bin", "abc");
        var e = Write("input/e.txt", "abc");
        var unique = Write("input/unique.txt", "unique");
        var solo = Write("single/solo.txt", "solo");
        var template = SubnetTemplate.FindDuplicates();
        Assert.Equal("false", template.Parameters["include-original"]);
        if (includeOriginal)
            template.Parameters["include-original"] = "true";
        var graph = new GraphData([Node("goto", "input"), Set("Tag", "String", "preserved"), Node("file-set-operations"), template,
            Node("file-set-operations") with { Parameters = new() { ["operation"] = "3" } }],
            [Files(0, 1), Files(1, 2), new(1, 2, "files", "files-b"), Files(2, 3), Files(2, 4), new(3, 4, "duplicates", "files-b")]);
        var path = Path.Combine(_folder.FullName, "find-duplicates.ndir");
        ProjectFile.Save(path, graph, new(), _folder.FullName);
        var saved = ProjectFile.Load(path).Graph;

        foreach (var results in new[] { Preview(saved), Run(saved) })
        {
            var output = results[3].Ports["duplicates"];
            Assert.Null(output.Error);
            Assert.False(output.IsInactive);
            Assert.Empty(output.Groups);
            Assert.Equal(includeOriginal ? [a, b, c, d, e] : new[] { c, d, e }, output.Files);
            Assert.Equal(includeOriginal ? [unique] : new[] { a, b, unique }, results[4].Files);
            for (var row = 0; row < output.Files.Count; row++)
            {
                Assert.IsType<string>(output.AttributeAt("Hash", row));
                Assert.Equal("preserved", output.AttributeAt("Tag", row));
            }
            Assert.Empty(results.Values.SelectMany(result => result.PlannedRemovals));
        }

        foreach (var folder in new[] { "single", "empty" })
        {
            _folder.CreateSubdirectory(folder);
            var noMatches = new GraphData([Node("goto", folder), Node("file-set-operations"), template],
                [Files(0, 1), new(0, 1, "files", "files-b"), Files(1, 2)]);
            foreach (var results in new[] { Preview(noMatches), Run(noMatches) })
            {
                var output = results[2].Ports["duplicates"];
                Assert.Null(output.Error);
                Assert.False(output.IsInactive);
                Assert.Empty(output.Files);
            }
        }
        Assert.Equal(["abc", "other", "other", "abc", "abc", "unique", "solo"], new[] { a, b, c, d, e, unique, solo }.Select(File.ReadAllText));
    }

    [Fact]
    public void FindDuplicatesDefersPreviewForAValidWindowsTildeName()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Write("source/a.txt", "duplicate");
        var tilde = Write("source/literal~name.txt", "duplicate");
        var graph = new GraphData([Node("goto", "source"), Node("hash-files"), SubnetTemplate.FindDuplicates()],
            [Files(0, 1), Files(0, 2)]);

        var preview = Preview(graph);
        Assert.True(preview[1].PreviewDeferred);
        Assert.True(preview[2].Ports["duplicates"].PreviewDeferred);
        Assert.Contains("Use Run", preview[1].Error);
        Assert.Equal([tilde], Run(graph)[2].Ports["duplicates"].Files);
    }

    [Fact]
    public void FindDuplicatesDoesNotSuggestAFileSymlinkAsADuplicate()
    {
        var original = Write("source/a.txt", "duplicate");
        var target = Write("other/target.txt", "duplicate");
        var link = Path.Combine(_folder.FullName, "source", "link.txt");
        try { File.CreateSymbolicLink(link, target); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return; }
        catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xffff) == 1314) { return; }

        var graph = new GraphData([Node("goto", "source"), Node("hash-files"), SubnetTemplate.FindDuplicates()],
            [Files(0, 1), Files(0, 2)]);
        var run = Run(graph);
        Assert.Empty(run[2].Ports["duplicates"].Files);
        Assert.Equal([original], run[1].Files);
        var rejection = Assert.Single(run[1].Effect!.Diagnostics);
        Assert.Equal(link, rejection.Path);
        Assert.False(rejection.Skipped);
        Assert.Contains("link", rejection.Reason);

        var preview = Preview(graph);
        Assert.True(preview[1].PreviewDeferred);
        Assert.True(preview[2].Ports["duplicates"].PreviewDeferred);
        Assert.Empty(preview[2].Ports["duplicates"].Files);
    }

    [Fact]
    public void FindDuplicatesObservingCopyDoesNotReorderAnEarlierBackupAfterRemove()
    {
        var a = Write("source/a.txt", "duplicate");
        var b = Write("source/b.txt", "duplicate");
        var graph = new GraphData([Node("goto", "source"), Node("copy", "backup"), Node("remove"), SubnetTemplate.FindDuplicates()],
            [Files(0, 1), Files(0, 2), Files(1, 3)]);

        var preview = Preview(graph);
        Assert.Equal(2, preview[1].Effect?.Succeeded);
        Assert.Equal([a, b], preview[2].PlannedRemovals);
        Assert.True(preview[3].Ports["duplicates"].PreviewDeferred);
        Assert.False(Directory.Exists(Path.Combine(_folder.FullName, "backup")));
        Assert.True(File.Exists(a));
        Assert.True(File.Exists(b));

        var run = Run(graph);
        Assert.Equal(2, run[1].Effect?.Succeeded);
        Assert.Equal(2, run[2].Effect?.Succeeded);
        Assert.False(File.Exists(a));
        Assert.False(File.Exists(b));
        var backupA = Path.Combine(_folder.FullName, "backup", "a.txt");
        var backupB = Path.Combine(_folder.FullName, "backup", "b.txt");
        Assert.Equal("duplicate", File.ReadAllText(backupA));
        Assert.Equal("duplicate", File.ReadAllText(backupB));
        Assert.Equal([backupB], run[3].Ports["duplicates"].Files);
    }

    [Fact]
    public void FlattenGroupsDefersCachedMembersAfterAnUnknownRemoval()
    {
        var original = Write("source/a.txt", "keep");
        var copy = Path.Combine(_folder.FullName, "copy", "a.txt");
        var graph = new GraphData([Node("goto", "source"), Node("copy", "copy"), Node("group", "Copied"),
            Node("hash-files"), Node("remove"), Node("flatten-groups"), Node("count-files")],
            [Files(0, 1), Files(1, 2), Files(1, 3), Files(3, 4), Groups(2, 5), Files(5, 6)]);

        var preview = Preview(graph);
        Assert.Equal([copy], Assert.Single(preview[2].Groups).Selection.Files);
        Assert.True(preview[4].PreviewDeferred);
        Assert.True(preview[5].PreviewDeferred);
        Assert.Empty(preview[5].Files);
        Assert.True(preview[6].PreviewDeferred);
        Assert.False(File.Exists(copy));

        var run = Run(graph);
        Assert.Equal(1, run[4].Effect?.Succeeded);
        Assert.False(run[5].PreviewDeferred);
        Assert.Empty(run[5].Files);
        Assert.Contains("changed", run[5].Warning);
        Assert.False(File.Exists(copy));
        Assert.Equal("keep", File.ReadAllText(original));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GroupConsumersDeferCachedMembersAfterAnUnknownRename(bool append)
    {
        var original = Write("source/a.txt", "keep");
        var copy = Path.Combine(_folder.FullName, "copy", "a.txt");
        var graph = new GraphData([Node("goto", "source"), Node("copy", "copy"), Node("group", "Copied"),
            Node("flatten-groups"), new("read-property", 0, 0, new() { ["value"] = "System.Size", ["attribute"] = "Size", ["type"] = "Number" }),
            new("rename", 0, 0, new() { ["value"] = "^a$", ["replacement"] = "renamed" }),
            append ? Operation("group-set-operations", "0") : Node("select-group", "Copied")],
            [Files(0, 1), Files(1, 2), Groups(2, 3), Files(3, 4), Files(4, 5), Groups(2, 6),
                .. append ? new[] { new SavedLink(2, 6, "groups", "groups-b") } : []]);
        var preview = Preview(graph);
        Assert.Equal([copy], Assert.Single(preview[2].Groups).Selection.Files);
        Assert.True(preview[5].PreviewDeferred);
        Assert.True(preview[6].PreviewDeferred);
        Assert.Empty(preview[6].Files);
        Assert.Empty(preview[6].Groups);
        Assert.False(File.Exists(copy));
        Assert.Equal("keep", File.ReadAllText(original));
        var result = Run(graph)[6];
        Assert.Empty(append ? Assert.Single(result.Groups).Selection.Files : result.Files);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(_folder.FullName, "copy", "renamed.txt")));
    }

    [Fact]
    public void OnFailureDoesNotUnwrapCachedOriginalsAfterAnUnknownMutation()
    {
        var original = Write("source/a.txt", "keep");
        var id = Guid.NewGuid();
        var graph = new GraphData([Node("goto", "source"), Node("for-each-in") with { LoopId = id },
            Node("for-each-metadata") with { LoopId = id }, new("split", 0, 0, new() { ["value"] = "Missing == yes" }),
            Node("for-each-out") with { LoopId = id }, Node("on-failure"), Node("copy", "copy"),
            new("read-property", 0, 0, new() { ["value"] = "System.Size", ["attribute"] = "Size", ["type"] = "Number" }),
            new("rename", 0, 0, new() { ["value"] = "^a$", ["replacement"] = "renamed" }), Node("on-failure")],
            [new(0, 1, "files", "items"), new(1, 3, "item", "files"), new(3, 4, "matched", "result"), new(4, 5, "failures", "failures"),
                Files(0, 6), Files(6, 7), Files(7, 8), new(4, 9, "failures", "failures")]);
        var preview = Preview(graph);
        Assert.Equal([original], preview[5].Files);
        Assert.True(preview[8].PreviewDeferred);
        Assert.True(preview[9].PreviewDeferred);
        Assert.Empty(preview[9].Files);
        Assert.Equal("1", preview[9].Ports["count"].Scalar);
        Assert.Contains("Unknown file attribute", Assert.Single(preview[9].Ports["details"].IterationFailures).Reason);
        Assert.Equal("keep", File.ReadAllText(original));
        Assert.Equal([original], Run(graph)[9].Files);
    }

    [Fact]
    public void FlattenGroupsPreservesGroupAndRowOrderWithoutRefreshingStaleMembers()
    {
        var a = Write("source/a.txt", "a");
        var b = Write("source/b.txt", "b");
        var stamp = new NodeResult([a, b]) { RowAttributes = new() { ["Tag"] = new() { [0] = "old", [1] = "first" } } };
        var fresh = new NodeResult([b, a]) { RowAttributes = new() { ["Tag"] = new() { [0] = "second" } } };
        var input = new NodeResult([]) { Groups = [new("Old", stamp) { Epoch = 1 }, new("New", fresh) { Epoch = 2 }] };
        var result = NodeRegistry.Get("flatten-groups").Evaluate(new(_folder.FullName, _folder.FullName, new Dictionary<string, string>(), input, null, default)
        {
            CurrentEpoch = 2, IsCurrentAtEpoch = (file, epoch) => file != a || epoch == 2
        });
        Assert.Equal([b, b, a], result.Files);
        Assert.Contains("changed", result.Warning);
        Assert.Equal("first", result.AttributeAt("Tag", 0));
        Assert.Equal("second", result.AttributeAt("Tag", 1));
        Assert.Null(result.AttributeAt("Tag", 2));
    }

    [Fact]
    public void OnFailureRecoversTheWholeOriginalGroupWithItsRowsAndReason()
    {
        var first = Write("source/a.txt", "a");
        var second = Write("source/b.txt", "b");
        Write("occupied/a.txt", "occupied");
        var id = Guid.NewGuid();
        var graph = new GraphData([Node("goto", "source"), Set("Tag", "String", "keep"), Node("group", "Original"),
            Node("for-each-in") with { LoopId = id, Parameters = new() { ["type"] = "File Groups" } },
            Node("for-each-metadata") with { LoopId = id }, Node("copy", "occupied"),
            Node("for-each-out") with { LoopId = id, Parameters = new() { ["type"] = "File Groups" } }, Node("on-failure"),
            Node("select-group", "Original"), Node("copy", "recovery")],
            [Files(0, 1), Files(1, 2), new(2, 3, "groups", "items"), new(3, 5, "files", "files"),
                new(3, 6, "item", "result"), new(6, 7, "failures", "failures"), Groups(7, 8), Files(8, 9)]);
        var preview = Preview(graph);
        Assert.False(Directory.Exists(Path.Combine(_folder.FullName, "recovery")));
        foreach (var result in new[] { preview, Run(graph) })
        {
            var failure = Assert.Single(result[6].Ports["failures"].IterationFailures);
            Assert.Empty(result[6].Groups);
            Assert.True(result[7].IsInactive);
            var group = Assert.Single(result[7].Ports["groups"].Groups);
            Assert.Same(Assert.Single(failure.OriginalItem.Groups), group);
            AssertGroup(group, "Original", first, second);
            Assert.Equal("keep", group.Selection.AttributesAt(1).Single().Value);
            Assert.Same(failure, Assert.Single(result[7].Ports["details"].IterationFailures));
            Assert.Contains("already", failure.Reason);
            Assert.Equal(2, result[9].Effect?.Succeeded);
        }
        Assert.Equal("a", File.ReadAllText(Path.Combine(_folder.FullName, "recovery/a.txt")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(_folder.FullName, "recovery/b.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeferredLoopFolderReadDoesNotPlanFailureRecovery(bool mixedOutcomes)
    {
        Write("payload/copied.txt", "copied");
        var original = Write("source/new-folder", "keep");
        var output = Path.Combine(_folder.FullName, "new-folder", "copied.txt");
        var ready = Path.Combine(_folder.FullName, "ready", "existing.txt");
        var failed = Path.Combine(_folder.FullName, "source", "missing");
        if (mixedOutcomes)
        {
            Write("source/ready", "also keep");
            Write("ready/existing.txt", "existing");
            Write("source/missing", "recover only this file");
        }
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("goto", "payload"), Node("copy", "new-folder"), Node("goto", "source"),
            Node("for-each-in") with { LoopId = id }, Node("for-each-metadata") with { LoopId = id },
            Node("goto", ""), Node("for-each-out") with { LoopId = id }, Node("on-failure"), Node("remove"),
            new("convert", 0, 0, new() { ["input-type"] = "Number", ["output-type"] = "String", ["value"] = "0" })
        ], [Files(0, 1), new(2, 3, "files", "items"), new(4, 5, "name", "value"),
            new(5, 6, "files", "result"), new(6, 7, "failures", "failures"), Files(7, 8), new(7, 9, "count", "value")]);

        var preview = Preview(graph);
        Assert.False(Directory.Exists(Path.GetDirectoryName(output)));
        Assert.Equal("keep", File.ReadAllText(original));
        var unknown = Assert.Single(preview[6].Iterations, iteration => iteration.Name == "new-folder");
        Assert.True(unknown.Nodes[5].PreviewDeferred);
        Assert.Null(unknown.Output);
        Assert.Null(unknown.Failure);
        Assert.Equal(mixedOutcomes ? [failed] : [], preview.Values.SelectMany(result => result.PlannedRemovals));
        Assert.Equal(!mixedOutcomes, preview[8].PreviewDeferred);
        Assert.Equal(mixedOutcomes, File.Exists(failed));
        Assert.Equal(mixedOutcomes ? [ready] : [], preview[6].Files);
        var failures = preview[6].Ports["failures"];
        Assert.Equal(mixedOutcomes ? [failed] : [], failures.IterationFailures.SelectMany(failure => failure.OriginalItem.Files));
        Assert.True(failures.PreviewDeferred);
        Assert.True(preview[9].PreviewDeferred);
        Assert.Null(preview[9].Scalar);

        var run = Run(graph);
        Assert.Equal(mixedOutcomes ? [failed] : [], run[6].Ports["failures"].IterationFailures.SelectMany(failure => failure.OriginalItem.Files));
        Assert.Equal(mixedOutcomes ? [output, ready] : [output], run[6].Files);
        Assert.Equal(mixedOutcomes ? 1 : 0, run[8].Effect?.Succeeded ?? 0);
        Assert.False(File.Exists(failed));
        Assert.Equal("keep", File.ReadAllText(original));
        Assert.Equal("copied", File.ReadAllText(output));
    }

    [Fact]
    public void OnFailureNeverRecoversAReplacementAtAnOriginalPath()
    {
        Write("source/a.txt", "original");
        Write("source/replacement.txt", "replacement");
        Write("occupied/saved.txt", "block one copy");
        var id = Guid.NewGuid();
        var graph = new GraphData([Node("goto", "source"),
            new("for-loop-in", 0, 0, new() { ["iterations"] = "1" }, LoopId: id),
            Node("for-loop-metadata") with { LoopId = id },
            new("rename", 0, 0, new() { ["value"] = "^a$", ["replacement"] = "saved" }),
            new("rename", 0, 0, new() { ["value"] = "^replacement$", ["replacement"] = "a" }),
            Node("copy", "occupied"), Node("for-loop-out") with { LoopId = id }, Node("on-failure"),
            Node("create-folder", "must-not-exist"), Node("copy", "")],
            [new(0, 1, "files", "value"), new(1, 3, "item", "files"), Files(3, 4), Files(4, 5), new(5, 6, "files", "result"),
                new(6, 7, "failures", "failures"), Files(7, 9), new(8, 9, "value", "value")]);
        foreach (var result in new[] { Preview(graph), Run(graph) })
        {
            Assert.True(result[7].IsInactive);
            Assert.Contains("changed", result[7].Warning);
            Assert.Equal(2, Assert.Single(result[7].Ports["details"].IterationFailures).OriginalItem.Files.Count);
            Assert.DoesNotContain(8, result.Keys);
            Assert.True(result[9].IsInactive);
        }
        Assert.Equal("replacement", File.ReadAllText(Path.Combine(_folder.FullName, "source/a.txt")));
        Assert.False(Directory.Exists(Path.Combine(_folder.FullName, "must-not-exist")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnFailureKeepsCountedOriginalValuesInTypedDetails(bool useSeries)
    {
        var file = Write("source/a.txt", "a");
        var id = Guid.NewGuid();
        var graph = new GraphData([Node("goto", "source"), Set("Score", "Number", "4"),
            new("read-attribute", 0, 0, new() { ["attribute"] = "Score", ["type"] = "Number" }),
            Node("variable", "4") with { VariableType = PortType.Number },
            new("for-loop-in", 0, 0, new() { ["iterations"] = "2" }, LoopId: id),
            Node("for-loop-metadata") with { LoopId = id },
            new("divide", 0, 0, new() { ["value"] = "0", ["right"] = "0" }),
            Node("for-loop-out") with { LoopId = id }, Node("on-failure"),
            new("convert", 0, 0, new() { ["input-type"] = "Number", ["output-type"] = "String", ["value"] = "0" })],
            [Files(0, 1), Files(1, 2), useSeries ? new(2, 4, "attribute", "value") : new(3, 4, "value", "value"),
                new(4, 6, "item", "value"), new(5, 6, "index", "right"), new(6, 7, "value", "result"),
                new(7, 8, "failures", "failures"), new(8, 9, "count", "value")]);
        var results = Run(graph);
        var failure = Assert.Single(results[8].Ports["details"].IterationFailures);
        Assert.Equal(0, failure.Index);
        Assert.Contains("divide by zero", failure.Reason);
        Assert.True(results[8].IsInactive);
        Assert.True(results[8].Ports["groups"].IsInactive);
        Assert.Equal("1", results[9].Scalar);
        if (useSeries)
        {
            Assert.Equal(new ValueRow(file, 4m), Assert.Single(failure.OriginalItem.Series!.Rows));
            Assert.Equal(new ValueRow(file, 4m), Assert.Single(results[7].Series!.Rows));
        }
        else
        {
            Assert.Equal("4", failure.OriginalItem.Scalar);
            Assert.Equal("4", results[7].Scalar);
        }
    }

    [Fact]
    public void ForEachGroupCollectsTheWholeActiveGroupAndDoesNotFailTheInactiveArm()
    {
        var a = Write("big/a.txt", "a");
        var b = Write("big/b.txt", "b");
        Write("small/c.txt", "c");
        var graph = new GraphData([
            Node("goto", "small"), Node("group", "Small"), Node("goto", "big"), Node("group", "Big"),
            Node("group-set-operations"), Loop("for-each-in"), Loop("for-each-metadata"),
            Node("count-files"), new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA > 1" }),
            new("branch", 0, 0, new() { ["type"] = "File Groups", ["condition"] = "false" }), Loop("for-each-out")
        ], [Files(0, 1), Files(2, 3), Groups(1, 4), new(3, 4, "groups", "groups-b"),
            new(4, 5, "groups", "items"), new(5, 7, "files", "files"), new(7, 8, "value", "value"),
            new(5, 9, "item", "files"), new(8, 9, "value", "condition"), new(9, 10, "true", "result")]);
        var project = Path.Combine(_folder.FullName, "loop.ndir");
        ProjectFile.Save(project, graph, new(), _folder.FullName);
        var saved = ProjectFile.Load(project).Graph;

        foreach (var results in new[] { Preview(saved), Run(saved) })
        {
            AssertGroup(Assert.Single(results[10].Groups), "Big", a, b);
            Assert.Empty(results[10].Ports["failures"].IterationFailures);
            Assert.Equal("1", results[6].Scalar);
            Assert.Equal("2", results[6].Ports["total"].Scalar);
            Assert.Equal("Big", results[6].Ports["name"].Scalar);
        }

        static SavedNode Loop(string kind) => new(kind, 0, 0, kind == "for-each-metadata" ? new() : new() { ["type"] = "File Groups" },
            LoopId: Guid.Parse("b13cc8fe-c692-4fc6-af63-e9375ebfc707"));
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("3", 3)]
    public void ForLoopRepeatsWithoutConsumingTheInputAndPublishesScalarMetadata(string count, int expected)
    {
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("variable", "payload"),
            new("for-loop-in", 0, 0, new() { ["value"] = "ignored literal", ["iterations"] = count }, LoopId: id),
            new("for-loop-metadata", 0, 0, new(), LoopId: id),
            new("for-loop-out", 0, 0, new(), LoopId: id)
        ], [new(0, 1, "value", "value"), new(1, 3, "item", "result")]);
        var result = Run(graph)[3];
        Assert.Null(result.Error);
        Assert.Equal(expected, result.Iterations.Count);
        Assert.Equal(expected == 0 ? null : "payload", result.Scalar);
        foreach (var iteration in result.Iterations)
        {
            Assert.Equal("payload", iteration.OriginalItem.Scalar);
            Assert.Equal(iteration.Index.ToString(), iteration.Nodes[2].Scalar);
            Assert.Equal(count, iteration.Nodes[2].Ports["total"].Scalar);
            Assert.Equal("", iteration.Nodes[2].Ports["name"].Scalar);
            Assert.Equal(iteration.Index == 0 ? "" : "payload", iteration.Nodes[1].Ports["previous"].Scalar);
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("3")]
    public void ForLoopUsesMetadataToRunEffectsWithoutACollectionOrResult(string count)
    {
        var id = Guid.NewGuid();
        var graph = new GraphData([
            new("for-loop-in", 0, 0, new() { ["iterations"] = count }, LoopId: id),
            new("for-loop-metadata", 0, 0, new(), LoopId: id), new("for-loop-out", 0, 0, new(), LoopId: id),
            new("convert", 0, 0, new() { ["input-type"] = "Number", ["output-type"] = "String", ["value"] = "0" }),
            new("concat", 0, 0, new() { ["value"] = "planned/", ["right"] = "" }), Node("create-folder", "")
        ], [new(1, 3, "index", "value"), new(3, 4, "value", "right"), new(4, 5, "value", "value")]);
        var preview = Preview(graph)[2];
        Assert.False(Directory.Exists(Path.Combine(_folder.FullName, "planned")));
        Assert.All(preview.Iterations, row => Assert.Null(row.Failure));
        var result = Run(graph)[2];
        var expected = int.Parse(count);
        Assert.Equal(expected, result.Iterations.Count);
        Assert.Equal(expected, result.DescendantsAndSelf().Sum(node => node.Effect?.Succeeded ?? 0));
        for (var i = 0; i < expected; i++)
            Assert.True(Directory.Exists(Path.Combine(_folder.FullName, "planned", i.ToString())));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EffectOnlyForLoopInheritsQueuePriority(bool conditional)
    {
        var early = Write("early/same.txt", "early");
        var late = Write("late/same.txt", "late");
        var output = Path.Combine(_folder.FullName, "out", "same.txt");
        var id = Guid.NewGuid();
        var nodes = new List<SavedNode> {
            Node("goto", "late"), Node("run-queue", "+10"), Node("copy", "out"),
            Node("goto", "early"), Node("run-queue", "-10"),
            new("for-loop-in", 0, 0, new() { ["iterations"] = "1" }, LoopId: id),
            Node("for-loop-metadata") with { LoopId = id }, Node("for-loop-out") with { LoopId = id }, Node("copy", "out")
        };
        var links = new List<SavedLink> { Files(0, 1), Files(1, 2), Files(3, 4), new(4, 5, "files", "value") };
        if (conditional)
        {
            nodes.Add(new("branch", 0, 0, new() { ["condition"] = "true" }));
            links.Add(new(5, 9, "item", "files"));
            links.Add(new(9, 8, "true", "files"));
        }
        else
            links.Add(new(5, 8, "item", "files"));
        var graph = new GraphData(nodes.ToArray(), links.ToArray());

        var preview = Preview(graph);
        Assert.False(Directory.Exists(Path.GetDirectoryName(output)));
        var run = Run(graph);
        Assert.Equal("early", File.ReadAllText(output));
        foreach (var result in new[] { preview, run })
        {
            var iteration = Assert.Single(result[7].Iterations);
            Assert.Equal(early, Assert.Single(iteration.OriginalItem.Files));
            Assert.Equal(output, Assert.Single(iteration.Nodes[8].Files));
            Assert.Empty(result[2].Files);
            Assert.True(Assert.Single(result[2].Effect!.Diagnostics).Skipped);
        }
        Assert.Equal("early", File.ReadAllText(early));
        Assert.Equal("late", File.ReadAllText(late));
    }

    [Fact]
    public void ForEachFileFeedbackKeepsTheLastSuccessAfterACollisionWithSharedState()
    {
        Write("first/a.txt", "first");
        var failedOriginal = Write("second/a.txt", "second");
        Write("third/c.txt", "third");
        var id = Guid.NewGuid();
        var output = Path.Combine(_folder.FullName, "output");
        var graph = new GraphData([
            Node("goto", "first"), Node("goto", "second"), Set("Tag", "String", "retain me"), Node("goto", "third"),
            Node("file-set-operations"), Node("file-set-operations"), Node("create-folder", "output"),
            Node("for-each-in") with { LoopId = id }, Node("for-each-metadata") with { LoopId = id }, Node("copy", ""),
            Node("file-set-operations"), Node("for-each-out") with { LoopId = id, Parameters = new() { ["mode"] = "Feedback" } },
            Node("on-failure")
        ], [Files(1, 2), Files(0, 4), new(2, 4, "files", "files-b"), Files(4, 5), new(3, 5, "files", "files-b"),
            new(5, 7, "files", "items"), new(7, 9, "item", "files"), new(6, 9, "value", "value"),
            new(7, 10, "previous", "files"), new(9, 10, "files", "files-b"), new(10, 11, "files", "result"), new(11, 12, "failures", "failures")]);
        var preview = Preview(graph);
        Assert.False(Directory.Exists(output));
        var run = Run(graph);
        foreach (var results in new[] { preview, run })
        {
            var result = results[11];
            var failure = Assert.Single(result.Ports["failures"].IterationFailures);
            Assert.Equal(new[] { Path.Combine(output, "a.txt"), Path.Combine(output, "c.txt") }, result.Files);
            Assert.Equal(1, failure.Index);
            Assert.Equal("a.txt", failure.Name);
            Assert.Equal(failedOriginal, Assert.Single(failure.OriginalItem.Files));
            Assert.Equal("retain me", Assert.Single(failure.OriginalItem.AttributesAt(0), pair => pair.Key == "Tag").Value);
            Assert.Equal(failedOriginal, Assert.Single(results[12].Files));
            Assert.Equal("retain me", Assert.Single(results[12].AttributesAt(0), pair => pair.Key == "Tag").Value);
            Assert.Contains("already", failure.Reason);
            Assert.Empty(result.Iterations[0].Nodes[7].Ports["previous"].Files);
            Assert.Equal([Path.Combine(output, "a.txt")], result.Iterations[2].Nodes[7].Ports["previous"].Files);
            Assert.All(result.Iterations, iteration => Assert.DoesNotContain(6, iteration.Nodes.Keys));
            Assert.Equal(1, results.Values.SelectMany(node => node.DescendantsAndSelf()).Count(node => node.Effect?.Action == "Create Folder"));
            Assert.Equal(3, results.Values.SelectMany(node => node.DescendantsAndSelf()).Count(node => node.Effect?.Action == "Copy"));
        }
        Assert.Equal("first", File.ReadAllText(Path.Combine(output, "a.txt")));
        Assert.Equal("third", File.ReadAllText(Path.Combine(output, "c.txt")));
        Assert.Equal("second", File.ReadAllText(failedOriginal));
    }

    [Fact]
    public void AnInactiveLoopArmDoesNotDemandItsCapturedOutsideEffect()
    {
        Write("source/a.txt", "a");
        Write("source/b.txt", "b");
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("goto", "source"), Node("for-each-in") with { LoopId = id }, Node("for-each-metadata") with { LoopId = id },
            new("branch", 0, 0, new() { ["condition"] = "false" }), Node("copy", ""),
            Node("for-each-out") with { LoopId = id }, Node("create-folder", "unneeded")
        ], [new(0, 1, "files", "items"), new(1, 3, "item", "files"), new(3, 4, "true", "files"),
            new(6, 4, "value", "value"), new(4, 5, "files", "result")]);
        var run = Run(graph);
        Assert.Equal(2, run[5].Iterations.Count);
        Assert.All(run[5].Iterations, row => { Assert.Null(row.Failure); Assert.Null(row.Output); });
        Assert.DoesNotContain(6, run.Keys);
        Assert.False(Directory.Exists(Path.Combine(_folder.FullName, "unneeded")));
    }

    [Fact]
    public void ForEachCollectKeepsAReadOfTheOriginalAfterASiblingRename()
    {
        var original = Write("source/a.txt", "original text");
        var id = Guid.NewGuid();
        var rename = new SavedNode("rename", 0, 0, new() { ["value"] = "^a$", ["replacement"] = "renamed" });
        var graph = new GraphData([Node("goto", "source"), rename, Node("for-each-in") with { LoopId = id },
            Node("for-each-metadata") with { LoopId = id }, Node("read-text"), Node("for-each-out") with { LoopId = id }],
            [Files(0, 1), new(0, 2, "files", "items"), new(2, 4, "item", "files"), new(4, 5, "files", "result")]);
        var preview = Preview(graph)[5];
        Assert.Equal([original], preview.Files);
        Assert.Equal("original text", preview.AttributeAt("Text", 0));
        Assert.Null(preview.Warning);
        Assert.Equal("original text", File.ReadAllText(original));
        Assert.Empty(Run(graph)[5].Files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForEachCollectDropsTheOldPathWhenItRejoinsTheRename(bool throughGroups)
    {
        var original = Write("source/a.txt", "original text");
        var renamed = Path.Combine(_folder.FullName, "source", "renamed.txt");
        var id = Guid.NewGuid();
        var graph = new GraphData([Node("goto", "source"), Rename("renamed"), Node("for-each-in") with { LoopId = id },
            Node("for-each-metadata") with { LoopId = id }, Node("read-text"), Node("for-each-out") with { LoopId = id },
            Node("group", "Batch"), Node("flatten-groups"), Operation("file-set-operations", "0")],
            [Files(0, 1), new(0, 2, "files", "items"), new(2, 4, "item", "files"), new(4, 5, "files", "result"),
                new(5, 6, "result", "files"), Groups(6, 7), new(throughGroups ? 7 : 5, 8, throughGroups ? "files" : "result", "files"),
                new(1, 8, "files", "files-b")]);

        var preview = Preview(graph);
        Assert.Equal([original], preview[5].Files);
        Assert.Equal("original text", preview[5].AttributeAt("Text", 0));
        Assert.Equal([renamed], preview[8].Files);
        Assert.Equal("original text", File.ReadAllText(original));
        Assert.False(File.Exists(renamed));

        var run = Run(graph);
        Assert.Equal([renamed], run[8].Files);
        Assert.False(File.Exists(original));
        Assert.Equal("original text", File.ReadAllText(renamed));
    }

    [Fact]
    public void ForEachFileCollectKeepsCopyProvenanceForADownstreamRemove()
    {
        var first = Write("source/a.txt", "a");
        var second = Write("source/b.txt", "b");
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("goto", "source"), Node("for-each-in") with { LoopId = id }, Node("for-each-metadata") with { LoopId = id },
            Node("copy", "destination"), Node("for-each-out") with { LoopId = id }, Node("remove")
        ], [new(0, 1, "files", "items"), new(1, 3, "item", "files"), new(3, 4, "copied-sources", "result"), new(4, 5, "result", "files")]);
        var preview = Preview(graph);
        Assert.Equal(new[] { first, second }, preview[5].PlannedRemovals.Order());
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        var run = Run(graph);
        Assert.Empty(run[5].Effect!.Diagnostics);
        Assert.Equal(2, run[5].Effect!.Succeeded);
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.Equal("a", File.ReadAllText(Path.Combine(_folder.FullName, "destination/a.txt")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(_folder.FullName, "destination/b.txt")));
    }

    [Fact]
    public void ForEachFileCollectPreservesDistinctRowsForRepeatedPaths()
    {
        var file = Write("source/a.txt", "a");
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("goto", "source"), Node("file-set-operations"), Node("for-each-in") with { LoopId = id },
            Node("for-each-metadata") with { LoopId = id }, Set("Seen", "Number", "0"),
            Node("for-each-out") with { LoopId = id }
        ], [Files(0, 1), new(0, 1, "files", "files-b"), new(1, 2, "files", "items"),
            new(2, 4, "item", "files"), new(3, 4, "index", "value"), new(4, 5, "files", "result")]);
        var result = Preview(graph)[5];
        Assert.Equal([file, file], result.Files);
        Assert.Equal(new[] { "0", "1" }, Enumerable.Range(0, 2).Select(row => result.AttributesAt(row).Single(pair => pair.Key == "Seen").Value));
    }

    [Theory]
    [InlineData("Files", "files")]
    [InlineData("File Groups", "groups")]
    [InlineData("Boolean", "value")]
    public void ForLoopRepeatsWholeSelectionsAndBooleanScalarsWithoutConvertingThem(string type, string port)
    {
        var a = Write("source/a.txt", "a");
        var b = Write("source/b.txt", "b");
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("goto", "source"), Node("group", "Group"), Node("variable", "true") with { VariableType = PortType.Boolean },
            new("for-loop-in", 0, 0, new() { ["iterations"] = "2" }, LoopId: id),
            new("for-loop-metadata", 0, 0, new(), LoopId: id), new("for-loop-out", 0, 0, new(), LoopId: id)
        ], [Files(0, 1), new(type == "Files" ? 0 : type == "File Groups" ? 1 : 2, 3, port, "value"), new(3, 5, "item", "result")]);
        var result = Run(graph)[5];
        Assert.Equal(2, result.Iterations.Count);
        Assert.Null(result.Error);
        Assert.All(result.Iterations, iteration =>
        {
            Assert.Null(iteration.Failure);
            var item = iteration.OriginalItem;
            if (type == "Files")
                Assert.Equal(new[] { a, b }, item.Files.Order());
            else if (type == "File Groups")
                Assert.Equal(new[] { a, b }, Assert.Single(item.Groups).Selection.Files.Order());
            else
                Assert.Equal("true", item.Scalar);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CountThroughSubnetAndLoopOnlyPlansFolderWhenTheCountIsAuthoritative(bool rename)
    {
        var original = Write("source/a.txt", "a");
        var relay = new GraphData([new("input", 0, 0, new()) { Port = new("input", "Input", PortType.String) },
            new("output", 0, 0, new()) { Port = new("output", "Output", PortType.String) }], [new(0, 1, "port", "port")]);
        var id = Guid.NewGuid();
        var graph = new GraphData([Node("goto", "source"), new("rename", 0, 0, new() { ["value"] = rename ? "^a$" : "^never$", ["replacement"] = "renamed" }),
            Node("count-files"), new("convert", 0, 0, new() { ["input-type"] = "Number", ["output-type"] = "String", ["value"] = "0" }),
            new("subnet", 0, 0, new()) { Name = "Relay", Network = relay },
            Node("for-loop-in") with { LoopId = id }, Node("for-loop-metadata") with { LoopId = id }, Node("for-loop-out") with { LoopId = id },
            Node("create-folder", ""), Node("goto", "source"), new("branch", 0, 0, new() { ["condition"] = "true" }), Node("copy", "backup")],
            [Files(0, 1), Files(0, 2), new(2, 3, "value", "value"), new(3, 4, "value", "input"), new(4, 5, "output", "value"),
                new(5, 7, "item", "result"), new(7, 8, "result", "value"), Files(9, 10), new(10, 11, "true", "files")]);
        var preview = Preview(graph);
        Assert.Equal("1", preview[7].Scalar);
        Assert.Equal(rename, preview[8].PreviewDeferred);
        Assert.False(Directory.Exists(Path.Combine(_folder.FullName, "1")));
        Assert.Equal("a", File.ReadAllText(original));
        if (!rename)
        {
            Assert.Equal(Path.Combine(_folder.FullName, "1"), preview[8].Scalar);
            Assert.Equal([Path.Combine(_folder.FullName, "backup", "a.txt")], preview[11].Files);
        }
        var run = Run(graph);
        Assert.Equal(rename ? "0" : "1", run[7].Scalar);
        Assert.True(Directory.Exists(Path.Combine(_folder.FullName, rename ? "0" : "1")));
        Assert.Equal("a", File.ReadAllText(Path.Combine(_folder.FullName, "backup", rename ? "renamed.txt" : "a.txt")));
    }

    [Fact]
    public void CollectStillExcludesAFileRemovedDuringALaterIteration()
    {
        var original = Write("source/a.txt", "a");
        var id = Guid.NewGuid();
        var graph = new GraphData([Node("goto", "source"), Node("file-set-operations"), Node("for-each-in") with { LoopId = id },
            Node("for-each-metadata") with { LoopId = id }, new("convert", 0, 0, new() { ["input-type"] = "Number", ["output-type"] = "Boolean", ["value"] = "0" }),
            new("branch", 0, 0, new() { ["condition"] = "false" }), Node("remove"), Node("for-each-out") with { LoopId = id }],
            [Files(0, 1), new(0, 1, "files", "files-b"), new(1, 2, "files", "items"), new(3, 4, "index", "value"),
                new(4, 5, "value", "condition"), new(2, 5, "item", "files"), new(5, 6, "true", "files"), new(2, 7, "item", "result")]);
        var preview = Preview(graph)[7];
        Assert.Equal([original], preview.Iterations[0].Output!.Files);
        Assert.Empty(preview.Files);
        Assert.Contains("later iteration", preview.Warning);
        Assert.Equal([original], preview.PlannedRemovals);
        Assert.True(File.Exists(original));
        Assert.Empty(Run(graph)[7].Files);
        Assert.False(File.Exists(original));
    }

    [Fact]
    public void ForLoopCanAccumulateScalarFeedbackFromAZeroSeed()
    {
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("variable", "2") with { VariableType = PortType.Number },
            new("for-loop-in", 0, 0, new() { ["iterations"] = "3" }, LoopId: id),
            new("for-loop-metadata", 0, 0, new(), LoopId: id),
            new("add", 0, 0, new() { ["value"] = "0", ["right"] = "0" }),
            new("for-loop-out", 0, 0, new(), LoopId: id)
        ], [new(0, 1, "value", "value"), new(1, 3, "item", "value"), new(1, 3, "previous", "right"), new(3, 4, "value", "result")]);
        var result = Run(graph)[4];
        Assert.Equal("6", result.Scalar);
        Assert.Equal(new[] { "2", "4", "6" }, result.Iterations.Select(iteration => iteration.Output?.Scalar));
    }

    [Fact]
    public void ForLoopPreservesNumberSeriesAndSourceRows()
    {
        var file = Write("source/a.txt", "a");
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("goto", "source"), Set("Score", "Number", "4"),
            new("read-attribute", 0, 0, new() { ["attribute"] = "Score", ["type"] = "Number" }),
            new("for-loop-in", 0, 0, new() { ["iterations"] = "2" }, LoopId: id),
            new("for-loop-metadata", 0, 0, new(), LoopId: id),
            new("for-loop-out", 0, 0, new(), LoopId: id),
            new("aggregate", 0, 0, new() { ["operation"] = "0", ["value"] = "0" })
        ], [Files(0, 1), Files(1, 2), new(2, 3, "attribute", "value"), new(3, 5, "item", "result"), new(5, 6, "result", "value")]);
        var results = Run(graph);
        Assert.All(results[5].Iterations, iteration => Assert.Same(iteration.OriginalItem.Series, iteration.Output!.Series));
        Assert.Equal(new ValueRow(file, 4m), Assert.Single(results[5].Series!.Rows));
        Assert.Equal("4", results[6].Scalar);
    }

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
            Node("count-files"), groups ? Node("group", "Original") : Node("filter-by-extension", ".txt"),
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

    [Theory]
    [InlineData("red")]
    [InlineData(null)]
    public void FileAppendLeavesEachOccurrenceWithItsOwnTag(string? leftTag)
    {
        var file = Write("shared/a.txt", "a");
        var graph = new GraphData([Node("goto", "shared"), Set("Tag", "String", leftTag ?? "red"),
            Set("Tag", "String", "blue"), Operation("file-set-operations", "0"), Node("split", "Tag == blue")],
            [Files(0, 1), Files(0, 2), Files(leftTag is null ? 0 : 1, 3), new(2, 3, "files", "files-b"), Files(3, 4)]);

        foreach (var results in new[] { Preview(graph), Run(graph) })
        {
            Assert.Equal(new[] { file, file }, results[3].Files);
            var matched = results[4];
            var unmatched = matched.Ports["unmatched"];
            Assert.Equal(file, Assert.Single(matched.Files));
            Assert.Equal(file, Assert.Single(unmatched.Files));
            Assert.Contains(KeyValuePair.Create("Tag", "blue"), matched.AttributesAt(0));
            Assert.Equal(leftTag, unmatched.AttributesAt(0).SingleOrDefault(pair => pair.Key == "Tag").Value);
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
            Node("goto", "files"), Node("filter-by-extension", ".left"), Node("filter-by-extension", ".right"), Node("filter-by-extension", ".common"),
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

    [Fact]
    public void GroupAppendKeepsSiblingSelectionForPreviewButNotForWrites()
    {
        var original = Write("source/a.txt", "original");
        var renamed = Path.Combine(_folder.FullName, "source", "renamed.txt");
        var graph = new GraphData([Node("goto", "source"), Rename("renamed"), Node("group", "Batch"),
            Operation("group-set-operations", "0"), Node("select-group", "Batch"), Node("copy", "out")],
            [Files(0, 1), Files(0, 2), Groups(2, 3), new(2, 3, "groups", "groups-b"), Groups(3, 4), Files(4, 5)]);

        var preview = Preview(graph);
        AssertGroup(Assert.Single(preview[3].Groups), "Batch", original, original);
        Assert.Null(preview[3].Warning);
        Assert.Equal([original, original], preview[4].Files);
        Assert.True(preview[5].PreviewDeferred);
        Assert.Null(preview[5].Effect);
        Assert.Empty(preview[5].Files);
        Assert.True(File.Exists(original));
        Assert.False(File.Exists(renamed));

        var run = Run(graph);
        Assert.Empty(run[4].Files);
        Assert.Empty(run[5].Files);
        Assert.False(File.Exists(original));
        Assert.True(File.Exists(renamed));
    }

    [Fact]
    public void GroupAppendKeepsTagsForRepeatedPathsInMatchingGroups()
    {
        var file = Write("shared/a.txt", "a");
        var graph = new GraphData([Node("goto", "shared"), Set("Tag", "String", "red"), Set("Tag", "String", "blue"),
            Node("group", "Draft"), Node("group", "draft"), Operation("group-set-operations", "0"),
            Node("select-group", "Draft"), Node("split", "Tag == blue")],
            [Files(0, 1), Files(0, 2), Files(1, 3), Files(2, 4), Groups(3, 5), new(4, 5, "groups", "groups-b"),
                Groups(5, 6), Files(6, 7)]);

        foreach (var results in new[] { Preview(graph), Run(graph) })
        {
            AssertGroup(Assert.Single(results[5].Groups), "Draft", file, file);
            var matched = results[7];
            var unmatched = matched.Ports["unmatched"];
            Assert.Equal(file, Assert.Single(matched.Files));
            Assert.Equal(file, Assert.Single(unmatched.Files));
            Assert.Equal(KeyValuePair.Create("Tag", "blue"), Assert.Single(matched.AttributesAt(0)));
            Assert.Equal(KeyValuePair.Create("Tag", "red"), Assert.Single(unmatched.AttributesAt(0)));
        }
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
            Node("group", combineNames ? "cached" : "Other"), Node("group-set-operations"), Node("select-group", "CACHED"), Rename("moved")
        ], [Files(0, 1), Files(0, 2), Files(3, 4), Groups(1, 5), new(4, 5, "groups", "groups-b"), Groups(5, 6), Files(6, 7)]);

        var preview = Preview(graph);
        Assert.Equal("first", File.ReadAllText(first));
        Assert.Equal("second", File.ReadAllText(second));
        Assert.Equal("third", File.ReadAllText(third));
        var run = Run(graph);
        Assert.All(run.Values, result => Assert.Null(result.Error));
        Assert.Equal(combineNames ? new[] { third } : Array.Empty<string>(), run[6].Files);
        Assert.Equal(combineNames ? [first, second, third] : [first, second], preview[6].Files);
        Assert.Equal(combineNames ? 1 : 0, run[7].Effect!.Succeeded);
        Assert.True(preview[7].PreviewDeferred);
        Assert.Null(preview[7].Effect);
        Assert.Empty(preview[7].Files);
        Assert.Equal("second", File.ReadAllText(first));
        Assert.Equal("first", File.ReadAllText(Path.Combine(_folder.FullName, "001.txt")));
        Assert.False(File.Exists(Path.Combine(_folder.FullName, "moved.txt")));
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
