using System.Collections;
using System.Reflection;
using System.Threading.Channels;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class WatchWorkflowTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("nodedir-watch-").FullName;

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task WatchMixedFanInRespectsQueuePriority(int pollSeconds)
    {
        var graph = RunQueueTests.MixedFanInFixture(_root, watch: true);
        graph.Nodes[0].Parameters["new-files-only"] = "true"; // No startup batch; use the selected arrival transport.
        var destination = PathFor("out/same.txt");
        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "");
        Assert.False(File.Exists(destination));

        var arrival = PathFor("late/same.txt");
        var staged = PathFor("staged.txt");
        File.Move(arrival, staged);
        var batches = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var watch = WatchWorkflow.RunAsync(graph, _root, _root, () => File.Move(staged, arrival),
            (results, _) => batches.Writer.TryWrite(results), stop.Token, pollSeconds: pollSeconds);
        try
        {
            var batch = await batches.Reader.ReadAsync(stop.Token);
            Assert.Equal(arrival, Assert.Single(batch[0].Files));
            Assert.Equal("early"u8.ToArray(), File.ReadAllBytes(destination));
            Assert.Equal("late"u8.ToArray(), File.ReadAllBytes(arrival));
            Assert.Equal(destination, Assert.Single(Directory.GetFiles(PathFor("out"))));
            RunQueueTests.AssertMixedFanIn(preview);
            RunQueueTests.AssertMixedFanIn(batch);
        }
        finally { await Stop(stop, watch); }
    }

    [Theory]
    [InlineData(null, true)] // Eager Preview and Run are the ordering control.
    [InlineData(-1, true)]
    [InlineData(1, true)]
    [InlineData(null, false)]
    [InlineData(-1, false)]
    [InlineData(1, false)]
    public async Task EarlyValueSupplierDoesNotAdvanceLaterFilesAtWatchFanIn(int? pollSeconds, bool explicitLateQueue)
    {
        foreach (var folder in new[] { "inbox", "static", "count-source" })
            Directory.CreateDirectory(PathFor(folder));
        var arrival = PathFor("inbox/same.txt");
        var staged = PathFor("staged.txt");
        var destination = PathFor("out/same.txt");
        File.WriteAllText(arrival, "late");
        File.WriteAllText(PathFor("static/same.txt"), "medium");
        File.WriteAllText(PathFor("count-source/counted.txt"), "early");
        var graph = new GraphData([
            Node(pollSeconds is null ? "goto" : "watch-folder", "inbox"), Node("run-queue", "+10"), Node("copy", "out"),
            Node("goto", "count-source"), Node("run-queue", "-10"), Node("copy", "count-out"), new("count-files", 0, 0, new()),
            CountAttribute(), Node("run-queue", "0"), Node("copy", "out"), Node("goto", "static"),
            new("count-files", 0, 0, new()), CountAttribute()
        ], [.. (explicitLateQueue ? new[] { Files(0, 1), Files(1, 2) } : new[] { Files(0, 2) }),
            Files(3, 4), Files(4, 5), Files(5, 6), Files(2, 7), new(6, 7, "value", "value"),
            Files(10, 8), Files(8, 9), Files(0, 11), Files(9, 12), new(11, 12, "value", "value") ]);
        if (pollSeconds is not null)
            graph.Nodes[0].Parameters["new-files-only"] = "true";

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "");
        Assert.False(Directory.Exists(PathFor("out")));
        Assert.False(Directory.Exists(PathFor("count-out")));
        IReadOnlyDictionary<int, NodeResult> run;
        if (pollSeconds is null)
            run = WorkflowRunner.Run(graph, _root, _root);
        else
        {
            File.Move(arrival, staged);
            var batches = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var watch = WatchWorkflow.RunAsync(graph, _root, _root, () => File.Move(staged, arrival),
                (results, _) => batches.Writer.TryWrite(results), stop.Token, pollSeconds: pollSeconds.Value);
            try { run = await batches.Reader.ReadAsync(stop.Token); }
            finally { await Stop(stop, watch); }
        }

        Assert.Equal(arrival, Assert.Single(run[0].Files));
        Assert.Equal("medium"u8.ToArray(), File.ReadAllBytes(destination));
        Assert.Equal("early"u8.ToArray(), File.ReadAllBytes(PathFor("count-out/counted.txt")));
        Assert.Equal("late"u8.ToArray(), File.ReadAllBytes(arrival));
        foreach (var results in new[] { preview, run })
        {
            Assert.Equal(new[] { 5, 9, 2 }, results.Where(pair => pair.Value.Effect is not null).Select(pair => pair.Key));
            Assert.Equal(0, results[2].Effect?.Succeeded);
            Assert.Equal(1, results[5].Effect?.Succeeded);
            Assert.Equal("1", results[6].Scalar);
            Assert.Equal(1, results[9].Effect?.Succeeded);
        }

        static SavedLink Files(int from, int to) => new(from, to, "files", "files");
        static SavedNode CountAttribute() => new("set-attribute", 0, 0, new() { ["attribute"] = "Count", ["type"] = "Number", ["value"] = "0" });
    }

    [Fact]
    public async Task SavedWatchResolvesItsFolderThroughAPromotedTemplateAndStartupWire()
    {
        var input = Directory.CreateDirectory(PathFor("input"));
        var file = Path.Combine(input.FullName, "first.txt");
        File.WriteAllText(file, "initial");
        var provider = new SavedNode("subnet", 0, 0, new() { ["folder"] = "{Location}", ["location"] = "dormant" },
            Name: "Folder with a fallback template", Network: new([
                new("input", 0, 0, new(), Port: new("folder", "Folder", PortType.String,
                    new("folder", "Folder", PortType.String, "", IsFolder: true))),
                new("input", 0, 0, new(), Port: new("location", "Location", PortType.String,
                    new("location", "Location", PortType.String, ""))),
                new("output", 0, 0, new(), Port: new("result", "Result", PortType.String))], [new(0, 2, "port", "port")]));
        var graph = new GraphData([Node("variable", input.FullName), provider, Node("watch-folder", "dormant")],
            [new(0, 1, "value", "location"), new(1, 2, "result", "value")]);
        var path = PathFor("recipe.ndir");
        ProjectFile.Save(path, graph, new(), _root);
        graph = ProjectFile.Load(path).Graph;
        Assert.Equal("{Location}", graph.Nodes[1].Parameters["folder"]);
        Assert.Equal(file, Assert.Single(WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "")[2].Files));
        var batches = Channel.CreateUnbounded<NodeResult>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var watch = WatchWorkflow.RunAsync(graph, _root, _root, () => { },
            (results, _) => batches.Writer.TryWrite(results[2]), stop.Token);
        try { Assert.Equal(file, Assert.Single((await batches.Reader.ReadAsync(stop.Token)).Files)); }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);
        }
    }

    [Fact]
    public async Task OpenWithWatchUsesTheApprovedApplicationForStartupAndArrivals()
    {
        Directory.CreateDirectory(PathFor("input"));
        var initial = PathFor("input/a.txt");
        var arrival = PathFor("input/b.txt");
        var application = PathFor("Viewer.exe");
        File.WriteAllText(initial, "initial");
        File.WriteAllText(application, "fixture, not executable");
        var graph = new GraphData([Node("watch-folder", "input"),
            new("open-with", 0, 0, new() { ["application"] = application })], [new(0, 1, "files", "files")]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var armed = false;
        var denial = await Assert.ThrowsAsync<InvalidOperationException>(() => WatchWorkflow.RunAsync(graph, _root, _root,
            () => armed = true, (_, _) => { }, stop.Token));
        Assert.Contains(application, denial.Message);
        Assert.False(armed);

        var batches = Channel.CreateUnbounded<NodeResult>();
        var launch = Channel.CreateUnbounded<string>();
        var permission = new OpenWithAuthorization([application], start =>
        {
            Assert.Equal(application, start.FileName);
            launch.Writer.TryWrite(Assert.Single(start.ArgumentList));
        });
        var watch = WatchWorkflow.RunAsync(graph, _root, _root, () => armed = true,
            (results, _) => batches.Writer.TryWrite(results[1]), stop.Token, openWith: permission);
        try
        {
            Assert.Equal([initial], (await batches.Reader.ReadAsync(stop.Token)).Files);
            Assert.True(armed);
            Assert.Equal(initial, await launch.Reader.ReadAsync(stop.Token));
            File.WriteAllText(arrival, "arrival");
            Assert.Equal([initial, arrival], (await batches.Reader.ReadAsync(stop.Token)).Files);
            Assert.Equal(initial, await launch.Reader.ReadAsync(stop.Token));
            Assert.Equal(arrival, await launch.Reader.ReadAsync(stop.Token));
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);
        }
    }

    [Fact]
    public async Task OpenWithWatchCachesEachResolvedApplicationDecisionAcrossBatches()
    {
        Directory.CreateDirectory(PathFor("input"));
        var initial = PathFor("input/a.txt");
        var arrival = PathFor("input/b.txt");
        var approved = PathFor("Approved Viewer.exe");
        var denied = PathFor("Denied Viewer.exe");
        foreach (var path in new[] { initial, approved, denied })
            File.WriteAllText(path, "fixture");
        var open = new SavedNode("open-with", 0, 0, new() { ["application"] = "invalid stale literal" });
        var graph = new GraphData([Node("watch-folder", "input"), Node("variable", approved), Node("variable", denied), open, open],
            [new(0, 3, "files", "files"), new(0, 4, "files", "files"), new(1, 3, "value", "application"), new(2, 4, "value", "application")]);
        var decisions = new List<string>();
        var launches = new List<(string Application, string Document)>();
        var permission = new OpenWithAuthorization([], start => launches.Add((start.FileName, Assert.Single(start.ArgumentList))),
            (application, _) => { decisions.Add(application); return application == approved; });
        var batches = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var watch = WatchWorkflow.RunAsync(graph, _root, _root, () => { }, (results, _) => batches.Writer.TryWrite(results),
            stop.Token, openWith: permission);
        try
        {
            var startup = await batches.Reader.ReadAsync(stop.Token);
            Assert.Equal([initial], startup[3].Files);
            Assert.Contains(denied, startup[4].Error);
            File.WriteAllText(arrival, "arrival");
            var next = await batches.Reader.ReadAsync(stop.Token);
            Assert.Equal([initial, arrival], next[3].Files);
            Assert.Contains(denied, next[4].Error);
            Assert.Equal(new[] { approved, denied }, decisions.Order());
            Assert.Equal([(approved, initial), (approved, initial), (approved, arrival)], launches);
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);
        }
    }

    [Fact]
    public void OpenWithWatchRetriesUnavailableConsentInTheNextBatch()
    {
        var input = Directory.CreateDirectory(PathFor("input")).FullName;
        var first = PathFor("input/first.txt");
        var second = PathFor("input/second.txt");
        var application = PathFor("Viewer.exe");
        foreach (var path in new[] { first, second, application })
            File.WriteAllText(path, "fixture");
        var graph = new GraphData([Node("watch-folder", "input"), Node("variable", application),
            new("open-with", 0, 0, new() { ["application"] = "" })],
            [new(0, 2, "files", "files"), new(1, 2, "value", "application")]);
        var launches = new List<string>();
        var requests = 0;
        var permission = new OpenWithAuthorization([], start => launches.Add(Assert.Single(start.ArgumentList)),
            (_, _) => ++requests == 1 ? null : true);

        Assert.Contains("requires explicit approval", RunBatch(first).Error);
        Assert.Empty(launches);
        Assert.Equal([second], RunBatch(second).Files);
        Assert.Equal([second], launches);
        Assert.Equal(2, requests);

        NodeResult RunBatch(string document) => new WorkflowEvaluation(_root, _root, true, default,
            watch: new WatchRun(0, new NodeResult([document]).WithFileRoot(input), [input]), openWith: permission).Evaluate(graph)[2];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WatchProtectsExactMonitoredDirectoriesButAllowsOrdinaryChildOutputs(bool execute)
    {
        var input = Directory.CreateDirectory(PathFor("input")).FullName;
        var nested = Directory.CreateDirectory(PathFor("input/monitored")).FullName;
        var sorted = PathFor("input/sorted");
        var original = PathFor("input/original.txt");
        File.WriteAllText(original, "original");
        var graph = new GraphData([Node("watch-folder", "input"), Node("watch-folder", "input/monitored"),
            Node("create-folder", "input/sorted"), Node("copy", ""), Node("copy", "input/monitored"),
            Node("create-folder", "input/monitored"), Node("copy", ""), Node("copy", "input")],
            [new(0, 3, "files", "files"), new(2, 3, "value", "value"), new(0, 4, "files", "files"),
                new(0, 6, "files", "files"), new(5, 6, "value", "value"), new(0, 7, "files", "files")]);

        var results = execute
            ? new WorkflowEvaluation(_root, _root, true, default,
                watch: new WatchRun(0, new NodeResult([original]).WithFileRoot(input), [input, nested])).Evaluate(graph)
            : WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "");

        Assert.Null(results[2].Error);
        Assert.Equal(Path.Combine(sorted, "original.txt"), Assert.Single(results[3].Files));
        Assert.Contains("watched folder", results[4].Error);
        Assert.Contains("watched folder", results[5].Error);
        Assert.Contains("watched folder", results[7].Error);
        Assert.Empty(Directory.EnumerateFiles(nested));
        Assert.Equal(execute, Directory.Exists(sorted));
        if (execute)
            Assert.Equal("original", File.ReadAllText(Path.Combine(sorted, "original.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreserveRelativePathsChecksTheActualFileParent(bool execute)
    {
        var source = Directory.CreateDirectory(PathFor("source")).FullName;
        var sourceMonitored = Directory.CreateDirectory(PathFor("source/monitored")).FullName;
        var sourceOrdinary = Directory.CreateDirectory(PathFor("source/ordinary")).FullName;
        var monitored = Directory.CreateDirectory(PathFor("out/monitored")).FullName;
        var ordinary = Directory.CreateDirectory(PathFor("out/ordinary")).FullName;
        var direct = Path.Combine(source, "direct.txt");
        var forbidden = Path.Combine(sourceMonitored, "blocked.txt");
        var allowed = Path.Combine(sourceOrdinary, "new.txt");
        var occupied = Path.Combine(sourceOrdinary, "occupied.txt");
        foreach (var file in new[] { direct, forbidden, allowed, occupied })
            File.WriteAllText(file, "source");
        File.WriteAllText(Path.Combine(ordinary, "occupied.txt"), "existing");
        var watch = new WatchRun(0, NodeResult.Inactive, [PathFor("out"), monitored]);

        var result = FileCopy.Process([direct, forbidden, allowed, occupied], "out", execute ? null : new(), default,
            isCurrent: null, pathBase: _root, preserveRelativePaths: true, sourceRoots: [source, source, source, source],
            checkWatchDestination: watch.CheckDestination);

        Assert.Equal(Path.Combine(ordinary, "new.txt"), Assert.Single(result.Files));
        Assert.Collection(result.Notices,
            denied => { Assert.False(denied.Skipped); Assert.Contains("watched folder", denied.Reason); },
            denied => { Assert.False(denied.Skipped); Assert.Contains("watched folder", denied.Reason); },
            collision => Assert.True(collision.Skipped));
        Assert.Empty(Directory.EnumerateFiles(PathFor("out")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(monitored));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(ordinary, "occupied.txt")));
        Assert.Equal(execute, File.Exists(Path.Combine(ordinary, "new.txt")));
    }

    [Fact]
    public void WatchSchedulesItsEffectOnlyLoopButNotAnIndependentLoop()
    {
        var input = Directory.CreateDirectory(PathFor("input")).FullName;
        var file = PathFor("input/file.txt");
        File.WriteAllText(file, "input");
        var watchedLoop = Guid.NewGuid();
        var staticLoop = Guid.NewGuid();
        var graph = new GraphData([Node("watch-folder", "input"),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Target", ["type"] = "String", ["value"] = "input/sorted" }),
            new("read-attribute", 0, 0, new() { ["attribute"] = "Target", ["type"] = "String" }),
            new("attribute-to-value", 0, 0, new()),
            new("for-loop-in", 0, 0, new(), LoopId: watchedLoop), new("for-loop-metadata", 0, 0, new(), LoopId: watchedLoop),
            new("for-loop-out", 0, 0, new(), LoopId: watchedLoop), Node("create-folder", ""),
            new("for-loop-in", 0, 0, new() { ["value"] = "independent" }, LoopId: staticLoop),
            new("for-loop-metadata", 0, 0, new(), LoopId: staticLoop), new("for-loop-out", 0, 0, new(), LoopId: staticLoop),
            Node("create-folder", "")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "attribute", "input"),
                new(3, 4, "value", "value"), new(4, 7, "item", "value"), new(8, 11, "item", "value")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "");
        Assert.Equal(PathFor("input/sorted"), preview[7].Scalar);
        Assert.Equal(PathFor("independent"), preview[11].Scalar);
        Assert.False(Directory.Exists(PathFor("input/sorted")));

        var run = new WorkflowEvaluation(_root, _root, true, default,
            watch: new WatchRun(0, new NodeResult([file]).WithFileRoot(input), [input])).Evaluate(graph);
        Assert.Equal(preview[7].Scalar, run[7].Scalar);
        Assert.True(Directory.Exists(PathFor("input/sorted")));
        Assert.False(Directory.Exists(PathFor("independent")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WatchLoopRunsBodyCopyOnlyThroughSelectedDefault(bool enabled)
    {
        var inbox = Directory.CreateDirectory(PathFor("inbox")).FullName;
        Directory.CreateDirectory(PathFor("source"));
        var arrival = PathFor("inbox/arrival.txt");
        File.WriteAllText(arrival, "arrived");
        File.WriteAllText(PathFor("source/static.txt"), "fixture");
        var loop = Guid.NewGuid();
        var graph = new GraphData([
            Node("watch-folder", "inbox"),
            new("for-each-in", 0, 0, new(), LoopId: loop),
            new("for-each-metadata", 0, 0, new(), LoopId: loop),
            new("for-each-out", 0, 0, new(), LoopId: loop),
            Node("copy", "direct"), SelectedArrivalCount(enabled),
            new("build-string", 0, 0, new() { ["value"] = "via-default-$([InputA])", ["input-a"] = "0", ["input-a-type"] = "Number" }),
            Node("goto", "source"), Node("copy", "unused")],
            [new(0, 1, "files", "items"), new(1, 3, "item", "result"), new(1, 4, "item", "files"),
                new(1, 5, "item", "arrival"), new(5, 6, "result", "input-a"),
                new(6, 8, "value", "value"), new(7, 8, "files", "files")]);
        graph.Validate();

        var run = EvaluateArrival(graph, 0, arrival, inbox);
        Assert.Equal(arrival, Assert.Single(run[3].Files));
        Assert.Equal("arrived", File.ReadAllText(PathFor("direct/arrival.txt")));
        Assert.False(File.Exists(PathFor("via-default-17/static.txt")),
            "The loop body copied a static selection through a disabled arrival edge.");
        Assert.Equal(enabled, run.ContainsKey(8));
        if (enabled)
            Assert.Equal("fixture", File.ReadAllText(PathFor("via-default-1/static.txt")));
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "sample.txt")]
    [InlineData(true, "")]
    public void WatchLoopPreviewAndRunAgreeOnTheWinningCopy(bool enabled, string samples)
    {
        var inbox = Directory.CreateDirectory(PathFor("inbox")).FullName;
        Directory.CreateDirectory(PathFor("source"));
        var arrival = PathFor("inbox/arrival.txt");
        File.WriteAllText(arrival, "arrived");
        File.WriteAllText(PathFor("source/arrival.txt"), "fixture");
        var loop = Guid.NewGuid();
        var folder = enabled ? "shared-1" : "shared-17";
        var graph = new GraphData([
            Node("watch-folder", "inbox"),
            new("for-each-in", 0, 0, new(), LoopId: loop),
            new("for-each-metadata", 0, 0, new(), LoopId: loop),
            new("for-each-out", 0, 0, new(), LoopId: loop),
            Node("copy", "unused"), SelectedArrivalCount(enabled),
            new("build-string", 0, 0, new() { ["value"] = "shared-$([InputA])", ["input-a"] = "0", ["input-a-type"] = "Number" }),
            Node("goto", "source"), Node("copy", folder)],
            [new(0, 1, "files", "items"), new(1, 3, "item", "result"), new(1, 8, "item", "files"),
                new(1, 5, "item", "arrival"), new(5, 6, "result", "input-a"),
                new(6, 4, "value", "value"), new(7, 4, "files", "files")]);
        var destination = PathFor($"{folder}/arrival.txt");
        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: samples);
        Assert.False(Directory.Exists(PathFor(folder)));
        var run = EvaluateArrival(graph, 0, arrival, inbox);

        Assert.Equal(enabled ? "fixture" : "arrived", File.ReadAllText(destination));
        var winner = enabled ? 4 : 8;
        Assert.Equal(destination, Assert.Single(preview[winner].Files));
        Assert.True(preview[winner].IsFilePlannedAt(0));
        Assert.Equal(preview[winner].Files, run[winner].Files);
        foreach (var results in new[] { preview, run })
            if (enabled)
                Assert.Empty(results[8].Files);
            else
                Assert.False(results.ContainsKey(4));
        if (samples.Length > 0)
        {
            var sampleCopy = preview[3].Iterations[0].Nodes[8];
            Assert.Equal(PathFor($"{folder}/sample.txt"), Assert.Single(sampleCopy.Files));
            Assert.True(sampleCopy.IsPlaceholderAt(0));
        }
    }

    private static SavedNode SelectedArrivalCount(bool enabled) => new(GraphPorts.Subnet, 0, 0,
        new() { ["count"] = "17" }, Name: "Selected arrival count", Network: new([
            new(GraphPorts.Input, 0, 0, new(), Port: new("arrival", "Arrival", PortType.Files)),
            new("count-files", 0, 0, new()),
            new(GraphPorts.Input, 0, 0, new() { ["set-default"] = "true" },
                Port: new("count", "Count", PortType.Number, new("count", "Count", PortType.Number, "17"))),
            new("variable", 0, 0, new() { ["value"] = enabled ? "true" : "false" }, PortType.Boolean),
            new(GraphPorts.Output, 0, 0, new(), Port: new("result", "Result", PortType.Number))],
            [new(0, 1, "port", "files"), new(1, 2, "value", "default-value"),
                new(3, 2, "value", "set-default"), new(2, 4, "port", "port")]));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WatchDoesNotRunDisconnectedSubnetEffects(bool throughLoop)
    {
        var input = Directory.CreateDirectory(PathFor("input")).FullName;
        var file = PathFor("input/file.txt");
        File.WriteAllText(file, "input");
        var subnet = new SavedNode(GraphPorts.Subnet, 0, 0, new(), Name: "Pass through", Network: new(
            [new(GraphPorts.Input, 0, 0, new(), Port: new("source", "Source", PortType.Files)),
                new(GraphPorts.Output, 0, 0, new(), Port: new("result", "Result", PortType.Files)),
                Node("create-folder", "unrelated")],
            [new(0, 1, GraphPorts.Boundary, GraphPorts.Boundary)]));
        var loop = Guid.NewGuid();
        SavedNode[] nodes = [Node("watch-folder", "input"), subnet, Node("copy", "output")];
        var graph = throughLoop ? new GraphData([.. nodes,
            new("for-each-in", 0, 0, new(), LoopId: loop), new("for-each-metadata", 0, 0, new(), LoopId: loop),
            new("for-each-out", 0, 0, new(), LoopId: loop)],
            [new(0, 3, "files", "items"), new(3, 1, "item", "source"), new(1, 5, "result", "result"),
                new(3, 2, "item", "files")])
            : new GraphData(nodes, [new(0, 1, "files", "source"), new(0, 2, "files", "files")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "");
        var destination = PathFor("output/file.txt");
        Assert.Equal(destination, Assert.Single(preview[2].Files));
        Assert.False(Directory.Exists(PathFor("output")));
        var run = EvaluateArrival(graph, 0, file, input);
        Assert.Equal(destination, Assert.Single(run[2].Files));
        Assert.Equal("input", File.ReadAllText(destination));
        Assert.Equal(file, Assert.Single(run[throughLoop ? 5 : 1].Files));
        Assert.False(Directory.Exists(PathFor("unrelated")));
        Assert.False(preview[1].Children!.ContainsKey(2));
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "  ")]
    [InlineData(true, "")]
    [InlineData(true, "  ")]
    public async Task BlankWatchPathFailsBeforeMonitoring(bool wired, string blank)
    {
        Directory.CreateDirectory(PathFor("input"));
        var graph = new GraphData([Node("watch-folder", wired ? "input" : blank), Node("variable", blank)],
            wired ? [new(1, 0, "value", "value")] : []);
        Assert.Contains("Enter a folder path for Watch Folder.", WorkflowRunner.Preview(graph, _root, _root)[0].Error);
        var started = false;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<IOException>(() => WatchWorkflow.RunAsync(graph, _root, _root,
            () => started = true, (_, _) => Assert.Fail("An invalid watch must not run."), stop.Token));
        Assert.Contains("Enter a folder path for Watch Folder.", error.Message);
        Assert.False(started);
    }

    [Fact]
    public async Task AnInvalidSecondWatchPreventsTheFirstWatchFromRunningAtStartup()
    {
        Directory.CreateDirectory(PathFor("input"));
        File.WriteAllText(PathFor("input/existing.txt"), "must not copy");
        var graph = new GraphData([Node("watch-folder", "input"), Node("copy", "output"), Node("watch-folder", " ")],
            [new(0, 1, "files", "files")]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<IOException>(() => WatchWorkflow.RunAsync(graph, _root, _root,
            () => Assert.Fail("All paths must validate before monitoring."), (_, _) => Assert.Fail("An invalid session must not run."), stop.Token));
        Assert.Contains("Enter a folder path for Watch Folder.", error.Message);
        Assert.False(Directory.Exists(PathFor("output")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WatchUsesWiredNewFilesOnlyInsteadOfOppositeLiteral(bool onlyNew, bool processExisting)
    {
        Directory.CreateDirectory(PathFor("inbox"));
        var existing = PathFor("inbox/existing.txt");
        var first = PathFor("inbox/first.txt");
        var second = PathFor("inbox/second.txt");
        File.WriteAllText(existing, "existing");
        var watch = Node("watch-folder", "inbox");
        watch.Parameters["new-files-only"] = onlyNew ? "false" : "true";
        if (processExisting) watch.Parameters["process-existing-files"] = "true";
        var graph = new GraphData([watch,
            new("variable", 0, 0, new() { ["value"] = onlyNew ? "true" : "false" }, PortType.Boolean)],
            [new(1, 0, "value", "new-files-only")]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        var started = false;
        var session = WatchWorkflow.RunAsync(graph, _root, _root, () => started = true,
            (results, _) => runs.Writer.TryWrite(results), stop.Token);
        try
        {
            if (session.IsCompleted) await session;
            Assert.True(started);
            if (!onlyNew || processExisting)
                Assert.Equal(new[] { existing }, (await runs.Reader.ReadAsync(stop.Token))[0].Files);
            File.WriteAllText(first, "first");
            Assert.Equal(onlyNew ? new[] { first } : new[] { existing, first },
                (await runs.Reader.ReadAsync(stop.Token))[0].Files);
            File.WriteAllText(second, "second");
            Assert.Equal(onlyNew ? new[] { second } : new[] { existing, first, second },
                (await runs.Reader.ReadAsync(stop.Token))[0].Files);
        }
        finally { if (started) await Stop(stop, session); }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task ArrivalBeforeInitialSelectionIsNotDeliveredAgain(int pollSeconds)
    {
        Directory.CreateDirectory(PathFor("inbox"));
        var first = PathFor("inbox/first.txt");
        var later = PathFor("inbox/later.txt");
        var node = Node("watch-folder", "inbox");
        node.Parameters["new-files-only"] = "true";
        node.Parameters["process-existing-files"] = "true";
        var batches = Channel.CreateUnbounded<string[]>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var firstBatch = true;
        var session = WatchWorkflow.RunAsync(new([node], []), _root, _root, () => File.WriteAllText(first, "first"),
            (results, _) =>
            {
                if (firstBatch)
                {
                    firstBatch = false;
                    File.WriteAllText(later, "later");
                }
                batches.Writer.TryWrite(results[0].Files.ToArray());
            }, stop.Token, pollSeconds: pollSeconds);
        try
        {
            Assert.Equal([first], await batches.Reader.ReadAsync(stop.Token));
            Assert.Equal([later], await batches.Reader.ReadAsync(stop.Token));
        }
        finally { await Stop(stop, session); }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task RenameWithOldNameReusedSelectsOnlyTheReplacement(int pollSeconds)
    {
        if (!OperatingSystem.IsWindows()) return; // Rename inference uses Windows file IDs.
        Directory.CreateDirectory(PathFor("inbox"));
        var original = PathFor("inbox/a.txt");
        var backup = PathFor("inbox/z.txt");
        var replacement = PathFor("replacement.txt");
        File.WriteAllText(original, "original");
        File.WriteAllText(replacement, "replacement");
        await AssertFirstNewFileSelection(pollSeconds, original, () =>
        {
            File.Move(original, backup);
            File.Move(replacement, original);
        });
        Assert.Equal("original", File.ReadAllText(backup));
        Assert.Equal("replacement", File.ReadAllText(original));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task ExistingFileEditedAndRenamedBeforeSelectionStillTriggersWatch(int pollSeconds)
    {
        if (!OperatingSystem.IsWindows()) return; // Rename inference uses Windows file IDs.
        Directory.CreateDirectory(PathFor("inbox"));
        var edited = PathFor("inbox/edited.txt");
        var unchanged = PathFor("inbox/unchanged.txt");
        var editedDestination = PathFor("inbox/new-edited.txt");
        var unchangedDestination = PathFor("inbox/new-unchanged.txt");
        File.WriteAllText(edited, "before");
        File.WriteAllText(unchanged, "unchanged");
        await AssertFirstNewFileSelection(pollSeconds, editedDestination, () =>
        {
            File.Move(unchanged, unchangedDestination);
            File.AppendAllText(edited, " after");
            File.Move(edited, editedDestination);
        }, watchChanges: true);
        Assert.Equal("before after", File.ReadAllText(editedDestination));
    }

    private async Task AssertFirstNewFileSelection(int pollSeconds, string expected, Action afterArming, bool watchChanges = false)
    {
        var node = Node("watch-folder", "inbox");
        node.Parameters["new-files-only"] = "true";
        if (watchChanges) node.Parameters["watch-file-changes"] = "true";
        var batches = Channel.CreateUnbounded<string[]>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var session = WatchWorkflow.RunAsync(new([node], []), _root, _root, afterArming,
            (results, _) => batches.Writer.TryWrite(results[0].Files.ToArray()), stop.Token, pollSeconds: pollSeconds);
        try
        {
            if (session.IsCompleted) await session;
            Assert.Equal([expected], await batches.Reader.ReadAsync(stop.Token));
        }
        finally { await Stop(stop, session); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WatchCanTriggerOnAnExistingFileEditedInPlace(bool watchChanges)
    {
        Directory.CreateDirectory(PathFor("inbox"));
        var existing = PathFor("inbox/existing.txt");
        var arrival = PathFor("inbox/arrival.txt");
        File.WriteAllText(existing, "before");
        var watch = Node("watch-folder", "inbox");
        watch.Parameters["new-files-only"] = "true";
        if (watchChanges) watch.Parameters["watch-file-changes"] = "true";
        var graph = new GraphData([watch], []);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        var started = false;
        var session = WatchWorkflow.RunAsync(graph, _root, _root, () => started = true,
            (result, _) => runs.Writer.TryWrite(result), stop.Token);
        try
        {
            if (session.IsCompleted) await session;
            Assert.True(started);
            using (var open = File.Open(existing, FileMode.Append, FileAccess.Write, FileShare.None))
                open.WriteByte((byte)'!');
            if (watchChanges)
                Assert.Equal([existing], (await runs.Reader.ReadAsync(stop.Token))[0].Files);
            File.WriteAllText(arrival, "new arrival");
            Assert.Equal([arrival], (await runs.Reader.ReadAsync(stop.Token))[0].Files);
        }
        finally { if (started) await Stop(stop, session); }
    }

    [Theory]
    [InlineData(false, -1)]
    [InlineData(true, -1)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public async Task FullWatchExcludesALockedPublicationButIncludesAnIndependentReplacement(bool watchChanges, int pollSeconds)
    {
        if (!OperatingSystem.IsWindows()) return;
        var inbox = Directory.CreateDirectory(PathFor("inbox")).FullName;
        var output = PathFor("inbox/output.txt");
        var staged = PathFor("staged.txt");
        var arrival = PathFor("inbox/arrival.txt");
        File.WriteAllText(staged, "tool");
        using var source = new FolderArrivalSource([new(0, inbox, inbox, false, false, watchChanges)], null, pollSeconds);
        Assert.Empty(await NextWatchFiles(source));
        Assert.True(source.PublishStagedFile(staged, output));
        using (File.Open(output, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            File.WriteAllText(arrival, "arrival");
            Assert.Equal([arrival], await NextWatchFiles(source));
        }

        File.Move(output, PathFor("original-output.txt")); // Keep its ID alive so it cannot be reused.
        File.WriteAllText(staged, "tool");
        File.SetLastWriteTimeUtc(staged, File.GetLastWriteTimeUtc(PathFor("original-output.txt")));
        File.Move(staged, output);
        Assert.Equal([arrival, output], await NextWatchFiles(source));
    }

    [Fact]
    public async Task WatchChangesDeliversASameSizeEditWithRestoredLastWriteTime()
    {
        if (!OperatingSystem.IsWindows()) return;
        var inbox = Directory.CreateDirectory(PathFor("inbox")).FullName;
        var file = PathFor("inbox/existing.txt");
        File.WriteAllText(file, "before");
        using var source = new FolderArrivalSource([new(0, inbox, inbox, true, true, true)], null);
        Assert.Equal([file], await NextWatchFiles(source));

        var originalWrite = File.GetLastWriteTimeUtc(file);
        using (var writer = File.Open(file, FileMode.Open, FileAccess.Write, FileShare.None))
            writer.WriteByte((byte)'B');
        File.SetLastWriteTimeUtc(file, originalWrite);
        Assert.Equal("Before", File.ReadAllText(file));
        Assert.Equal(originalWrite, File.GetLastWriteTimeUtc(file));
        Assert.Equal([file], await NextWatchFiles(source));
    }

    [Theory]
    [InlineData(true, -1)]
    [InlineData(false, -1)]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    public async Task WatchChangesDeliversAnExternalEditButNotItsOwnPublication(bool onlyNew, int pollSeconds)
    {
        if (!OperatingSystem.IsWindows()) return;
        var inbox = Directory.CreateDirectory(PathFor("inbox")).FullName;
        var output = PathFor("inbox/output.txt");
        var staged = PathFor("staged.txt");
        var arrival = PathFor("inbox/arrival.txt");
        File.WriteAllText(staged, "tool");
        using var source = new FolderArrivalSource([new(0, inbox, inbox, onlyNew, true, true)], null, pollSeconds);
        Assert.Empty(await NextWatchFiles(source));
        Assert.True(source.PublishStagedFile(staged, output));
        File.WriteAllText(arrival, "arrival");
        Assert.Equal([arrival], await NextWatchFiles(source));

        var originalWrite = File.GetLastWriteTimeUtc(output);
        using (var writer = File.Open(output, FileMode.Open, FileAccess.Write, FileShare.None))
            writer.WriteByte((byte)'T');
        File.SetLastWriteTimeUtc(output, originalWrite);
        Assert.Equal("Tool", File.ReadAllText(output));
        Assert.Equal(originalWrite, File.GetLastWriteTimeUtc(output));
        Assert.Equal(onlyNew ? [output] : new[] { arrival, output }, await NextWatchFiles(source));

        using var silence = new CancellationTokenSource(TimeSpan.FromSeconds(pollSeconds > 0 ? 1.75 : 1.25));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.NextAsync(silence.Token));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(-1, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task WatchCarriesAnObservedPendingArrivalAcrossARename(int pollSeconds, bool reuseName)
    {
        if (!OperatingSystem.IsWindows()) return;
        var original = PathFor("a.txt");
        var renamed = PathFor("b.txt");
        var sentinel = PathFor("c.txt");
        using var source = new FolderArrivalSource([new(0, _root, _root, true, false, false)], null, pollSeconds);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var selection = source.NextAsync(stop.Token);
        using (var writer = File.Open(original, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            writer.WriteByte(42);
            writer.Flush();
            await WaitForWatchObservation(source, original, pollSeconds, stop.Token);
            Assert.False(selection.IsCompleted);
            File.Move(original, renamed);
        }
        if (reuseName)
            File.WriteAllText(original, "replacement");
        File.WriteAllText(sentinel, "sentinel");
        Assert.Equal(reuseName ? [original, renamed, sentinel] : new[] { renamed, sentinel }, (await selection).Files);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    public async Task FullWatchDoesNotReplayAnArrivalIncludedDuringSettling(int pollSeconds)
    {
        if (!OperatingSystem.IsWindows()) return;
        var early = PathFor("early.txt");
        var late = PathFor("late.txt");
        using var source = new FolderArrivalSource([new(0, _root, _root, false, false, false)], null, pollSeconds);
        Assert.Empty(await NextWatchFiles(source));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var selection = source.NextAsync(stop.Token);
        using (var writer = File.Open(early, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            writer.WriteByte(42);
            writer.Flush();
            await WaitForWatchObservation(source, early, pollSeconds, stop.Token);
            Assert.False(selection.IsCompleted);
            File.WriteAllText(late, "late");
        }
        Assert.Equal([early, late], (await selection).Files);

        using var silence = new CancellationTokenSource(TimeSpan.FromSeconds(pollSeconds > 0 ? 4 : 1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.NextAsync(silence.Token));
    }

    [Fact]
    public async Task FullPollingSelectionForgetsFilesDeletedWhileSettling()
    {
        if (!OperatingSystem.IsWindows()) return;
        const int pollSeconds = 3;
        var inbox = Directory.CreateDirectory(PathFor("inbox")).FullName;
        var existing = PathFor("inbox/existing.txt");
        var publication = PathFor("inbox/publication.txt");
        var staged = PathFor("staged.txt");
        var warmup = PathFor("inbox/warmup.txt");
        var pending = PathFor("inbox/pending.txt");
        var sentinel = PathFor("inbox/sentinel.txt");
        File.WriteAllText(existing, "existing");
        File.WriteAllText(staged, "tool");
        using var source = new FolderArrivalSource([new(0, inbox, inbox, false, true, true)], null, pollSeconds);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Assert.Equal([existing], (await source.NextAsync(stop.Token)).Files);
        Assert.True(source.PublishStagedFile(staged, publication));
        File.WriteAllText(warmup, "warmup");
        Assert.Equal([existing, warmup], (await source.NextAsync(stop.Token)).Files);

        var folder = FirstWatchFolderState(source);
        IDictionary State(string property) => (IDictionary)folder.GetType().GetProperty(property)!.GetValue(folder)!;
        var selection = source.NextAsync(stop.Token);
        using (var writer = File.Open(pending, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            writer.WriteByte(42);
            writer.Flush();
            await WaitForWatchObservation(source, pending, pollSeconds, stop.Token);
            Assert.False(selection.IsCompleted);
            Assert.True(State("LastPoll").Contains(existing));
            Assert.True(State("LastPoll").Contains(publication));
            Assert.True(State("Delivered").Contains(existing));
            Assert.True(State("Publications").Contains(publication));
            File.Delete(existing);
            File.Delete(publication);
        }
        Assert.Equal([pending, warmup], (await selection).Files);

        // Require another poll, rather than depending on a quiet timeout to prove it ran.
        File.WriteAllText(sentinel, "sentinel");
        Assert.Equal([pending, sentinel, warmup], (await source.NextAsync(stop.Token)).Files);
        var staleDelivered = State("Delivered").Contains(existing);
        var stalePublication = State("Publications").Contains(publication);
        Assert.False(staleDelivered || stalePublication,
            $"Deleted metadata remained: Delivered={staleDelivered}; Publications={stalePublication}");
    }

    private static object FirstWatchFolderState(FolderArrivalSource source) =>
        ((IList)typeof(FolderArrivalSource).GetField("_folders", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(source)!)[0]!;

    private static async Task WaitForWatchObservation(FolderArrivalSource source, string path, int pollSeconds, CancellationToken token)
    {
        // Synchronize with the real observation, not a guess about when the timer or watcher ran.
        var folder = FirstWatchFolderState(source);
        var property = folder.GetType().GetProperty(pollSeconds > 0 ? "LastPoll" : "Version")!;
        while (!(pollSeconds > 0 ? ((IDictionary)property.GetValue(folder)!).Contains(path) : (long)property.GetValue(folder)! > 0))
            await Task.Delay(5, token);
    }

    private static async Task<string[]> NextWatchFiles(FolderArrivalSource source)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        return (await source.NextAsync(timeout.Token)).Files;
    }

    [Fact]
    public async Task WiredWatchArmsOnlyItsRequestedPureSubnetExport()
    {
        Directory.CreateDirectory(PathFor("literal"));
        Directory.CreateDirectory(PathFor("wired"));
        var path = new SavedNode(GraphPorts.Subnet, 0, 0, new(), Name: "Watch location", Network: new(
            [new("build-path", 0, 0, new() { ["base"] = ".", ["relative"] = "wired" }),
                Node("create-folder", "unrelated"),
                new(GraphPorts.Output, 0, 0, new(), Port: new("path", "Path", PortType.String))],
            [new(0, 2, "value", GraphPorts.Boundary)]));
        var graph = new GraphData([Node("watch-folder", "literal"), Node("copy", "literal/output"), path, Node("copy", "wired")],
            [new(2, 0, "path", "value"), new(0, 1, "files", "files"), new(0, 3, "files", "files")]);
        File.WriteAllText(PathFor("wired/before.txt"), "before");
        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "");
        Assert.Null(preview[0].Error);
        Assert.Equal(PathFor("wired/before.txt"), Assert.Single(preview[0].Files));
        Assert.Equal(PathFor("literal/output/before.txt"), Assert.Single(preview[1].Files));
        Assert.False(Directory.Exists(PathFor("literal/output")));
        Assert.Contains("cannot write into a watched folder", preview[3].Error);
        Assert.False(Directory.Exists(PathFor("wired/output")));

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        var started = false;
        var session = WatchWorkflow.RunAsync(graph, _root, _root, () => started = true,
            (results, _) => runs.Writer.TryWrite(results), stop.Token);
        try
        {
            if (session.IsCompleted)
                await session;
            Assert.True(started);
            var initial = await runs.Reader.ReadAsync(stop.Token);
            Assert.Equal(PathFor("wired/before.txt"), Assert.Single(initial[0].Files));
            Assert.Contains("cannot write into a watched folder", initial[3].Error);
            Assert.Equal("before", File.ReadAllText(PathFor("literal/output/before.txt")));
            Assert.False(Directory.Exists(PathFor("unrelated")));
            File.WriteAllText(PathFor("literal/ignored.txt"), "ignore");
            File.WriteAllText(PathFor("wired/arrived.txt"), "arrival");
            var result = await runs.Reader.ReadAsync(stop.Token);
            Assert.Contains("cannot write into a watched folder", result[3].Error);
            Assert.False(Directory.Exists(PathFor("wired/output")));
            Assert.Equal("arrival", File.ReadAllText(PathFor("literal/output/arrived.txt")));
            Assert.False(File.Exists(PathFor("literal/output/ignored.txt")));
            Assert.False(Directory.Exists(PathFor("unrelated")));
        }
        finally
        {
            if (started)
                await Stop(stop, session);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task WatchPathGatesOnlyTheRequestedSubnetExport(bool active, bool sharedInput)
    {
        if (!OperatingSystem.IsWindows())
            return;
        Directory.CreateDirectory(PathFor("source"));
        Directory.CreateDirectory(PathFor("wired"));
        File.WriteAllText(PathFor("source/wired.txt"), "path supplier");
        File.WriteAllText(PathFor("wired/existing.txt"), "watch selection");
        var subnet = new SavedNode(GraphPorts.Subnet, 0, 0, new(), Name: "Watch location", Network: new(
            [new(GraphPorts.Input, 0, 0, new(), Port: new("selection", "Selection", PortType.Files)),
                new(GraphPorts.Output, 0, 0, new(), Port: new("sibling", "Sibling", PortType.Files)),
                new(GraphPorts.Output, 0, 0, new(), Port: new("path", "Path", PortType.String)),
                Node("variable", "wired"),
                new("read-property", 0, 0, new() { ["value"] = "Stem", ["attribute"] = "Location", ["type"] = "String" }),
                new("attribute-to-value", 0, 0, new()),
                Node("create-folder", "must-not-create"),
                new(GraphPorts.Output, 0, 0, new(), Port: new("effect", "Effect", PortType.String))],
            sharedInput ? [new(0, 1, GraphPorts.Boundary, GraphPorts.Boundary), new(0, 4, GraphPorts.Boundary, "files"),
                new(4, 5, "attribute", "input"), new(5, 2, "value", GraphPorts.Boundary), new(6, 7, "value", GraphPorts.Boundary)]
                : [new(0, 1, GraphPorts.Boundary, GraphPorts.Boundary), new(3, 2, "value", GraphPorts.Boundary), new(6, 7, "value", GraphPorts.Boundary)]));
        var graph = new GraphData([Node("watch-folder", ""), subnet, Node("goto", "source"),
                new("branch", 0, 0, new() { ["condition"] = active ? "true" : "false" })],
            [new(1, 0, "path", "value"), new(2, 3, "files", "files"), new(3, 1, "true", "selection")]);

        var result = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "")[0];
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var started = false;
        if (sharedInput && !active)
        {
            Assert.Contains("requires a complete scalar String", result.Error);
            var error = await Assert.ThrowsAsync<IOException>(() => WatchWorkflow.RunAsync(graph, _root, _root,
                () => started = true, (_, _) => Assert.Fail("An invalid watch must not run."), stop.Token));
            Assert.Contains("requires a complete scalar String", error.Message);
            Assert.False(started);
        }
        else
        {
            Assert.Null(result.Error);
            Assert.Equal(PathFor("wired/existing.txt"), Assert.Single(result.Files));
            var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
            var session = Run(graph, runs, stop.Token);
            try
            {
                Assert.Equal(PathFor("wired/existing.txt"), Assert.Single((await runs.Reader.ReadAsync(stop.Token))[0].Files));
            }
            finally { await Stop(stop, session); }
        }
        Assert.False(Directory.Exists(PathFor("must-not-create")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WatchPreviewUsesPreviewReadPolicyForPathSuppliers(bool verbatim)
    {
        if (!OperatingSystem.IsWindows())
            return;
        Directory.CreateDirectory(PathFor("supplier"));
        Directory.CreateDirectory(PathFor("inbox"));
        File.WriteAllText(PathFor("supplier/path.txt"), "inbox");
        File.WriteAllText(PathFor("inbox/existing.txt"), "watch selection");
        var supplier = Path.GetFullPath(PathFor("supplier"));
        var graph = new GraphData([Node("watch-folder", ""), new("compare-folders", 0, 0, new()
            { ["folder-a"] = supplier, ["folder-b"] = verbatim ? @"\\?\" + supplier : supplier, ["max-depth"] = "0" }),
            new("read-text", 0, 0, new()), new("attribute-to-value", 0, 0, new())],
            [new(1, 2, "common-a", "files"), new(2, 3, "text", "input"), new(3, 0, "value", "value")]);

        var result = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "")[0];
        if (verbatim)
        {
            Assert.Contains("source folder is not a verified local path", result.Error);
            Assert.True(result.PreviewDeferred);
            Assert.Empty(result.Files);
        }
        else
        {
            Assert.Null(result.Error);
            Assert.Equal(PathFor("inbox/existing.txt"), Assert.Single(result.Files));
        }

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        var session = Run(graph, runs, stop.Token);
        try
        {
            Assert.Equal(PathFor("inbox/existing.txt"), Assert.Single((await runs.Reader.ReadAsync(stop.Token))[0].Files));
        }
        finally { await Stop(stop, session); }
        Assert.Equal("inbox", File.ReadAllText(PathFor("supplier/path.txt")));
    }

    [Theory]
    [InlineData("goto", "per-file series")]
    [InlineData("watch-folder", "Watch Folder trigger")]
    [InlineData(null, "Connect a file list")]
    public async Task WatchPathRequiresACompleteScalarIndependentOfTriggers(string? sourceKind, string diagnostic)
    {
        Directory.CreateDirectory(PathFor("input"));
        Directory.CreateDirectory(PathFor("other"));
        File.WriteAllText(PathFor("input/source.txt"), "data");
        var graph = new GraphData([Node("watch-folder", "other"), Node(sourceKind ?? "goto", "input"),
                new("read-property", 0, 0, new() { ["value"] = "Stem", ["attribute"] = "Location", ["type"] = "String" })],
            sourceKind is null ? [new(2, 0, "attribute", "value")]
                : [new(1, 2, "files", "files"), new(2, 0, "attribute", "value")]);
        Assert.Contains(diagnostic, WorkflowRunner.Preview(graph, _root, _root)[0].Error);
        var error = await Assert.ThrowsAsync<IOException>(() => WatchWorkflow.RunAsync(graph, _root, _root,
            () => Assert.Fail("An invalid watch must not start."), (_, _) => Assert.Fail("An invalid watch must not run."), CancellationToken.None));
        Assert.Contains(diagnostic, error.Message);
    }

    [Fact]
    public async Task WiredRemoteWatchPathDoesNotUseTheLocalLiteral()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Directory.CreateDirectory(PathFor("input"));
        var graph = new GraphData([Node("watch-folder", "input"), Node("variable", @"\\not-local.invalid\share")],
            [new(1, 0, "value", "value")]);
        Assert.Contains("does not support network source folders", WorkflowRunner.Preview(graph, _root, _root)[0].Error);
        var error = await Assert.ThrowsAsync<IOException>(() => WatchWorkflow.RunAsync(graph, _root, _root,
            () => Assert.Fail("An invalid watch must not start."), (_, _) => Assert.Fail("An invalid watch must not run."), CancellationToken.None));
        Assert.Contains("does not support network source folders", error.Message);
    }

    [Fact]
    public async Task ARunningWatchKeepsItsArmedPathUntilRestart()
    {
        Directory.CreateDirectory(PathFor("first"));
        Directory.CreateDirectory(PathFor("next"));
        var operand = Node("variable", "first");
        var graph = new GraphData([Node("watch-folder", ""), operand], [new(1, 0, "value", "value")]);
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            var session = Run(graph, runs, stop.Token);
            try
            {
                if (session.IsCompleted)
                    await session;
                var initial = (await runs.Reader.ReadAsync(stop.Token))[0];
                Assert.False(initial.IsInactive);
                Assert.Empty(initial.Files);
                operand.Parameters["value"] = "next";
                File.WriteAllText(PathFor("next/ignored.txt"), "ignore");
                File.WriteAllText(PathFor("first/first.txt"), "first");
                Assert.Equal(PathFor("first/first.txt"), Assert.Single((await runs.Reader.ReadAsync(stop.Token))[0].Files));
            }
            finally
            {
                if (!session.IsCompleted)
                    await Stop(stop, session);
            }
        }
        File.Delete(PathFor("next/ignored.txt"));
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            var session = Run(graph, runs, stop.Token);
            try
            {
                if (session.IsCompleted)
                    await session;
                Assert.Empty((await runs.Reader.ReadAsync(stop.Token))[0].Files);
                File.WriteAllText(PathFor("next/next.txt"), "next");
                Assert.Equal(PathFor("next/next.txt"), Assert.Single((await runs.Reader.ReadAsync(stop.Token))[0].Files));
            }
            finally
            {
                if (!session.IsCompleted)
                    await Stop(stop, session);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WatchPathIgnoresEffectfulDefaultDisabledByLiteralOrWire(bool wired)
    {
        Directory.CreateDirectory(PathFor("input"));
        var file = PathFor("input/existing.txt");
        File.WriteAllText(file, "selected");
        var graph = WatchWithFolderDefault(wired ? "false" : null);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runs = Channel.CreateUnbounded<NodeResult>();
        var started = false;
        var session = WatchWorkflow.RunAsync(graph, _root, _root, () => started = true,
            (results, _) => runs.Writer.TryWrite(results[0]), stop.Token);
        try
        {
            if (session.IsCompleted)
                await session;
            Assert.True(started);
            Assert.Equal(file, Assert.Single((await runs.Reader.ReadAsync(stop.Token)).Files));
        }
        finally
        {
            if (!session.IsCompleted)
                await Stop(stop, session);
        }

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "");
        Assert.Null(preview[0].Error);
        Assert.Equal(file, Assert.Single(preview[0].Files));
        Assert.False(Directory.Exists(PathFor("must-not-create")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WatchPathRejectsEffectsInTheSelectedDefaultOrItsSelector(bool effectfulSelector)
    {
        Directory.CreateDirectory(PathFor("input"));
        var graph = WatchWithFolderDefault("true", effectfulSelector);
        const string refusal = "Watch Folder FOLDER PATH cannot depend on the effectful node 'Create Folder'.";
        Assert.Equal(refusal, WorkflowRunner.Preview(graph, _root, _root)[0].Error);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<IOException>(() => WatchWorkflow.RunAsync(graph, _root, _root,
            () => Assert.Fail("An invalid watch must not start."), (_, _) => Assert.Fail("An invalid watch must not run."), stop.Token));
        Assert.Equal(refusal, error.Message);
        Assert.False(Directory.Exists(PathFor("must-not-create")));
    }

    private static GraphData WatchWithFolderDefault(string? toggle, bool effectfulSelector = false) => new([
        Node("watch-folder", "unused"),
        new(GraphPorts.Subnet, 0, 0, new() { ["folder"] = "input" }, Name: "Watch location", Network: new([
            new(GraphPorts.Input, 0, 0, new() { ["set-default"] = toggle is null ? "false" : "true" },
                Port: new("folder", "Folder", PortType.String, new("folder", "Folder", PortType.String, "input", IsFolder: true))),
            new(GraphPorts.Output, 0, 0, new(), Port: new("path", "Path", PortType.String)),
            Node("create-folder", "must-not-create"),
            .. (toggle is null ? [] : new SavedNode[] { effectfulSelector
                ? new("compare", 0, 0, new() { ["type"] = "String", ["value"] = "", ["right"] = "", ["condition"] = "[InputA] == 'unreachable'" })
                : new("variable", 0, 0, new() { ["value"] = toggle }, PortType.Boolean) }),
        ], [new(0, 1, "port", "port"), new(2, 0, "value", "default-value"),
            .. (toggle is null ? [] : new SavedLink[] { new(3, 0, "value", "set-default") }),
            .. (effectfulSelector ? new SavedLink[] { new(2, 3, "value", "value") } : []),
        ]))], [new(1, 0, "path", "value")]);

    [Fact]
    public async Task WatchPathRejectsAnEffectfulSupplierWithoutExecutingIt()
    {
        Directory.CreateDirectory(PathFor("input"));
        var graph = new GraphData([Node("watch-folder", "input"), Node("create-folder", "must-not-create")],
            [new(1, 0, "value", "value")]);
        Assert.Contains("effectful", WorkflowRunner.Preview(graph, _root, _root)[0].Error);
        await Assert.ThrowsAsync<IOException>(() => WatchWorkflow.RunAsync(graph, _root, _root,
            () => Assert.Fail("An invalid watch must not start."), (_, _) => Assert.Fail("An invalid watch must not run."), CancellationToken.None));
        Assert.False(Directory.Exists(PathFor("must-not-create")));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task ArrivalWhileStartupWaitsForAnExistingWriterJoinsTheInitialBatch(int pollSeconds)
    {
        if (!OperatingSystem.IsWindows())
            return; // Windows share modes let us hold a writer open to other readers, but not to the readiness probe.
        Directory.CreateDirectory(PathFor("input"));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        using var writer = OpenWriter("input/existing.txt");
        var session = Run(CopyGraph("input", "output"), runs, stop.Token, pollSeconds: pollSeconds);
        try
        {
            await Task.Delay(650, stop.Token);
            Assert.False(Directory.Exists(PathFor("output")));
            File.WriteAllText(PathFor("input/arrived.txt"), "arrival");
            await Task.Delay(1100, stop.Token);
            Assert.False(Directory.Exists(PathFor("output")));
            Assert.False(runs.Reader.TryRead(out _));
            writer.Write("last"u8);
            writer.Dispose();
            Assert.Equal(new[] { "arrived.txt", "existing.txt" }, (await runs.Reader.ReadAsync(stop.Token))[0].Files.Select(Path.GetFileName));
            Assert.Equal("first last", File.ReadAllText(PathFor("output/existing.txt")));
            Assert.Equal("arrival", File.ReadAllText(PathFor("output/arrived.txt")));
            await Task.Delay(pollSeconds > 0 ? 1750 : 750, stop.Token);
            Assert.False(runs.Reader.TryRead(out _));
        }
        finally
        {
            await Stop(stop, session);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadyFolderRunsWhileAnotherFolderStillHasAnOpenWriter(bool atStartup)
    {
        if (!OperatingSystem.IsWindows())
            return;
        Directory.CreateDirectory(PathFor("slow"));
        Directory.CreateDirectory(PathFor("fast"));
        var graph = new GraphData([Node("watch-folder", "slow"), Node("copy", "slow-out"),
            Node("watch-folder", "fast"), Node("copy", "fast-out")], [new(0, 1, "files", "files"), new(2, 3, "files", "files")]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        using var startupWriter = atStartup ? OpenWriter("slow/unfinished.txt") : null;
        if (atStartup)
            File.WriteAllText(PathFor("fast/ready.txt"), "ready");
        var session = Run(graph, runs, stop.Token);
        try
        {
            if (!atStartup)
            {
                Assert.Empty((await runs.Reader.ReadAsync(stop.Token))[0].Files);
                Assert.Empty((await runs.Reader.ReadAsync(stop.Token))[2].Files);
            }
            using var writer = startupWriter ?? OpenWriter("slow/unfinished.txt");
            if (!atStartup)
            {
                await Task.Delay(350, stop.Token);
                File.WriteAllText(PathFor("fast/ready.txt"), "ready");
            }
            var firstRun = await runs.Reader.ReadAsync(stop.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(!firstRun.TryGetValue(1, out var slow) || slow.IsInactive);
            Assert.Equal("ready.txt", Path.GetFileName(Assert.Single(firstRun[2].Files)));
            Assert.False(Directory.Exists(PathFor("slow-out")));
            Assert.Equal("ready", File.ReadAllText(PathFor("fast-out/ready.txt")));
            writer.Write("last"u8);
            writer.Dispose();
            var secondRun = await runs.Reader.ReadAsync(stop.Token);
            Assert.True(!secondRun.TryGetValue(3, out var fast) || fast.IsInactive);
            Assert.Equal("unfinished.txt", Path.GetFileName(Assert.Single(secondRun[0].Files)));
            Assert.Equal("first last", File.ReadAllText(PathFor("slow-out/unfinished.txt")));
        }
        finally
        {
            await Stop(stop, session);
        }
    }

    [Fact]
    public async Task CancelWhileSettlingDoesNotRunAnyEffects()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Directory.CreateDirectory(PathFor("input"));
        using var stop = new CancellationTokenSource();
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        using var writer = OpenWriter("input/existing.txt");
        var session = Run(CopyGraph("input", "output"), runs, stop.Token);
        try
        {
            File.WriteAllText(PathFor("input/arrived.txt"), "arrival");
            await Task.Delay(850);
        }
        finally
        {
            await Stop(stop, session);
        }
        Assert.False(Directory.Exists(PathFor("output")));
        Assert.False(runs.Reader.TryRead(out _));
    }

    [Fact]
    public async Task InPlaceRenameOnlyInvalidatesPreviewButMoveInTriggersRun()
    {
        Directory.CreateDirectory(PathFor("input"));
        File.WriteAllText(PathFor("input/existing.txt"), "existing");
        File.WriteAllText(PathFor("incoming.txt"), "arrival");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = Run(CopyGraph("input", "output"), runs, stop.Token, () => changed.TrySetResult());
        try
        {
            Assert.Equal(PathFor("input/existing.txt"), Assert.Single((await runs.Reader.ReadAsync(stop.Token))[0].Files));
            File.Move(PathFor("input/existing.txt"), PathFor("input/renamed.txt"));
            await changed.Task.WaitAsync(stop.Token);
            await Task.Delay(1000, stop.Token);
            Assert.Equal("existing.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(PathFor("output")))));
            Assert.False(runs.Reader.TryRead(out _));

            File.Move(PathFor("incoming.txt"), PathFor("input/incoming.txt"));
            var result = await runs.Reader.ReadAsync(stop.Token);
            Assert.Equal(new[] { "incoming.txt", "renamed.txt" }, result[0].Files.Select(Path.GetFileName));
            Assert.Equal("arrival", File.ReadAllText(PathFor("output/incoming.txt")));
        }
        finally
        {
            await Stop(stop, session);
        }
    }

    [Fact]
    public async Task RenamingAPendingArrivalKeepsItsTrigger()
    {
        Directory.CreateDirectory(PathFor("input"));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = Run(CopyGraph("input", "output"), runs, stop.Token, () => changed.TrySetResult());
        try
        {
            Assert.Empty((await runs.Reader.ReadAsync(stop.Token))[0].Files);
            File.WriteAllText(PathFor("input/upload.tmp"), "arrival");
            await changed.Task.WaitAsync(stop.Token);
            File.Move(PathFor("input/upload.tmp"), PathFor("input/final.txt"));
            var result = await runs.Reader.ReadAsync(stop.Token);
            Assert.Equal(PathFor("input") + Path.DirectorySeparatorChar + "final.txt", Assert.Single(result[0].Files));
            Assert.Equal("arrival", File.ReadAllText(PathFor("output/final.txt")));
        }
        finally
        {
            await Stop(stop, session);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WatchedFanOutUsesSavedOrderUnlessAQueuePrioritizesTheSibling(bool queued)
    {
        Directory.CreateDirectory(PathFor("input"));
        var input = PathFor("input/shared.txt");
        File.WriteAllText(input, "watch");
        SavedNode[] copies = [Node("watch-folder", "input"), Node("copy", "shared"), Node("copy", "shared"), Node("copy", "downstream")];
        var graph = new GraphData(queued ? [.. copies, Node("run-queue", "1")] : copies, queued
            ? [new(0, 1, "files", "files"), new(0, 4, "files", "files"), new(4, 2, "files", "files"), new(1, 3, "files", "files")]
            : [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(1, 3, "files", "files")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "");
        Assert.False(Directory.Exists(PathFor("shared")));
        Assert.False(Directory.Exists(PathFor("downstream")));
        var outside = PathFor("shared.txt");
        File.Move(input, outside);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        var session = Run(graph, runs, stop.Token);
        IReadOnlyDictionary<int, NodeResult> live;
        try
        {
            Assert.Empty((await runs.Reader.ReadAsync(stop.Token))[0].Files);
            File.Move(outside, input);
            live = await runs.Reader.ReadAsync(stop.Token);
        }
        finally
        {
            await Stop(stop, session);
        }
        foreach (var result in new[] { preview, live })
        {
            Assert.Equal(PathFor("shared/shared.txt"), Assert.Single(result[queued ? 2 : 1].Files));
            Assert.Empty(result[queued ? 1 : 2].Files);
            Assert.Equal(queued ? [] : new[] { PathFor("downstream/shared.txt") }, result[3].Files);
        }
        Assert.Equal("watch", File.ReadAllText(PathFor("shared/shared.txt")));
        Assert.Equal(!queued, File.Exists(PathFor("downstream/shared.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviewOnlyParameterWireDoesNotChangeTheArrivalCopyWinner(bool queued)
    {
        Directory.CreateDirectory(PathFor("input"));
        var input = PathFor("input/shared.txt");
        File.WriteAllText(input, "watch");
        SavedNode[] nodes = [Node("watch-folder", "input"), Node("copy", "shared"), Node("copy", "shared"),
            Node("copy", "downstream"), Node("placeholder-visibility", "true"),
            new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "1 == 1" })];
        SavedLink[] links = [new(0, 1, "files", "files"), new(1, 3, "files", "files"),
            new(0, 4, "files", "files"), new(5, 4, "value", "value")];
        var graph = queued
            ? new GraphData([.. nodes, Node("run-queue", "1")], [.. links, new(0, 6, "files", "files"), new(6, 2, "files", "files")])
            : new GraphData(nodes, [.. links, new(0, 2, "files", "files")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "");
        Assert.Null(preview[4].Error);
        Assert.Equal("true", preview[5].Scalar);
        Assert.False(Directory.Exists(PathFor("shared")));
        var live = EvaluateArrival(graph, 0, input, PathFor("input"));
        Assert.Null(live[4].Error);
        Assert.False(live.ContainsKey(5));
        foreach (var result in new[] { preview, live })
        {
            Assert.Equal(PathFor("shared/shared.txt"), Assert.Single(result[queued ? 2 : 1].Files));
            Assert.Empty(result[queued ? 1 : 2].Files);
            Assert.Equal(queued ? [] : new[] { PathFor("downstream/shared.txt") }, result[3].Files);
        }
        Assert.Equal(!queued, File.Exists(PathFor("downstream/shared.txt")));
    }

    [Fact]
    public void PreviewOnlyWireDoesNotLendItsQueueOrderToACompetingCopy()
    {
        Directory.CreateDirectory(PathFor("input"));
        var input = PathFor("input/shared.txt");
        File.WriteAllText(input, "watch");
        var graph = new GraphData([Node("watch-folder", "input"), Node("copy", "shared"), Node("copy", "shared"),
            Node("copy", "downstream"), Node("placeholder-visibility", "false"), Node("run-queue", "2"),
            Node("run-queue", "1"), new("count-files", 0, 0, new()),
            new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA == 2" })],
            [new(0, 4, "files", "files"), new(4, 1, "files", "files"), new(1, 3, "files", "files"),
                new(0, 5, "files", "files"), new(5, 2, "files", "files"),
                new(0, 6, "files", "files"), new(6, 7, "files", "files"), new(7, 8, "value", "value"), new(8, 4, "value", "value")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "sample.txt");
        Assert.Equal("true", preview[8].Scalar);
        Assert.Equal([PathFor("input/sample.txt"), input], preview[4].Files);
        Assert.True(preview[4].Placeholders![0]!.Visible);
        Assert.False(Directory.Exists(PathFor("shared")));
        Assert.False(Directory.Exists(PathFor("downstream")));
        var live = EvaluateArrival(graph, 0, input, PathFor("input"));
        Assert.False(live.ContainsKey(6));
        Assert.False(live.ContainsKey(7));
        Assert.False(live.ContainsKey(8));
        Assert.Equal(input, Assert.Single(live[4].Files));
        Assert.Equal(PathFor("shared/shared.txt"), Assert.Single(live[2].Files));
        Assert.Empty(live[1].Files);
        Assert.Empty(live[3].Files);
        Assert.Equal("watch", File.ReadAllText(PathFor("shared/shared.txt")));
        Assert.False(Directory.Exists(PathFor("downstream")));
        Assert.Equal([PathFor("shared/sample.txt"), PathFor("shared/shared.txt")], preview[2].Files);
        Assert.Equal([PathFor("shared/sample.txt")], preview[1].Files);
        Assert.Equal([PathFor("downstream/sample.txt")], preview[3].Files);
    }

    [Fact]
    public void ABranchUsedOnlyForPreviewDoesNotRescheduleTheLiveFanOut()
    {
        Directory.CreateDirectory(PathFor("input"));
        var input = PathFor("input/shared.txt");
        File.WriteAllText(input, "watch");
        var graph = new GraphData([Node("watch-folder", "input"), Node("copy", "shared"), Node("copy", "shared"),
            Node("copy", "downstream"), Node("placeholder-visibility", "false"),
            new("branch", 0, 0, new() { ["condition"] = "true" }), new("count-files", 0, 0, new()),
            new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA == 2" })],
            [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(1, 3, "files", "files"),
                new(0, 4, "files", "files"), new(0, 5, "files", "files"), new(5, 6, "true", "files"),
                new(6, 7, "value", "value"), new(7, 4, "value", "value")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "sample.txt");
        Assert.Equal("true", preview[7].Scalar);
        Assert.True(preview[4].Placeholders![0]!.Visible);
        Assert.False(Directory.Exists(PathFor("shared")));
        Assert.False(Directory.Exists(PathFor("downstream")));
        var live = EvaluateArrival(graph, 0, input, PathFor("input"));
        Assert.All(new[] { 5, 6, 7 }, index => Assert.False(live.ContainsKey(index)));
        Assert.Equal([PathFor("shared/shared.txt")], live[1].Files);
        Assert.Empty(live[2].Files);
        Assert.Equal([PathFor("downstream/shared.txt")], live[3].Files);
        Assert.Equal([PathFor("shared/sample.txt"), PathFor("shared/shared.txt")], preview[1].Files);
        Assert.Equal([PathFor("shared/sample.txt")], preview[2].Files);
        Assert.Equal([PathFor("downstream/sample.txt"), PathFor("downstream/shared.txt")], preview[3].Files);
        Assert.Equal("watch", File.ReadAllText(PathFor("downstream/shared.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChainedReadOnlyPlaceholderParametersPreserveTheCopyPlan(bool watched)
    {
        Directory.CreateDirectory(PathFor("input"));
        var input = PathFor("input/arrival.txt");
        File.WriteAllText(input, "watch");
        var output = PathFor("output/arrival.txt");
        var graph = new GraphData([Node(watched ? "watch-folder" : "goto", "input"),
            new("compare", 0, 0, new() { ["value"] = "1", ["right"] = "0", ["condition"] = "InputA == 0" }),
            Node("placeholder-visibility", "true"), new("count-files", 0, 0, new()),
            new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = watched ? "InputA == 2" : "InputA == 1" }),
            Node("placeholder-visibility", "false"), Node("copy", "output")],
            [new(0, 2, "files", "files"), new(1, 2, "value", "value"), new(2, 3, "files", "files"),
                new(3, 4, "value", "value"), new(4, 5, "value", "value"), new(0, 5, "files", "files"), new(5, 6, "files", "files")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "sample.txt");
        Assert.False(preview[6].PreviewDeferred, preview[6].Error);
        Assert.Null(preview[6].Error);
        Assert.Equal(output, Assert.Single(preview[6].Files.Where((_, row) => !preview[6].IsPlaceholderAt(row))));
        Assert.Contains(output, preview[6].PlannedFiles!);
        if (watched)
        {
            Assert.False(preview[2].Placeholders![0]!.Visible);
            Assert.True(preview[5].Placeholders![0]!.Visible);
        }
        Assert.False(Directory.Exists(PathFor("output")));

        var live = watched ? EvaluateArrival(graph, 0, input, PathFor("input")) : WorkflowRunner.Run(graph, _root, _root);
        Assert.Equal(output, Assert.Single(live[6].Files));
        Assert.Equal("watch", File.ReadAllText(output));
    }

    [Fact]
    public void EffectfulNestedPlaceholderParameterStillDefersTheCopyPlan()
    {
        Directory.CreateDirectory(PathFor("input"));
        var input = PathFor("input/arrival.txt");
        File.WriteAllText(input, "watch");
        var graph = new GraphData([Node("watch-folder", "input"), Node("copy", "inspection"),
            new("count-files", 0, 0, new()),
            new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA == 2" }),
            Node("placeholder-visibility", "false"), new("count-files", 0, 0, new()),
            new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA == 2" }),
            Node("placeholder-visibility", "false"), Node("copy", "output")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "value", "value"),
                new(3, 4, "value", "value"), new(0, 4, "files", "files"), new(4, 5, "files", "files"),
                new(5, 6, "value", "value"), new(6, 7, "value", "value"), new(0, 7, "files", "files"), new(7, 8, "files", "files")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "sample.txt");
        Assert.True(preview[8].PreviewDeferred, preview[8].Error);
        Assert.Empty(preview[8].Files);
        Assert.False(Directory.Exists(PathFor("output")));
        var live = EvaluateArrival(graph, 0, input, PathFor("input"));
        Assert.False(live.ContainsKey(1));
        Assert.False(Directory.Exists(PathFor("inspection")));
        Assert.Equal(PathFor("output/arrival.txt"), Assert.Single(live[8].Files));
    }

    [Fact]
    public void ArrivalSkipsAnEffectUsedOnlyToSupplyAPlaceholderParameter()
    {
        Directory.CreateDirectory(PathFor("input"));
        var input = PathFor("input/arrival.txt");
        File.WriteAllText(input, "watch");
        var graph = new GraphData([Node("watch-folder", "input"), Node("copy", "preview-only"),
            new("count-files", 0, 0, new()),
            new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA == 1" }),
            Node("placeholder-visibility", "true"), Node("copy", "output")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "value", "value"),
                new(3, 4, "value", "value"), new(0, 4, "files", "files"), new(4, 5, "files", "files")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "");
        Assert.Equal(PathFor("preview-only/arrival.txt"), Assert.Single(preview[1].Files));
        Assert.Equal("true", preview[3].Scalar);
        var live = EvaluateArrival(graph, 0, input, PathFor("input"));
        Assert.False(live.ContainsKey(1));
        Assert.False(live.ContainsKey(2));
        Assert.False(live.ContainsKey(3));
        Assert.False(Directory.Exists(PathFor("preview-only")));
        Assert.Equal(preview[5].Files, live[5].Files);
        Assert.Equal("watch", File.ReadAllText(PathFor("output/arrival.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviewOnlyCopyCannotClaimTheLiveFanOutDestination(bool queued)
    {
        Directory.CreateDirectory(PathFor("input"));
        Directory.CreateDirectory(PathFor("static"));
        var input = PathFor("input/shared.txt");
        File.WriteAllText(input, "watch");
        File.WriteAllText(PathFor("static/shared.txt"), "inspection only");
        SavedNode[] nodes = [Node("watch-folder", "input"), Node("copy", "shared"), Node("copy", "shared"),
            Node("copy", "downstream"), Node("placeholder-visibility", "false"), Node("goto", "static"),
            Node("copy", "shared"), new("count-files", 0, 0, new()),
            new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA == 1" })];
        SavedLink[] links = [new(0, 4, "files", "files"), new(0, 2, "files", "files"), new(1, 3, "files", "files"),
            new(5, 6, "files", "files"), new(6, 7, "files", "files"), new(7, 8, "value", "value"), new(8, 4, "value", "value")];
        var graph = queued
            ? new GraphData([.. nodes, Node("run-queue", "2")], [.. links, new(4, 9, "files", "files"), new(9, 1, "files", "files")])
            : new GraphData(nodes, [.. links, new(4, 1, "files", "files")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "sample.txt");
        Assert.Equal(PathFor("shared/shared.txt"), Assert.Single(preview[6].Files));
        Assert.Empty(preview[6].DescendantsAndSelf()); // Inspectable, but not part of the arrival's effects.
        Assert.Equal("true", preview[8].Scalar);
        Assert.Equal([PathFor("input/sample.txt"), input], preview[4].Files);
        Assert.True(preview[4].Placeholders![0]!.Visible);
        Assert.False(Directory.Exists(PathFor("shared")));
        Assert.False(Directory.Exists(PathFor("downstream")));
        var live = EvaluateArrival(graph, 0, input, PathFor("input"));
        Assert.All(new[] { 5, 6, 7, 8 }, index => Assert.False(live.ContainsKey(index)));
        Assert.Equal([PathFor("shared/shared.txt")], live[1].Files);
        Assert.Empty(live[2].Files);
        Assert.Equal([PathFor("downstream/shared.txt")], live[3].Files);
        Assert.Equal("watch", File.ReadAllText(PathFor("shared/shared.txt")));
        Assert.Equal("watch", File.ReadAllText(PathFor("downstream/shared.txt")));
        Assert.Equal([PathFor("shared/sample.txt"), PathFor("shared/shared.txt")], preview[1].Files);
        Assert.Equal([PathFor("shared/sample.txt")], preview[2].Files);
        Assert.Equal([PathFor("downstream/sample.txt"), PathFor("downstream/shared.txt")], preview[3].Files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUncertainPreviewOnlyParameterDoesNotPromiseACompetingCopy(bool sharedOperation)
    {
        Directory.CreateDirectory(PathFor("input"));
        var input = PathFor("input/shared.txt");
        File.WriteAllText(input, "watch");
        var graph = new GraphData([Node("watch-folder", "input"), Node("placeholder-visibility", "true"),
            Node("copy", "shared"), Node("copy", "shared"), Node("copy", "downstream"),
            new("count-files", 0, 0, new()),
            new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA == 1" }),
            Node("copy", "competitor"), Node("goto", "missing")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(0, 3, "files", "files"), new(2, 4, "files", "files"),
                new(3, 7, "files", "files"), new(sharedOperation ? 3 : 8, 5, "files", "files"),
                new(5, 6, "value", "value"), new(6, 1, "value", "value")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "sample.txt");
        Assert.All(new[] { 1, 2, 3, 4, 7 }, index =>
        {
            Assert.True(preview[index].PreviewDeferred, preview[index].Error);
            Assert.Empty(preview[index].Files);
        });
        Assert.False(Directory.Exists(PathFor("shared")));
        Assert.False(Directory.Exists(PathFor("downstream")));
        var live = EvaluateArrival(graph, 0, input, PathFor("input"));
        Assert.Equal([PathFor("shared/shared.txt")], live[2].Files);
        Assert.Empty(live[3].Files);
        Assert.Equal([PathFor("downstream/shared.txt")], live[4].Files);
        Assert.Empty(live[7].Files);
        Assert.Equal("watch", File.ReadAllText(PathFor("downstream/shared.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviewOnlySharesClaimsWithStaticSuppliersDemandedByTheArrival(bool required)
    {
        Directory.CreateDirectory(PathFor("static"));
        Directory.CreateDirectory(PathFor("input"));
        var input = PathFor("input/shared.txt");
        File.WriteAllText(input, "watch");
        File.WriteAllText(PathFor("static/shared.txt"), "static");
        var graph = new GraphData([Node("goto", "static"), Node("copy", "shared"), Node("watch-folder", "input"),
            Node("copy", "shared"), new("file-set-operations", 0, 0, new() { ["operation"] = "0" })], required
            ? [new(0, 1, "files", "files"), new(1, 4, "files", "files"), new(2, 4, "files", "files-b"), new(4, 3, "files", "files")]
            : [new(0, 1, "files", "files"), new(2, 3, "files", "files")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "");
        Assert.Equal(PathFor("shared/shared.txt"), Assert.Single(preview[1].Files));
        Assert.False(Directory.Exists(PathFor("shared")));
        var live = EvaluateArrival(graph, 2, input, PathFor("input"));
        Assert.Equal(required, live.ContainsKey(1));
        Assert.Equal(required ? [] : new[] { PathFor("shared/shared.txt") }, preview[3].Files);
        Assert.Equal(live[3].Files, preview[3].Files);
        Assert.Equal(required ? "static" : "watch", File.ReadAllText(PathFor("shared/shared.txt")));
    }

    [Fact]
    public void AlternativeWatchersDoNotShareClaimsAndSharedResultsAreDeferred()
    {
        Directory.CreateDirectory(PathFor("left"));
        Directory.CreateDirectory(PathFor("right"));
        var left = PathFor("left/shared.txt");
        var right = PathFor("right/shared.txt");
        File.WriteAllText(left, "left");
        File.WriteAllText(right, "right");
        var graph = new GraphData([Node("watch-folder", "left"), Node("copy", "shared"), Node("watch-folder", "right"),
            Node("copy", "shared"), new("file-set-operations", 0, 0, new() { ["operation"] = "0" }), Node("copy", "merged")],
            [new(0, 1, "files", "files"), new(2, 3, "files", "files"), new(1, 4, "files", "files"),
                new(3, 4, "files", "files-b"), new(4, 5, "files", "files")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "");
        Assert.Equal(PathFor("shared/shared.txt"), Assert.Single(preview[1].Files));
        Assert.Equal(PathFor("shared/shared.txt"), Assert.Single(preview[3].Files));
        Assert.True(preview[5].PreviewDeferred);
        Assert.Empty(preview[5].Files);
        Assert.False(Directory.Exists(PathFor("shared")));
        Assert.False(Directory.Exists(PathFor("merged")));

        foreach (var (watcher, file, writer, other) in new[] { (0, left, 1, 3), (2, right, 3, 1) })
        {
            var live = EvaluateArrival(graph, watcher, file, PathFor("left"), PathFor("right"));
            Assert.Equal(preview[writer].Files, live[writer].Files);
            Assert.True(!live.TryGetValue(other, out var inactive) || inactive.IsInactive);
            var merged = Assert.Single(live[5].Files);
            Assert.Equal(File.ReadAllText(file), File.ReadAllText(merged));
            File.Delete(merged);
            File.Delete(PathFor("shared/shared.txt"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WatchPreviewMergesBranchPortsIndependently(bool differentArms)
    {
        Directory.CreateDirectory(PathFor("left"));
        Directory.CreateDirectory(PathFor("right"));
        var left = PathFor("left/left.txt");
        var right = PathFor("right/right.txt");
        File.WriteAllText(left, "left");
        File.WriteAllText(right, "right");
        SavedNode[] nodes = [Node("watch-folder", "left"), Node("watch-folder", "right"),
            new("file-set-operations", 0, 0, new() { ["operation"] = "0" }),
            new("branch", 0, 0, new() { ["condition"] = "false" })];
        SavedLink[] links = [new(0, 2, "files", "files"), new(1, 2, "files", "files-b"), new(2, 3, "files", "files")];
        if (differentArms)
            File.WriteAllText(PathFor("right/another.txt"), "more");
        var graph = differentArms
            ? new GraphData([.. nodes, new("count-files", 0, 0, new()),
                new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA > 1" })],
                [.. links, new(2, 4, "files", "files"), new(4, 5, "value", "value"), new(5, 3, "value", "condition")])
            : new GraphData(nodes, links);

        var branch = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "")[3];
        var falsePort = branch.Ports["false"];
        Assert.False(falsePort.IsInactive);
        Assert.Equal(!differentArms, falsePort.PreviewDeferred);
        Assert.Equal(differentArms ? [left] : [], falsePort.Files);
        Assert.Equal(!differentArms, branch.IsInactive);
        Assert.False(branch.PreviewDeferred);
        Assert.Equal(differentArms ? [PathFor("right/another.txt"), right] : [], branch.Files);

        if (!differentArms)
            foreach (var (watcher, file) in new[] { (0, left), (1, right) })
            {
                var live = EvaluateArrival(graph, watcher, file, PathFor("left"), PathFor("right"))[3];
                Assert.True(live.IsInactive);
                Assert.Equal(file, Assert.Single(live.Ports["false"].Files));
            }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WatchPreviewPreservesTheOrdinaryScheduleInsideAnIndependentSubnet(bool withLoop)
    {
        Directory.CreateDirectory(PathFor("input"));
        Directory.CreateDirectory(PathFor("static"));
        Directory.CreateDirectory(PathFor("other"));
        File.WriteAllText(PathFor("static/shared.txt"), "first source");
        File.WriteAllText(PathFor("other/shared.txt"), "competing source");
        var subnet = new SavedNode(GraphPorts.Subnet, 0, 0, new(), Name: "Independent copies", Network: new(
            [Node("goto", "static"), Node("copy", "shared"), Node("copy", "shared"), Node("copy", "downstream"),
                new(GraphPorts.Output, 0, 0, new(), Port: new("result", "Result", PortType.Files)), Node("goto", "other")],
            [new(0, 1, "files", "files"), new(5, 2, "files", "files"), new(1, 3, "files", "files"), new(3, 4, "files", GraphPorts.Boundary)]));
        var loop = Guid.NewGuid();
        SavedNode[] independent = withLoop ? [subnet,
            new("for-loop-in", 0, 0, new() { ["iterations"] = "0" }, LoopId: loop),
            new("for-loop-metadata", 0, 0, new(), LoopId: loop), new("for-loop-out", 0, 0, new(), LoopId: loop)] : [subnet];
        var graph = new GraphData([Node("watch-folder", "input"), .. independent], []);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "")[1];
        Assert.Equal(PathFor("downstream/shared.txt"), Assert.Single(preview.Files));
        Assert.Equal(PathFor("shared/shared.txt"), Assert.Single(preview.Children![1].Files));
        Assert.Empty(preview.Children[2].Files);
        Assert.False(Directory.Exists(PathFor("shared")));
        Assert.False(Directory.Exists(PathFor("downstream")));

        var run = WorkflowRunner.Run(new(independent, []), _root, _root)[0];
        Assert.Equal(preview.Files, run.Files);
        Assert.Equal(preview.Children[1].Files, run.Children![1].Files);
        Assert.Empty(run.Children[2].Files);
        Assert.Equal("first source", File.ReadAllText(PathFor("shared/shared.txt")));
        Assert.Equal("first source", File.ReadAllText(PathFor("downstream/shared.txt")));
    }

    [Fact]
    public void AWatcherDoesNotEagerlyRunASupplierWhenAnotherWatchIsRequired()
    {
        Directory.CreateDirectory(PathFor("left"));
        Directory.CreateDirectory(PathFor("right"));
        var left = PathFor("left/input.txt");
        File.WriteAllText(left, "left");
        var graph = new GraphData([Node("watch-folder", "left"), Node("copy", "intermediate"), Node("watch-folder", "right"),
            new("read-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String" }),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String", ["value"] = "" })],
            [new(0, 1, "files", "files"), new(1, 4, "files", "files"), new(2, 3, "files", "files"), new(3, 4, "attribute", "value")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "");
        Assert.True(preview[4].IsInactive);
        Assert.True(!preview.TryGetValue(1, out var copy) || copy.IsInactive);
        var live = EvaluateArrival(graph, 0, left, PathFor("left"), PathFor("right"));
        Assert.True(live[4].IsInactive);
        Assert.False(live.ContainsKey(1));
        Assert.False(Directory.Exists(PathFor("intermediate")));
    }

    [Fact]
    public void WatchedCountAloneDrivesLoopPreviewAndArrival()
    {
        Directory.CreateDirectory(PathFor("input"));
        var file = PathFor("input/one.txt");
        File.WriteAllText(file, "one");
        File.WriteAllText(PathFor("input/two.txt"), "two");
        var id = Guid.NewGuid();
        var graph = new GraphData([
            Node("watch-folder", "input"), new("count-files", 0, 0, new()),
            new("for-loop-in", 0, 0, new() { ["iterations"] = "0" }, LoopId: id),
            new("for-loop-metadata", 0, 0, new(), LoopId: id), new("for-loop-out", 0, 0, new(), LoopId: id)
        ], [new(0, 1, "files", "files"), new(1, 2, "value", "iterations"), new(3, 4, "name", "result")]);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "")[4];
        Assert.Equal(2, preview.Iterations.Count);
        Assert.All(preview.Iterations, trip => Assert.Equal("2", trip.Nodes[3].Ports["total"].Scalar));
        var arrival = EvaluateArrival(graph, 0, file, PathFor("input"))[4];
        var iteration = Assert.Single(arrival.Iterations);
        Assert.Equal("1", iteration.Nodes[3].Ports["total"].Scalar);
    }

    private IReadOnlyDictionary<int, NodeResult> EvaluateArrival(GraphData graph, int watcher, string file, params string[] folders) =>
        new WorkflowEvaluation(_root, _root, execute: true, CancellationToken.None,
            watch: new WatchRun(watcher, new NodeResult([file]).WithFileRoot(Path.GetDirectoryName(file)!), folders)).Evaluate(graph);

    private string PathFor(string path) => Path.GetFullPath(Path.Combine(_root, path));

    private FileStream OpenWriter(string path)
    {
        var writer = File.Open(PathFor(path), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        writer.Write("first "u8);
        writer.Flush();
        return writer;
    }

    private Task Run(GraphData graph, Channel<IReadOnlyDictionary<int, NodeResult>> runs, CancellationToken token,
        Action? onFolderChanged = null, int pollSeconds = -1) => WatchWorkflow.RunAsync(graph, _root, _root, () => { },
        (results, _) => runs.Writer.TryWrite(results), token, onFolderChanged, pollSeconds: pollSeconds);

    private static GraphData CopyGraph(string input, string output) =>
        new([Node("watch-folder", input), Node("copy", output)], [new(0, 1, "files", "files")]);

    private static SavedNode Node(string kind, string value) => new(kind, 0, 0, new() { ["value"] = value });

    private static async Task Stop(CancellationTokenSource stop, Task session)
    {
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
