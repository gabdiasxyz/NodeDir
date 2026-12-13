using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class RunQueueTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RoutedFanInKeepsEarlyScalarSupplierAheadOfMiddleCopy(bool execute, bool disconnectedWatch)
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-queue-routed-fan-in-");
        try
        {
            foreach (var name in new[] { "early", "middle", "late" })
                File.WriteAllText(Path.Combine(folder.CreateSubdirectory(name).FullName, "same.txt"), name);

            var graph = new GraphData([
                Node("goto", "late"), Node("copy", "other"),
                Node("goto", "early"), Node("run-queue", "-10"), Node("copy", "out"), new("count-files", 0, 0, new()),
                new("set-attribute", 0, 0, new() { ["attribute"] = "Count", ["type"] = "Number", ["value"] = "0" }),
                new("branch", 0, 0, new() { ["condition"] = "true" }), Node("goto", "middle"), Node("run-queue", "0"), Node("copy", "out")
            ], [Files(0, 1), Files(2, 3), Files(3, 4), Files(4, 5), Files(1, 6), new(5, 6, "value", "value"),
                Files(6, 7), Files(8, 9), Files(9, 10)]);
            if (disconnectedWatch)
            {
                folder.CreateSubdirectory("watch");
                graph = graph with { Nodes = [.. graph.Nodes, Node("watch-folder", "watch")] };
            }
            graph.Validate();

            var results = execute ? WorkflowRunner.Run(graph, folder.FullName, folder.FullName)
                : WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            var destination = Path.Combine(folder.FullName, "out", "same.txt");
            if (execute)
                Assert.Equal("early", File.ReadAllText(destination));
            else
                Assert.False(Directory.Exists(Path.GetDirectoryName(destination)));
            Assert.Equal(new[] { 4, 10 }, EffectOrder(results).Where(index => index is 4 or 10));
            Assert.Equal(1, results[4].Effect?.Succeeded);
            Assert.Equal(0, results[10].Effect?.Succeeded);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void FanOutInheritsItsQueueAndUsesSavedTerminalOrderForTies()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-queue-branches-");
        try
        {
            var source = folder.CreateSubdirectory("source");
            File.WriteAllText(Path.Combine(source.FullName, "selected.txt"), "fixture");
            var graph = new GraphData([
                Node("copy", "unmarked-second"), Node("copy", "tied-second"),
                Node("goto", "source"), Node("copy", "shared"), Node("run-queue", "+4"),
                Node("copy", "tied-first"), Node("run-queue", "4"),
                Node("copy", "unmarked-first"), Node("filter-by-extension", ".txt"), Node("filter-by-extension", ".txt"),
            ], [Files(2, 3), Files(3, 4), Files(4, 5), Files(4, 1), Files(1, 6),
                Files(2, 0), Files(0, 9), Files(2, 7), Files(7, 8)]);
            graph.Validate();

            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.Equal(new[] { 3, 5, 1, 7, 0 }, EffectOrder(preview));
            Assert.Equal(new[] { "source" }, folder.EnumerateDirectories().Select(dir => dir.Name));
            Assert.Equal(preview[3].Files, preview[4].Files);
            Assert.Equal(preview[3].PlannedFiles, preview[4].PlannedFiles);
            Assert.Null(preview[4].Effect);

            var run = WorkflowRunner.Run(graph, folder.FullName, folder.FullName);
            Assert.Equal(EffectOrder(preview), EffectOrder(run));
            foreach (var (_, result) in run)
            {
                Assert.Null(result.Error);
                if (result.Effect is { } effect)
                {
                    Assert.Equal(1, effect.Succeeded);
                    Assert.Empty(effect.Diagnostics);
                    Assert.Equal("fixture", File.ReadAllText(Assert.Single(result.Files)));
                }
            }
            Assert.Equal(run[3].Files, run[4].Files);
            Assert.Null(run[4].Effect);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QueuePlacementPreservesRenameNumberingAndDiagnostics(bool markerBeforeRename)
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-queue-numbering-");
        try
        {
            var a = Path.Combine(folder.FullName, "a.txt");
            var b = Path.Combine(folder.FullName, "b.txt");
            var moved = Path.Combine(folder.FullName, "moved.txt");
            var numbered = Path.Combine(folder.FullName, "item-001.txt");
            File.WriteAllText(a, "first");
            File.WriteAllText(b, "second");
            var graph = new GraphData([
                Node("goto", "."), Rename("^a$", "moved"), Node("run-queue", "-1"),
                Rename("^.+$", "item-{###}"), Node("run-queue", "1"),
            ], [Files(0, 1), Files(1, 2), .. (markerBeforeRename ? new[] { Files(0, 4), Files(4, 3) }
                : new[] { Files(0, 3), Files(3, 4) })]);
            graph.Validate();

            Verify(WorkflowRunner.Preview(graph, folder.FullName, folder.FullName));
            Assert.Equal(new[] { a, b }, Directory.GetFiles(folder.FullName).Order(StringComparer.Ordinal));
            Verify(WorkflowRunner.Run(graph, folder.FullName, folder.FullName));
            Assert.Equal(new[] { numbered, moved }, Directory.GetFiles(folder.FullName).Order(StringComparer.Ordinal));
            Assert.Equal("first", File.ReadAllText(moved));
            Assert.Equal("second", File.ReadAllText(numbered));

            void Verify(IReadOnlyDictionary<int, NodeResult> results)
            {
                Assert.Equal(new[] { 1, 3 }, EffectOrder(results));
                Assert.Equal(numbered, Assert.Single(results[3].Files));
                var effect = results[3].Effect!;
                Assert.Equal(1, effect.Succeeded);
                Assert.Equal(new NodeDiagnostic(a, "The selected file was already renamed by an earlier node.", false),
                    Assert.Single(effect.Diagnostics));

                var input = results[markerBeforeRename ? 0 : 3];
                Assert.Equal(input.Files, results[4].Files);
                Assert.Equal(input.PlannedFiles, results[4].PlannedFiles);
                Assert.Null(results[4].Warning);
                Assert.Empty(results[4].InvalidatedPaths);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void BranchArmsWithDifferentQueuesCanReconverge(string condition)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName, "a.txt");
            File.WriteAllText(file, "content");
            var graph = new GraphData([
                Node("goto", "."), new("branch", 0, 0, new() { ["condition"] = condition }),
                Node("run-queue", "-10"), Node("run-queue", "10"),
                new("file-set-operations", 0, 0, new() { ["operation"] = "2" })
            ], [Files(0, 1), new(1, 2, "true", "files"), new(1, 3, "false", "files"),
                Files(2, 4), new(3, 4, "files", "files-b")]);
            var result = WorkflowRunner.Run(graph, folder.FullName, folder.FullName);
            Assert.Equal([file], result[4].Files);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void ConditionalSetJoinHonorsSupplierQueuesWithoutSwappingOperands(bool execute, bool swapInputs, bool queueAfterJoin)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(folder.CreateSubdirectory("late").FullName, "same.txt"), "late");
            File.WriteAllText(Path.Combine(folder.CreateSubdirectory("early").FullName, "same.txt"), "early");
            var graph = new GraphData([
                Node("goto", "late"), new("branch", 0, 0, new() { ["condition"] = "true" }),
                Node("run-queue", "+10"), Node("copy", "out"),
                Node("goto", "early"), Node("run-queue", "-10"), Node("copy", "out"),
                new("file-set-operations", 0, 0, new() { ["operation"] = "3" }), // A minus B
                .. (queueAfterJoin ? new[] { Node("run-queue", "0") } : []),
            ], [Files(0, 1), new(1, 2, "true", "files"), Files(2, 3), Files(4, 5), Files(5, 6),
                Files(swapInputs ? 6 : 3, 7), new(swapInputs ? 3 : 6, 7, "files", "files-b"),
                .. (queueAfterJoin ? new[] { Files(7, 8) } : []),
            ]);
            var destination = Path.Combine(folder.FullName, "out", "same.txt");

            var results = execute ? WorkflowRunner.Run(graph, folder.FullName, folder.FullName)
                : WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.Equal(new[] { 6, 3 }, EffectOrder(results));
            Assert.Equal(1, results[6].Effect!.Succeeded);
            Assert.Equal(0, results[3].Effect!.Succeeded);
            Assert.Equal(swapInputs ? new[] { destination } : Array.Empty<string>(), results[7].Files);
            if (execute)
                Assert.Equal("early", File.ReadAllText(destination));
            else
                Assert.False(Directory.Exists(Path.GetDirectoryName(destination)));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void InactiveFailureRecoveryDoesNotReorderIndependentCopies(bool execute, bool observeFailures)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { "first", "second" })
                File.WriteAllText(Path.Combine(folder.CreateSubdirectory(name).FullName, "same.txt"), name);
            var id = Guid.NewGuid();
            var graph = new GraphData([
                Node("goto", "first"), Node("copy", "out"), Node("goto", "second"), Node("copy", "out"),
                new("count-files", 0, 0, new()),
                new("for-loop-in", 0, 0, new() { ["iterations"] = "0" }, LoopId: id),
                new("for-loop-metadata", 0, 0, new(), LoopId: id),
                new("for-loop-out", 0, 0, new(), LoopId: id),
                .. (observeFailures ? new SavedNode[] { new("on-failure", 0, 0, new()), Node("copy", "recovery"),
                    Node("create-folder", "unused") } : []),
            ], [Files(0, 1), Files(2, 3), Files(1, 4),
                .. (observeFailures ? new[] { new SavedLink(7, 8, "failures", "failures"), Files(8, 9),
                    new(10, 5, "value", "value") } : []),
            ]);
            var results = execute ? WorkflowRunner.Run(graph, folder.FullName, folder.FullName)
                : WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            var destination = Path.Combine(folder.FullName, "out", "same.txt");

            Assert.Equal(new[] { 1, 3 }, EffectOrder(results));
            Assert.Equal(1, results[1].Effect!.Succeeded);
            Assert.Equal(0, results[3].Effect!.Succeeded);
            Assert.Empty(results[7].Iterations);
            if (observeFailures)
            {
                Assert.True(results[9].IsInactive);
                Assert.False(results.ContainsKey(10));
            }
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "recovery")));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "unused")));
            if (execute)
                Assert.Equal("first", File.ReadAllText(destination));
            else
                Assert.False(Directory.Exists(Path.GetDirectoryName(destination)));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void InactiveFailureObserverDoesNotReorderCopyFeedingAnOrdinarySubnet(bool execute, bool observeFailures)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { "first", "second" })
                File.WriteAllText(Path.Combine(folder.CreateSubdirectory(name).FullName, "same.txt"), name);
            var move = SubnetTemplate.Move();
            move.Parameters["destination"] = "moved";
            var loop = Guid.NewGuid();
            var graph = new GraphData([
                Node("goto", "first"), Node("copy", "out"), Node("goto", "second"), Node("copy", "out"), move,
                new("for-loop-in", 0, 0, new() { ["iterations"] = "0" }, LoopId: loop),
                new("for-loop-metadata", 0, 0, new(), LoopId: loop),
                new("for-loop-out", 0, 0, new(), LoopId: loop),
                .. (observeFailures ? new SavedNode[] { new("on-failure", 0, 0, new()) } : []),
            ], [Files(0, 1), Files(2, 3), new(1, 4, "files", "source"),
                .. (observeFailures ? new SavedLink[] { new(7, 8, "failures", "failures") } : []),
            ]);
            var destination = Path.Combine(folder.FullName, "out", "same.txt");
            var moved = Path.Combine(folder.FullName, "moved", "same.txt");
            var results = execute ? WorkflowRunner.Run(graph, folder.FullName, folder.FullName)
                : WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);

            Assert.Equal(new[] { 1, 3 }, EffectOrder(results));
            Assert.Equal(1, results[1].Effect!.Succeeded);
            Assert.Equal(0, results[3].Effect!.Succeeded);
            Assert.Equal(moved, Assert.Single(results[4].Files));
            Assert.Empty(results[7].Iterations);
            if (observeFailures)
                Assert.True(results[8].IsInactive);
            Assert.False(File.Exists(destination));
            if (execute)
                Assert.Equal("first", File.ReadAllText(moved));
            else
            {
                Assert.Equal(destination, Assert.Single(results[4].PlannedRemovals));
                Assert.False(Directory.Exists(Path.GetDirectoryName(destination)));
                Assert.False(Directory.Exists(Path.GetDirectoryName(moved)));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, "-10")]
    [InlineData(true, "-10")]
    [InlineData(true, "+10")]
    public void LoopQueuePriorityReachesScalarObservers(bool observe, string secondOrder)
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-loop-queue-");
        try
        {
            foreach (var name in new[] { "first", "second" })
                File.WriteAllText(Path.Combine(folder.CreateSubdirectory(name).FullName, "same.txt"), name);
            var loop = Guid.NewGuid();
            var graph = new GraphData([
                new("for-loop-in", 0, 0, new() { ["iterations"] = "1", ["value"] = "out" }, LoopId: loop),
                new("for-loop-metadata", 0, 0, new(), LoopId: loop),
                new("for-loop-out", 0, 0, new(), LoopId: loop),
                Node("goto", "first"), Node("run-queue", "+10"), Node("copy", ""),
                Node("goto", "second"), Node("run-queue", secondOrder), Node("copy", ""),
                .. (observe ? new SavedNode[] { new("count-files", 0, 0, new()),
                    new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA > 0" }) } : []),
            ], [Files(3, 4), Files(4, 5), Files(6, 7), Files(7, 8),
                new(0, 5, "item", "value"), new(0, 8, "item", "value"),
                .. (observe ? new[] { Files(8, 9), new SavedLink(9, 10, "value", "value") } : []),
            ]);
            graph.Validate();
            var destination = Path.Combine(folder.FullName, "out", "same.txt");
            Verify(WorkflowRunner.Preview(graph, folder.FullName, folder.FullName));
            Assert.False(File.Exists(destination));
            Verify(WorkflowRunner.Run(graph, folder.FullName, folder.FullName));
            Assert.Equal(secondOrder == "-10" ? "second" : "first", File.ReadAllText(destination));

            void Verify(IReadOnlyDictionary<int, NodeResult> results)
            {
                var body = Assert.Single(results[2].Iterations).Nodes;
                Assert.Equal(secondOrder == "-10" ? new[] { 8, 5 } : new[] { 5, 8 }, EffectOrder(body));
                Assert.Equal(secondOrder == "-10" ? 1 : 0, body[8].Effect!.Succeeded);
                Assert.Equal(secondOrder == "-10" ? 0 : 1, body[5].Effect!.Succeeded);
                if (observe)
                    Assert.Equal(secondOrder == "-10" ? "true" : "false", body[10].Scalar);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void MixedFanInUsesQueuePriorityInALoopJustLikeEagerEvaluation(bool loop, bool queued)
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-mixed-queue-");
        try
        {
            var graph = MixedFanInFixture(folder.FullName, watch: false, loop, queued);
            var destination = Path.Combine(folder.FullName, "out", "same.txt");
            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.False(File.Exists(destination));
            var run = WorkflowRunner.Run(graph, folder.FullName, folder.FullName);
            Assert.Equal(queued ? "early"u8.ToArray() : "late"u8.ToArray(), File.ReadAllBytes(destination));
            foreach (var results in new[] { preview, run })
                AssertMixedFanIn(loop ? Assert.Single(results[10].Iterations).Nodes : results, queued);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void LoopRunsQueuedScalarSupplierBeforeIndependentMiddleCopy(bool execute, bool observeResult, bool intermediateFanIn)
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-loop-queue-");
        try
        {
            foreach (var name in new[] { "early", "middle", "late" })
                File.WriteAllText(Path.Combine(folder.CreateSubdirectory(name).FullName, "same.txt"), name);
            var id = Guid.NewGuid();
            // Anchor the +10 Files supplier inside the loop so its copy order is observable.
            const int lateInput = 14;
            var countConsumer = observeResult ? 16 : 15;
            var graph = new GraphData([
                Node("goto", "late"), Node("run-queue", "+10"), Node("copy", "other"),
                Node("goto", "early"), Node("run-queue", "-10"), Node("copy", ""),
                new("count-files", 0, 0, new()),
                new("set-attribute", 0, 0, new() { ["attribute"] = "Count", ["type"] = "Number", ["value"] = "0" }),
                Node("goto", "middle"), Node("run-queue", "0"), Node("copy", ""),
                new("for-loop-in", 0, 0, new() { ["iterations"] = "1", ["value"] = "out" }, LoopId: id),
                new("for-loop-metadata", 0, 0, new(), LoopId: id),
                new("for-loop-out", 0, 0, new(), LoopId: id),
                new("set-attribute", 0, 0, new() { ["attribute"] = "Loop", ["type"] = "Number", ["value"] = "0" }),
                .. (observeResult ? new[] { Node("create-folder", "unused") } : []),
                .. (intermediateFanIn ? new SavedNode[] { new("count-files", 0, 0, new()) } : [])
            ], [Files(0, lateInput), new(11, lateInput, "item", "attribute"), Files(lateInput, 1),
                Files(1, 2), Files(3, 4), Files(4, 5), Files(5, 6), Files(2, 7),
                new(6, 7, "value", "value"), Files(8, 9), Files(9, 10),
                new(11, 5, "item", "value"), new(11, 10, "item", "value"), new(11, 7, "item", "attribute"),
                new(11, 13, "item", "result"),
                .. (observeResult ? new[] { new SavedLink(13, 15, "result", "value") } : []),
                .. (intermediateFanIn ? new[] { Files(7, countConsumer) } : [])]);
            graph.Validate();
            var results = execute ? WorkflowRunner.Run(graph, folder.FullName, folder.FullName)
                : WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            var body = Assert.Single(results[13].Iterations).Nodes;
            var destination = Path.Combine(folder.FullName, "out", "same.txt");

            if (execute)
                Assert.Equal("early", File.ReadAllText(destination));
            else
                Assert.False(Directory.Exists(Path.GetDirectoryName(destination)));
            Assert.Equal(new[] { 5, 10, 2 }, EffectOrder(body));
            Assert.Equal(1, body[5].Effect!.Succeeded);
            Assert.Equal(0, body[10].Effect!.Succeeded);
            Assert.Equal("1", body[6].Scalar);
            if (intermediateFanIn)
                Assert.Equal("1", body[countConsumer].Scalar);
        }
        finally { folder.Delete(recursive: true); }
    }

    internal static GraphData MixedFanInFixture(string root, bool watch, bool loop = false, bool queued = true)
    {
        foreach (var name in new[] { "late", "early" })
            File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(root, name)).FullName, "same.txt"),
                name == "late" ? "late"u8.ToArray() : "early"u8.ToArray());
        var nodes = new List<SavedNode> {
            Node(watch ? "watch-folder" : "goto", "late"), Marker("+10"), Node("copy", "out"),
            Node("goto", "early"), Marker("-10"), Node("copy", "out"),
            new("count-files", 0, 0, new()),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Count", ["type"] = "Number", ["value"] = "0" })
        };
        var links = new List<SavedLink> {
            new(0, 1, "files", queued ? "files" : "input"), new(1, 2, queued ? "files" : "result", "files"),
            new(3, 4, "files", queued ? "files" : "input"), new(4, 5, queued ? "files" : "result", "files"),
            Files(5, 6), Files(2, 7), new(6, 7, "value", "value")
        };
        if (loop)
        {
            var id = Guid.NewGuid();
            nodes.Add(new("for-loop-in", 0, 0, new() { ["iterations"] = "1", ["value"] = "out" }, LoopId: id));
            nodes.Add(new("for-loop-metadata", 0, 0, new(), LoopId: id));
            nodes.Add(new("for-loop-out", 0, 0, new(), LoopId: id));
            links.Add(new(8, 2, "item", "value"));
            links.Add(new(8, 5, "item", "value"));
        }
        return new([.. nodes], [.. links]);

        SavedNode Marker(string order) => queued ? Node("run-queue", order) : new("null", 0, 0, new());
    }

    internal static void AssertMixedFanIn(IReadOnlyDictionary<int, NodeResult> results, bool earlyWins = true)
    {
        Assert.Equal(earlyWins ? 0 : 1, results[2].Effect!.Succeeded);
        Assert.Equal(earlyWins ? 1 : 0, results[5].Effect!.Succeeded);
        Assert.Equal(earlyWins ? "1" : "0", results[6].Scalar);
        Assert.Null(results[7].Error);
        Assert.Equal(earlyWins ? 0 : 1, results[7].Files.Count);
    }

    [Theory]
    [InlineData(true, null, "2", false)]
    [InlineData(true, "false", "2", false)]
    [InlineData(true, "true", "2", false)]
    [InlineData(true, "false", "1", false)]
    [InlineData(true, "true", "1", false)]
    [InlineData(false, "true", "2", true)]
    [InlineData(false, "true", "1", false)]
    public void OnlyReachableSubnetInputDefaultsCarryQueueOrder(bool outerWire, string? selector, string downstreamOrder, bool conflict)
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-subnet-queue-");
        try
        {
            foreach (var name in new[] { "outer", "fallback" })
                File.WriteAllText(Path.Combine(folder.CreateSubdirectory(name).FullName, "selected.txt"), name);
            var subnet = new SavedNode("subnet", 0, 0, new(), Name: "Recipe", Network: new GraphData([
                Node("goto", "fallback"), Node("copy", "dormant"), Node("run-queue", "1"),
                new("input", 0, 0, new() { ["set-default"] = "false" }, Port: new("source", "Source", PortType.Files)),
                Node("run-queue", downstreamOrder), Node("copy", "output"),
                .. (selector is not null ? new SavedNode[] { new("compare", 0, 0, new()
                    { ["value"] = "0", ["right"] = "1", ["condition"] = selector == "true" ? "InputA < InputB" : "InputA > InputB" }) } : []),
            ], [Files(0, 1), Files(1, 2), new(2, 3, "files", "default-value"), new(3, 4, "port", "files"), Files(4, 5),
                .. (selector is not null ? new SavedLink[] { new(6, 3, "value", "set-default") } : [])]));
            var graph = new GraphData([Node("goto", "outer"), subnet], outerWire ? [new(0, 1, "files", "source")] : []);
            var copied = Path.Combine(folder.FullName, "output", "selected.txt");
            var dormant = Path.Combine(folder.FullName, "dormant");

            if (conflict)
            {
                Assert.Contains("Conflicting Queue Order", Assert.Throws<InvalidDataException>(() =>
                    WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)).Message);
                Assert.Contains("Conflicting Queue Order", Assert.Throws<InvalidDataException>(() =>
                    WorkflowRunner.Run(graph, folder.FullName, folder.FullName)).Message);
                Assert.False(Directory.Exists(dormant));
                Assert.False(File.Exists(copied));
                return;
            }

            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[1].Children!;
            Assert.Equal(1, preview[5].Effect!.Succeeded);
            Assert.False(Directory.Exists(dormant));
            Assert.False(File.Exists(copied));
            var run = WorkflowRunner.Run(graph, folder.FullName, folder.FullName)[1].Children!;
            Assert.Equal(1, run[5].Effect!.Succeeded);
            Assert.Equal(outerWire ? "outer" : "fallback", File.ReadAllText(copied));
            Assert.Equal(!outerWire, Directory.Exists(dormant));
            if (outerWire)
                Assert.Null(run.GetValueOrDefault(1)?.Effect);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void BranchQueuePriorityReachesATerminalThroughScalarOutputs()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(folder.CreateSubdirectory("late").FullName, "same.txt"), "late");
            File.WriteAllText(Path.Combine(folder.CreateSubdirectory("early").FullName, "same.txt"), "early");
            var graph = new GraphData([
                Node("goto", "late"), Node("run-queue", "+10"), Node("copy", "out"),
                Node("goto", "early"), Node("run-queue", "-10"),
                new("branch", 0, 0, new() { ["condition"] = "true" }), Node("copy", "out"),
                new("count-files", 0, 0, new()),
                new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA > 0" })
            ], [Files(0, 1), Files(1, 2), Files(3, 4), Files(4, 5), new(5, 6, "true", "files"),
                Files(6, 7), new(7, 8, "value", "value")]);
            var destination = Path.Combine(folder.FullName, "out", "same.txt");
            Verify(WorkflowRunner.Preview(graph, folder.FullName, folder.FullName));
            Assert.False(File.Exists(destination));
            Verify(WorkflowRunner.Run(graph, folder.FullName, folder.FullName));
            Assert.Equal("early", File.ReadAllText(destination));

            void Verify(IReadOnlyDictionary<int, NodeResult> results)
            {
                Assert.Equal(1, results[6].Effect!.Succeeded);
                Assert.Equal(0, results[2].Effect!.Succeeded);
                Assert.Equal("true", results[8].Scalar);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void ScalarFanInRespectsQueuePriorityWithoutChangingOperandsOrActivation(bool execute, bool earlyArmActive)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { "middle", "late", "early" })
                File.WriteAllText(Path.Combine(folder.CreateSubdirectory(name).FullName, "same.txt"), name);
            var graph = new GraphData([
                Node("goto", "middle"), Node("run-queue", "0"), Node("copy", "out"),
                Node("goto", "late"), Node("run-queue", "+10"), Node("copy", "out"), new("count-files", 0, 0, new()),
                Node("goto", "early"), Node("run-queue", "-10"),
                new("branch", 0, 0, new() { ["condition"] = earlyArmActive ? "true" : "false" }),
                Node("copy", "out"), new("count-files", 0, 0, new()),
                new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA < InputB" })
            ], [Files(0, 1), Files(1, 2), Files(3, 4), Files(4, 5), Files(5, 6), Files(7, 8), Files(8, 9),
                new(9, 10, "true", "files"), Files(10, 11), new(6, 12, "value", "value"), new(11, 12, "value", "right")]);
            var results = execute ? WorkflowRunner.Run(graph, folder.FullName, folder.FullName)
                : WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);

            var destination = Path.Combine(folder.FullName, "out", "same.txt");
            if (execute)
                Assert.Equal(earlyArmActive ? "early" : "middle", File.ReadAllText(destination));
            else
                Assert.False(File.Exists(destination));
            Assert.Equal(earlyArmActive ? 0 : 1, results[2].Effect!.Succeeded);
            Assert.Equal(!earlyArmActive, results[12].IsInactive);
            if (earlyArmActive)
            {
                Assert.Equal(1, results[10].Effect!.Succeeded);
                Assert.Equal(0, results[5].Effect!.Succeeded);
                Assert.Equal("true", results[12].Scalar);
            }
            else
            {
                Assert.False(results.ContainsKey(5));
                Assert.Null(results.GetValueOrDefault(10)?.Effect);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void BranchFalseAndReconvergenceDoNotRefreshAStaleSelection()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var original = Path.Combine(folder.FullName, "001.txt");
            var other = Path.Combine(folder.FullName, "x.txt");
            File.WriteAllText(original, "first");
            File.WriteAllText(other, "second");
            var graph = new GraphData([
                Node("goto", "."), Rename("^.+$", "{###}"), Node("run-queue", "-1"),
                new("branch", 0, 0, new() { ["condition"] = "false" }),
                new("file-set-operations", 0, 0, new()), new("remove", 0, 0, new())
            ], [Files(0, 1), Files(1, 2), Files(0, 3), new(3, 4, "true", "files"),
                new(3, 4, "false", "files-b"), Files(4, 5)]);

            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.Equal(0, preview[5].Effect!.Succeeded);
            Assert.Equal("first", File.ReadAllText(original));
            Assert.Equal("second", File.ReadAllText(other));
            Assert.False(File.Exists(Path.Combine(folder.FullName, "000.txt")));

            var run = WorkflowRunner.Run(graph, folder.FullName, folder.FullName);
            Assert.Equal(0, run[5].Effect!.Succeeded);
            Assert.Contains(run[5].Effect!.Diagnostics, diagnostic => diagnostic.Path == original && diagnostic.Reason.Contains("already changed"));
            Assert.Equal("first", File.ReadAllText(Path.Combine(folder.FullName, "000.txt")));
            Assert.Equal("second", File.ReadAllText(original));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void QueueDoesNotMakeAReplacementFileCurrentInACachedSelection()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-queue-replacement-");
        try
        {
            var first = Path.Combine(folder.FullName, "000.txt");
            var reused = Path.Combine(folder.FullName, "001.txt");
            var second = Path.Combine(folder.FullName, "x.txt");
            File.WriteAllText(reused, "first");
            File.WriteAllText(second, "second");
            var graph = new GraphData([
                Node("goto", "."), Rename("^.+$", "{###}"), Node("run-queue", "-1"),
                Node("run-queue", "1"), Rename("^.+$", "wrong-{###}"),
            ], [Files(0, 1), Files(1, 2), Files(0, 3), Files(3, 4)]);
            graph.Validate();

            Verify(WorkflowRunner.Preview(graph, folder.FullName, folder.FullName));
            Assert.Equal("first", File.ReadAllText(reused));
            Assert.Equal("second", File.ReadAllText(second));
            Assert.False(File.Exists(first));
            Verify(WorkflowRunner.Run(graph, folder.FullName, folder.FullName));
            Assert.Equal(new[] { first, reused }, Directory.GetFiles(folder.FullName).Order(StringComparer.Ordinal));
            Assert.Equal("first", File.ReadAllText(first));
            Assert.Equal("second", File.ReadAllText(reused));

            void Verify(IReadOnlyDictionary<int, NodeResult> results)
            {
                Assert.Equal(new[] { first, reused }, results[1].Files);
                Assert.Empty(results[4].Files);
                Assert.Collection(results[4].Effect!.Diagnostics,
                    diagnostic => Assert.Equal(new NodeDiagnostic(reused, "The selected file was already renamed by an earlier node.", false), diagnostic),
                    diagnostic => Assert.Equal(new NodeDiagnostic(second, "The selected file was already renamed by an earlier node.", false), diagnostic));
                Assert.Equal(new[] { reused, second }, results[3].Files);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void DeferredPreviewLeavesTheCachedSelectionIntactAtTheQueue()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-queue-deferred-");
        try
        {
            var original = Path.Combine(folder.FullName, "a.txt");
            File.WriteAllText(original, "first");
            var graph = new GraphData([
                Node("goto", "."), Rename("^a$", "moved"), Node("run-queue", "-1"),
                Node("goto", "."), Node("copy", "output"), Node("run-queue", "0"),
                Node("run-queue", "1"), Rename("^.+$", "item-{###}"),
            ], [Files(0, 1), Files(1, 2), Files(3, 4), Files(4, 5), Files(0, 6), Files(6, 7)]);
            graph.Validate();

            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.True(preview[4].PreviewDeferred);
            Assert.Equal(original, Assert.Single(preview[6].Files));
            Assert.Null(preview[6].Error);
            Assert.True(preview[7].PreviewDeferred);
            Assert.Equal(original, Assert.Single(Directory.GetFiles(folder.FullName)));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void CreateFolderCannotPlanOverAFileFromAnEarlierDeferredCopy()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var source = folder.CreateSubdirectory("in").FullName;
            File.WriteAllText(Path.Combine(source, "a.txt"), "original");
            var graph = new GraphData([Node("goto", "in"), Rename("^a$", "moved"), Node("run-queue", "-1"),
                Node("goto", "in"), Node("copy", "out"), Node("run-queue", "0"), Node("create-folder", "out/moved.txt")],
                [Files(0, 1), Files(1, 2), Files(3, 4), Files(4, 5)]);
            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.True(preview[4].PreviewDeferred);
            Assert.True(preview[6].PreviewDeferred);
            Assert.Null(preview[6].Scalar);
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "out")));
            var run = WorkflowRunner.Run(graph, folder.FullName, folder.FullName);
            Assert.Contains("A file occupies", run[6].Error);
            Assert.Equal("original", File.ReadAllText(Path.Combine(folder.FullName, "out", "moved.txt")));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void StandaloneQueueReportsMissingInputWithoutReadingTheDefaultFolder()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-queue-standalone-");
        try
        {
            var graph = new GraphData([Node("run-queue", "not an integer")], []);
            foreach (var result in new[]
            {
                WorkflowRunner.Preview(graph, Path.Combine(folder.FullName, "missing"), folder.FullName)[0],
                WorkflowRunner.Run(graph, Path.Combine(folder.FullName, "missing"), folder.FullName)[0],
            })
            {
                Assert.Equal("Connect a file selection to Run Queue.", result.Error);
                Assert.Empty(result.Files);
                Assert.Null(result.Effect);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void QueueAtTheEndOfADeepBranchPlansIteratively()
    {
        const int depth = 50_000;
        var folder = Directory.CreateTempSubdirectory("nodedir-queue-deep-");
        try
        {
            folder.CreateSubdirectory("empty");
            var graph = new GraphData([
                Node("run-queue", "-2147483648"),
                .. Enumerable.Repeat(Node("filter-by-extension", ".txt"), depth),
                Node("goto", "empty"),
            ], Enumerable.Range(0, depth + 1).Select(i => Files(i + 1, i)).ToArray());

            var results = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.Equal(depth + 2, results.Count);
            Assert.All(results.Values, result => Assert.Null(result.Error));
            Assert.Empty(results[0].Files);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static int[] EffectOrder(IReadOnlyDictionary<int, NodeResult> results) =>
        results.Where(pair => pair.Value.Effect is not null).Select(pair => pair.Key).ToArray();

    private static SavedNode Node(string kind, string value) => new(kind, 0, 0, new() { ["value"] = value });
    private static SavedNode Rename(string pattern, string replacement) => new("rename", 0, 0,
        new() { ["value"] = pattern, ["replacement"] = replacement });
    private static SavedLink Files(int from, int to) => new(from, to, NodeDefinition.FilesPort, NodeDefinition.FilesPort);
}
