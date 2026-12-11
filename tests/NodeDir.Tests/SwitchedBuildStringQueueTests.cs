using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class SwitchedBuildStringQueueTests
{
    [Theory]
    [InlineData(false, false, false, null)]
    [InlineData(true, false, false, null)]
    [InlineData(false, true, false, null)]
    [InlineData(true, true, false, null)]
    [InlineData(false, true, true, null)]
    [InlineData(true, true, true, null)]
    [InlineData(true, false, true, -1)]
    [InlineData(true, true, true, -1)]
    [InlineData(true, false, true, 1)]
    [InlineData(true, true, true, 1)]
    public async Task SelectedSiblingKeepsItsOwnQueueOrder(bool execute, bool enabled, bool namedOutput, int? pollSeconds)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { "middle", "late", "early" })
                File.WriteAllText(Path.Combine(folder.CreateSubdirectory(name).FullName, "same.txt"), name);
            var graph = new GraphData([
                Node("goto", ("value", "middle")), Node("run-queue", ("value", "0")), Node("copy", ("value", "out")),
                Node("goto", ("value", "late")), Node("run-queue", ("value", "10")), Node("copy", ("value", "out")), Node("count-files"),
                Node("goto", ("value", "early")), Node("run-queue", ("value", "-10")), Node("copy", ("value", "marker")), Node("count-files"),
                Node("input", ("set-default", "true"), ("default-value", "$([InputB])")) with { Port = new("arg", "arg", PortType.String) { DefaultFromPromotion = true } },
                Node("variable", ("value", enabled ? "true" : "false")) with { VariableType = PortType.Boolean },
                Node("build-string", ("value", "{InputA}-{InputC}"), ("input-a-type", "String"), ("input-a", "fallback"),
                    ("input-b-type", "Number"), ("input-b", "3"), ("input-c-type", "Number"), ("input-c", "4")),
                // A separate collision proves the selected supplier actually runs before order 0.
                Node("copy", ("value", "marker"))
            ], [Files(0, 1), Files(1, 2), Files(3, 4), Files(4, 5), Files(5, 6), Files(7, 8), Files(8, 9), Files(9, 10),
                new(11, 13, "port", "input-a"), new(12, 11, "value", "set-default"), new(10, 13, "value", "input-b"),
                new(6, 13, "value", "input-c"), Files(1, 14)]);
            if (namedOutput)
                graph = graph with
                {
                    Nodes = [.. graph.Nodes, Node("output") with { Port = new("report", "Report", PortType.String) }],
                    Links = [.. graph.Links, new(13, 15, "value", "port")]
                };
            if (pollSeconds is not null)
            {
                graph.Nodes[3] = Node("watch-folder", ("value", "late"), ("new-files-only", "true"));
                // Demand both order-0 Copies in the event via separate consumers.
                var count = graph.Nodes.Length;
                var attribute = Node("set-attribute", ("attribute", "Arrival Count"), ("type", "Number"), ("value", "0"));
                graph = graph with
                {
                    Nodes = [.. graph.Nodes, Node("count-files"), attribute, attribute],
                    Links = [.. graph.Links, Files(3, count), Files(2, count + 1), Files(14, count + 2),
                        new(count, count + 1, "value", "value"), new(count, count + 2, "value", "value")]
                };
            }
            var path = Path.Combine(folder.FullName, "queue.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            graph = ProjectFile.Load(path).Graph;
            var results = pollSeconds is { } transport ? await RunArrival(graph, folder.FullName, transport)
                : execute ? WorkflowRunner.Run(graph, folder.FullName, folder.FullName)
                    : WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.Equal(1, results[2].Effect?.Succeeded);
            Assert.Equal(0, results[5].Effect?.Succeeded);
            Assert.Equal(enabled ? 1 : null, results.GetValueOrDefault(9)?.Effect?.Succeeded);
            Assert.Equal(enabled ? 0 : 1, results[14].Effect?.Succeeded);
            Assert.Equal(enabled ? "1-0" : null, results[namedOutput ? 15 : 13].Scalar);
            if (execute)
            {
                Assert.Equal("middle", File.ReadAllText(Path.Combine(folder.FullName, "out", "same.txt")));
                Assert.Equal(enabled ? "early" : "middle", File.ReadAllText(Path.Combine(folder.FullName, "marker", "same.txt")));
            }
            else
            {
                Assert.False(Directory.Exists(Path.Combine(folder.FullName, "out")));
                Assert.False(Directory.Exists(Path.Combine(folder.FullName, "marker")));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    private static async Task<IReadOnlyDictionary<int, NodeResult>> RunArrival(GraphData graph, string folder, int pollSeconds)
    {
        var arrival = Path.Combine(folder, "late", "same.txt");
        var staged = Path.Combine(folder, "staged.txt");
        File.Move(arrival, staged);
        var batch = new TaskCompletionSource<IReadOnlyDictionary<int, NodeResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var watcher = WatchWorkflow.RunAsync(graph, folder, folder, () => File.Move(staged, arrival),
            (results, _) => batch.TrySetResult(results), stop.Token, pollSeconds: pollSeconds);
        try
        {
            var results = await batch.Task.WaitAsync(stop.Token);
            Assert.Equal(arrival, Assert.Single(results[3].Files));
            return results;
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watcher);
        }
    }

    private static SavedLink Files(int from, int to) => new(from, to, "files", "files");
    private static SavedNode Node(string kind, params (string Id, string Value)[] parameters)
    {
        var values = parameters.ToDictionary(t => t.Id, t => t.Value);
        if (NodeRegistry.Contains(kind))
            foreach (var field in NodeRegistry.Get(kind).Parameters.Where(field => !field.Optional))
                values.TryAdd(field.Id, field.DefaultValue);
        return new(kind, 0, 0, values);
    }
}
