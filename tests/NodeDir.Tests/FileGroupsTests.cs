using System.IO.Compression;
using System.Text.Json;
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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void EffectOnlyForLoopInheritsQueuePriority(bool conditional, bool wiredCount)
    {
        var early = Write("early/same.txt", "early");
        var late = Write("late/same.txt", "late");
        var output = Path.Combine(_folder.FullName, "out", "same.txt");
        var id = Guid.NewGuid();
        var nodes = new List<SavedNode> {
            Node("goto", "late"), Node("run-queue", "+10"), Node("copy", "out"),
            Node("goto", "early"), Node("run-queue", "-10"),
            new("for-loop-in", 0, 0, new() { ["iterations"] = wiredCount ? "0" : "1" }, LoopId: id),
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
        if (wiredCount)
        {
            links.Add(new(nodes.Count, 5, "value", "iterations"));
            nodes.Add(new("variable", 0, 0, new() { ["value"] = "1" }, PortType.Number));
        }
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void EarlyLoopValuePriorityDoesNotAdvanceLaterCountCopy(bool wiredCount, bool consumeResult)
    {
        Write("seed/same.txt", "seed");
        Write("late/same.txt", "late");
        Write("middle/same.txt", "middle");
        var output = Path.Combine(_folder.FullName, "out", "same.txt");
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("goto", "seed"), Node("run-queue", "-10"),
            Node("goto", "late"), Node("run-queue", "+10"), Node("copy", "out"), Node("count-files"),
            Node("goto", "middle"), Node("run-queue", "0"), Node("copy", "out"),
            new("for-loop-in", 0, 0, new() { ["iterations"] = "1" }, LoopId: id),
            Node("for-loop-metadata") with { LoopId = id }, Node("for-loop-out") with { LoopId = id },
            .. (consumeResult ? new[] { Node("copy", "export") } : [])
        ], [Files(0, 1), Files(2, 3), Files(3, 4), Files(4, 5), Files(6, 7), Files(7, 8),
            new(1, 9, "files", "value"), new(9, 11, "item", "result"),
            .. (wiredCount ? new SavedLink[] { new(5, 9, "value", "iterations") } : []),
            .. (consumeResult ? new SavedLink[] { new(11, 12, "result", "files") } : [])]);

        var preview = Preview(graph);
        Assert.False(File.Exists(output));
        var run = Run(graph);
        Assert.Equal("middle", File.ReadAllText(output));
        foreach (var results in new[] { preview, run })
        {
            Assert.Null(results[11].Error);
            Assert.Equal(wiredCount ? 0 : 1, results[11].Iterations.Count);
            Assert.Equal("0", results[5].Scalar);
            Assert.True(Assert.Single(results[4].Effect!.Diagnostics).Skipped);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WiredZeroSkipsTheValueSupplierUnlessItHasAnotherConsumer(bool shared)
    {
        Write("input/one.txt", "source");
        var output = Path.Combine(_folder.FullName, "out", "one.txt");
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("goto", "input"), Node("copy", "out"),
            new("variable", 0, 0, new() { ["value"] = "0" }, PortType.Number),
            new("for-loop-in", 0, 0, new() { ["iterations"] = "2" }, LoopId: id),
            Node("for-loop-metadata") with { LoopId = id }, Node("for-loop-out") with { LoopId = id },
            .. (shared ? new[] { Node("count-files") } : [])
        ], [Files(0, 1), new(1, 3, "files", "value"), new(2, 3, "value", "iterations"), new(3, 5, "item", "result"),
            .. (shared ? new[] { Files(1, 6) } : [])]);

        var preview = Preview(graph);
        Assert.False(File.Exists(output));
        var run = Run(graph);
        Assert.Equal(shared, File.Exists(output));
        foreach (var results in new[] { preview, run })
        {
            Assert.Empty(results[5].Iterations);
            Assert.Null(results[5].Error);
            Assert.Equal(shared, results.ContainsKey(1));
            if (shared)
                Assert.Equal("1", results[6].Scalar);
        }
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData("0", true)]
    [InlineData("1", false)]
    public void SubnetLoopDemandsValueSupplierOnlyWhenNeeded(string count, bool shared)
    {
        Write("input/one.txt", "source");
        var output = Path.Combine(_folder.FullName, "out", "one.txt");
        var id = Guid.NewGuid();
        var child = new GraphData([
            new("input", 0, 0, new(), Port: new("source", "Source", PortType.Files)),
            new("variable", 0, 0, new() { ["value"] = count }, PortType.Number),
            new("for-loop-in", 0, 0, new() { ["iterations"] = "2" }, LoopId: id),
            Node("for-loop-metadata") with { LoopId = id }, Node("for-loop-out") with { LoopId = id }
        ], [new(0, 2, "port", "value"), new(1, 2, "value", "iterations"), new(2, 4, "item", "result")]);
        var graph = new GraphData([
            Node("goto", "input"), Node("copy", "out"),
            new("subnet", 0, 0, new(), Name: "Nested loop", Network: child),
            .. (shared ? new[] { Node("count-files") } : [])
        ], [Files(0, 1), new(1, 2, "files", "source"), .. (shared ? new[] { Files(1, 3) } : [])]);

        var preview = Preview(graph);
        Assert.False(File.Exists(output));
        var run = Run(graph);
        Assert.Equal(shared || count == "1", File.Exists(output));
        foreach (var results in new[] { preview, run })
        {
            var loop = results[2].Children![4];
            Assert.Null(loop.Error);
            Assert.Equal(count == "1" ? 1 : 0, loop.Iterations.Count);
            Assert.Equal(shared || count == "1", results.ContainsKey(1));
            if (shared)
                Assert.Equal("1", results[3].Scalar);
        }
    }

    [Fact]
    public void WiredCountRejectsEvenASingleRowNumberSeries()
    {
        Write("input/one.txt", "source");
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("goto", "input"), Set("Count", "Number", "3"),
            new("read-attribute", 0, 0, new() { ["attribute"] = "Count", ["type"] = "Number" }),
            Node("for-loop-in") with { LoopId = id }, Node("for-loop-metadata") with { LoopId = id },
            Node("for-loop-out") with { LoopId = id }
        ], [Files(0, 1), Files(1, 2), new(2, 3, "attribute", "iterations"), new(3, 5, "item", "result")]);

        foreach (var results in new[] { Preview(graph), Run(graph) })
        {
            Assert.Single(results[2].Ports["attribute"].Series!.Rows);
            Assert.Empty(results[5].Iterations);
            Assert.Contains("ITERATIONS requires a scalar value", results[5].Error);
        }
    }

    [Fact]
    public void PositiveWiredCountPreservesInactiveValueRouting()
    {
        Write("input/one.txt", "source");
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("goto", "input"), new("branch", 0, 0, new() { ["condition"] = "false" }),
            new("variable", 0, 0, new() { ["value"] = "1" }, PortType.Number),
            Node("for-loop-in") with { LoopId = id }, Node("for-loop-metadata") with { LoopId = id },
            Node("for-loop-out") with { LoopId = id }, Node("count-files")
        ], [Files(0, 1), new(1, 3, "true", "value"), new(2, 3, "value", "iterations"), new(3, 5, "item", "result"),
            new(5, 6, "result", "files")]);

        foreach (var results in new[] { Preview(graph), Run(graph) })
        {
            Assert.True(results[5].IsInactive);
            Assert.True(results[6].IsInactive);
        }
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ForEachGroupCollectFiltersRowsChangedByLaterIterations(bool removeShared)
    {
        var shared = Write("shared/a.txt", "shared");
        var source = Write("source/b.txt", "keep");
        var copy = Path.Combine(_folder.FullName, "copies", "b.txt");
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("goto", "shared"), Node("goto", "source"), Node("copy", "copies"),
            Set("Tag", "String", "left"), Set("Tag", "String", "right"),
            Node("file-set-operations"), Node("file-set-operations"), Node("group", "First"), Node("group", "Second"),
            Node("group-set-operations"), Loop("for-each-in"), Node("for-each-metadata") with { LoopId = id },
            new("compare", 0, 0, new() { ["value"] = "0", ["right"] = removeShared ? "1" : "2", ["condition"] = "InputA == InputB" }),
            new("branch", 0, 0, new() { ["condition"] = "false" }), Node("remove"), Loop("for-each-out")
        ], [Files(1, 2), Files(2, 3), Files(2, 4), Files(3, 5), new(4, 5, "files", "files-b"),
            Files(0, 6), new(5, 6, "files", "files-b"), Files(6, 7), Files(0, 8), Groups(7, 9), new(8, 9, "groups", "groups-b"),
            new(9, 10, "groups", "items"), new(11, 12, "index", "value"), new(12, 13, "value", "condition"),
            Files(10, 13), new(13, 14, "true", "files"), new(10, 15, "item", "result")]);

        var preview = Preview(graph)[15];
        Assert.Equal("shared", File.ReadAllText(shared));
        Assert.Equal("keep", File.ReadAllText(source));
        Assert.False(Directory.Exists(Path.GetDirectoryName(copy)));
        Assert.Equal(removeShared ? [shared] : Array.Empty<string>(), preview.PlannedRemovals);
        AssertCollected(preview);
        var selection = preview.Groups[0].Selection;
        Assert.All(Enumerable.Range(selection.Files.Count - 2, 2), row =>
        {
            Assert.True(selection.IsFilePlannedAt(row));
            Assert.NotNull(selection.PreviewOccurrenceAt(row));
        });

        var run = Run(graph)[15];
        AssertCollected(run);
        Assert.Equal(!removeShared, File.Exists(shared));
        Assert.Equal("keep", File.ReadAllText(copy));
        Assert.All(run.Groups.SelectMany(group => group.Selection.Files), file => Assert.True(File.Exists(file)));

        void AssertCollected(NodeResult result)
        {
            Assert.Null(result.Error);
            Assert.Empty(result.Ports["failures"].IterationFailures);
            Assert.Collection(result.Groups,
                group => AssertGroup(group, "First", removeShared ? [copy, copy] : [shared, copy, copy]),
                group => AssertGroup(group, "Second", removeShared ? [] : [shared]));
            if (removeShared)
                Assert.Contains("later iteration", result.Warning);
            else
                Assert.Null(result.Warning);
            var original = Assert.Single(result.Iterations[0].Output!.Groups).Selection;
            Assert.Equal([shared, copy, copy], original.Files);
            var retained = result.Groups[0].Selection;
            for (var offset = 1; offset <= 2; offset++)
            {
                var row = retained.Files.Count - offset;
                Assert.Equal(offset == 2 ? "left" : "right", retained.AttributeAt("Tag", row));
                Assert.Same(original.FileOccurrenceAt(original.Files.Count - offset), retained.FileOccurrenceAt(row));
                Assert.Same(original.PreviewOccurrenceAt(original.Files.Count - offset), retained.PreviewOccurrenceAt(row));
            }
        }

        SavedNode Loop(string kind) => Node(kind) with { LoopId = id, Parameters = new() { ["type"] = "File Groups" } };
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

    [Theory]
    [InlineData("files", "before-selection", false)]
    [InlineData("copied-sources", "before-selection", true)]
    [InlineData("files", "after-selection", false)]
    [InlineData("copied-sources", "after-selection", false)]
    [InlineData("copied-sources", "after-selection", true)]
    [InlineData("files", "none", false)]
    [InlineData("copied-sources", "none", true)]
    [InlineData("copied-sources", "collision", false)]
    public void CopyPreservesIncompleteGroupSelectionForManifestZip(string output, string scenario, bool moveCopy)
    {
        var removed = Write("source/a.txt", "A");
        var surviving = Write("source/b.txt", "B");
        var archivePath = Path.Combine(_folder.FullName, "bundle.zip");
        var copiedPath = Path.Combine(_folder.FullName, "copies", "b.txt");
        var removeMember = scenario is "before-selection" or "after-selection";
        var collision = scenario == "collision";
        if (collision) Write("copies/a.txt", "occupied");
        var copy = Node("copy", "copies");
        if (moveCopy) copy.Parameters["require-writable-source"] = "true";
        var path = Path.Combine(_folder.FullName, "project.ndir");
        SavedNode range = new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "0" });
        SavedNode zip = new("zip", 0, 0, new() { ["value"] = "bundle.zip", ["working"] = "zip-work", ["manifest"] = "manifest.json" });
        var late = scenario == "after-selection";
        ProjectFile.Save(path, late
            ? new GraphData([Node("goto", "source"), Node("group", "Handoff"), Node("select-group", "Handoff"), range,
                Node("remove"), copy, zip], [Files(0, 1), Groups(1, 2), Files(0, 3), Files(3, 4), Files(2, 5), new(5, 6, output, "files")])
            : new GraphData([Node("goto", "source"), range, Node(removeMember ? "remove" : "count-files"),
                Node("group", "Handoff"), Node("select-group", "Handoff"), copy, zip],
                [Files(0, 1), Files(1, 2), Files(0, 3), Groups(3, 4), Files(4, 5), new(5, 6, output, "files")]), new(), _folder.FullName);
        _folder.CreateSubdirectory("zip-work");
        var graph = ProjectFile.Load(path).Graph;

        Preview(graph);
        Assert.False(File.Exists(archivePath));
        Assert.False(File.Exists(copiedPath));
        Assert.Equal("A", File.ReadAllText(removed));
        Assert.Equal("B", File.ReadAllText(surviving));

        var run = Run(graph);
        Assert.Equal(removeMember && !late, run[late ? 2 : 4].HasDroppedStaleGroupMembers);
        if (late) Assert.Equal(new[] { removed, surviving }, run[2].Files);
        Assert.Equal(removeMember || collision ? 1 : 2, run[5].Effect!.Succeeded);
        Assert.Equal(!removeMember, File.Exists(removed));
        Assert.Equal("B", File.ReadAllText(surviving));
        Assert.Equal("B", File.ReadAllText(copiedPath));
        if (removeMember)
        {
            Assert.False(File.Exists(archivePath));
            Assert.Contains(run[6].Effect!.Diagnostics, diagnostic => diagnostic.Reason.Contains("complete, current file selection"));
        }
        else
        {
            using var archive = ZipFile.OpenRead(archivePath);
            var expected = collision ? new[] { "b.txt" } : new[] { "a.txt", "b.txt" };
            Assert.Equal(expected.Append("manifest.json"), archive.Entries.Select(entry => entry.FullName));
            if (collision) Assert.Equal("occupied", File.ReadAllText(Path.Combine(_folder.FullName, "copies", "a.txt")));
            else Assert.Equal("A", ReadEntry("a.txt"));
            Assert.Equal("B", ReadEntry("b.txt"));
            Assert.Equal(expected, JsonSerializer.Deserialize<string[]>(ReadEntry("manifest.json")));

            string ReadEntry(string name)
            {
                using var reader = new StreamReader(archive.GetEntry(name)!.Open());
                return reader.ReadToEnd();
            }
        }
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
