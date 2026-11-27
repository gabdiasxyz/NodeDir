using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class RunQueueTests
{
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
                Node("copy", "unmarked-first"), Node("scan", ".txt"), Node("scan", ".txt"),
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
            var numbered = Path.Combine(folder.FullName, "item-002.txt");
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

    [Fact]
    public void QueueDoesNotMakeAReplacementFileCurrentInACachedSelection()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-queue-replacement-");
        try
        {
            var first = Path.Combine(folder.FullName, "001.txt");
            var reused = Path.Combine(folder.FullName, "002.txt");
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
                .. Enumerable.Repeat(Node("scan", ".txt"), depth),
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
