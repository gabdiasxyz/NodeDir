using System.Threading.Channels;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class WatchWorkflowTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("nodedir-watch-").FullName;

    [Fact]
    public async Task ArrivalWaitsForAnExistingWriterBeforeCopyingTheSelection()
    {
        if (!OperatingSystem.IsWindows())
            return; // Windows share modes let us hold a writer open to other readers, but not to the readiness probe.
        Directory.CreateDirectory(PathFor("input"));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        using var writer = OpenWriter("input/existing.txt");
        var session = Run(CopyGraph("input", "output"), runs, stop.Token);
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
            await runs.Reader.ReadAsync(stop.Token);
            Assert.Equal("first last", File.ReadAllText(PathFor("output/existing.txt")));
            Assert.Equal("arrival", File.ReadAllText(PathFor("output/arrived.txt")));
        }
        finally
        {
            await Stop(stop, session);
        }
    }

    [Fact]
    public async Task AReadyFolderRunsWhileAnotherFolderStillHasAnOpenArrival()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Directory.CreateDirectory(PathFor("slow"));
        Directory.CreateDirectory(PathFor("fast"));
        var graph = new GraphData([Node("watch-folder", "slow"), Node("copy", "slow-out"),
            Node("watch-folder", "fast"), Node("copy", "fast-out")], [new(0, 1, "files", "files"), new(2, 3, "files", "files")]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        var session = Run(graph, runs, stop.Token);
        try
        {
            using var writer = OpenWriter("slow/unfinished.txt");
            await Task.Delay(350, stop.Token);
            File.WriteAllText(PathFor("fast/ready.txt"), "ready");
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
            File.Move(PathFor("input/existing.txt"), PathFor("input/renamed.txt"));
            await changed.Task.WaitAsync(stop.Token);
            await Task.Delay(1000, stop.Token);
            Assert.False(Directory.Exists(PathFor("output")));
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

    [Fact]
    public void WatchPreviewPreservesTheOrdinaryScheduleInsideAnIndependentSubnet()
    {
        Directory.CreateDirectory(PathFor("input"));
        Directory.CreateDirectory(PathFor("static"));
        File.WriteAllText(PathFor("static/shared.txt"), "static");
        var subnet = new SavedNode(GraphPorts.Subnet, 0, 0, new(), Name: "Independent copies", Network: new(
            [Node("goto", "static"), Node("copy", "shared"), Node("copy", "shared"), Node("copy", "downstream"),
                new(GraphPorts.Output, 0, 0, new(), Port: new("result", "Result", PortType.Files))],
            [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(1, 3, "files", "files"), new(3, 4, "files", GraphPorts.Boundary)]));
        var graph = new GraphData([Node("watch-folder", "input"), subnet], []);

        var preview = WorkflowRunner.Preview(graph, _root, _root, watchPlaceholders: "")[1];
        Assert.Equal(PathFor("downstream/shared.txt"), Assert.Single(preview.Files));
        Assert.Equal(PathFor("shared/shared.txt"), Assert.Single(preview.Children![1].Files));
        Assert.Empty(preview.Children[2].Files);
        Assert.False(Directory.Exists(PathFor("shared")));
        Assert.False(Directory.Exists(PathFor("downstream")));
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
        Action? onFolderChanged = null) => WatchWorkflow.RunAsync(graph, _root, _root, () => { },
        (results, _) => runs.Writer.TryWrite(results), token, onFolderChanged);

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
