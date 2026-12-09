using System.IO;
using NodeDir.Core;

namespace NodeDir.Desktop.Tests;

public sealed class PreviewTests
{
    [Fact]
    public void WatchPlaceholdersAppearBeforeSortedRealFilesWithOccurrenceSpecificFormatting()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-preview-");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "shared.txt"), "real contents");
            File.WriteAllText(Path.Combine(folder.FullName, "a.txt"), "first alphabetically");
            var graph = new GraphData([new("watch-folder", 0, 0, new() { ["value"] = folder.FullName }),
                new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" })], [new(0, 1, "files", "files")]);
            var result = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName, watchPlaceholders: " shared.txt , z.txt, ")[1];
            Assert.Equal(new[] { "a.txt", "shared.txt", "shared.txt", "z.txt" }, result.Files.Select(Path.GetFileName));
            var preview = PreviewTree.Format(result);
            Assert.Single(preview, row => row.Name == folder.Name + "/");
            var rows = preview.Where(row => row.Name.EndsWith(".txt", StringComparison.Ordinal)).ToArray();
            Assert.Equal(new[] { "shared.txt", "z.txt", "a.txt", "shared.txt" }, rows.Select(row => row.Name));
            Assert.Equal(new[] { true, true, false, false }, rows.Select(row => row.IsPlaceholder));
            Assert.Equal(new[] { "├─ [2] ", "├─ [4] ", "├─ [1] ", "└─ [3] " }, rows.Select(row => row.Prefix));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EffectfulSubnetPaintsAnExportedRemovedOccurrenceRedOnlyOnce(bool throughRelatedCopies)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "sample.txt");
            File.WriteAllText(path, "original");
            SavedNode[] nodes = [new("input", 0, 0, new()) { Port = new("source", "Source", PortType.Files) },
                new("copy", 0, 0, new() { ["value"] = "out" }), new("remove", 0, 0, new()),
                new("output", 0, 0, new()) { Port = new("files", "Files", PortType.Files) }];
            var inner = throughRelatedCopies
                ? new GraphData([.. nodes, new("remove", 0, 0, new())],
                    [new(0, 1, "port", "files"), new(1, 2, "copied-sources", "files"), new(2, 4, "related", "files"), new(1, 3, "files", "port")])
                : new GraphData(nodes, [new(0, 1, "port", "files"), new(1, 2, "files", "files"), new(1, 3, "files", "port")]);
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = folder.FullName }),
                new("subnet", 0, 0, new()) { Name = "Copy and remove", Network = inner }],
                [new(0, 1, "files", "source")]);
            var result = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[1];
            var rows = PreviewTree.Format(result).Where(row => row.Name == "sample.txt").ToArray();
            Assert.Equal(throughRelatedCopies ? 2 : 1, rows.Length);
            Assert.All(rows, row => Assert.True(row.IsRemoved));
            var row = rows[^1];
            Assert.True(row.IsRemoved);
            Assert.False(row.IsPlanned);
            Assert.Equal("original", File.ReadAllText(path));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "out")));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void ShowsOutputPositionsWhenGroupingWouldHideTheOrder()
    {
        Assert.Equal(new[] { "Output order is numbered:", "Downloads/", "├─ Test/", "│  ├─ [1] first.jpg",
            "│  └─ [3] third.jpg", "└─ [2] second.jpg" },
            PreviewTree.Format([@"C:\Downloads\Test\first.jpg", @"C:\Downloads\second.jpg", @"C:\Downloads\Test\third.jpg"]).Select(row => row.Text));
    }

    [Fact]
    public void IdenticalPathsShowTheirOwnDuplicateFlags()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-duplicate-preview-");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "shared.txt"), "sample");
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = folder.FullName }),
                new("file-set-operations", 0, 0, new())], [new(0, 1, "files", "files"), new(0, 1, "files", "files-b")]);
            var result = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[1];
            Assert.Equal(new[] { " ( Duplicate = false )", " ( Duplicate = true )" },
                PreviewTree.Format(result).Where(row => row.Name == "shared.txt").Select(row => row.Suffix));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task LatestPreviewCanFinishWhileSupersededIoIsStillBlocked()
    {
        var runner = new PreviewRunner();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var old = new CancellationTokenSource();
        var slow = runner.RunAsync(_ =>
        {
            entered.SetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            return "old";
        }, old.Token);

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            old.Cancel();
            var latest = await runner.RunAsync(_ => "new", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("new", latest);
            Assert.False(slow.IsCompleted);
        }
        finally
        {
            release.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow);
        }
    }

    [Fact]
    public async Task RunnerPreservesWorkerErrorsAndRecoversForNewRequests()
    {
        var runner = new PreviewRunner();
        var error = new IOException("Cannot read folder.");
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() =>
            runner.RunAsync<int>(_ => throw error, CancellationToken.None)));
        Assert.Equal(1, await runner.RunAsync(_ => 1, CancellationToken.None));
    }
}
