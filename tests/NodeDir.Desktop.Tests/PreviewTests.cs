using System.IO;
using NodeDir.Core;

namespace NodeDir.Desktop.Tests;

public sealed class PreviewTests
{
    [Fact]
    public void UsesNearestCommonFolderForOriginalAndPlannedPaths()
    {
        var lines = PreviewTree.Format([
            @"C:\Downloads\photo.jpg",
            @"c:\downloads\Test\photo.jpg",
            @"C:\Downloads\Test\notes.txt",
            @"C:\Downloads\second.jpg"
        ]);

        Assert.Equal(new[] { "Downloads/", "├─ photo.jpg", "├─ Test/", "│  ├─ photo.jpg", "│  └─ notes.txt", "└─ second.jpg" }, lines.Select(row => row.Text));
    }

    [Fact]
    public void ShowsOutputPositionsWhenGroupingWouldHideTheOrder()
    {
        Assert.Equal(new[] { "Output order is numbered:", "Downloads/", "├─ Test/", "│  ├─ [1] first.jpg",
            "│  └─ [3] third.jpg", "└─ [2] second.jpg" },
            PreviewTree.Format([@"C:\Downloads\Test\first.jpg", @"C:\Downloads\second.jpg", @"C:\Downloads\Test\third.jpg"]).Select(row => row.Text));
    }

    [Fact]
    public void KeepsSeparateDriveRootsWhenThereIsNoCommonFolder()
    {
        Assert.Equal(new[] { "C:/", "└─ Source/", "   └─ a.txt", "D:/", "└─ Target/", "   └─ a.txt" },
            PreviewTree.Format([@"C:\Source\a.txt", @"D:\Target\a.txt"]).Select(row => row.Text));
    }

    [Fact]
    public void EmptyOutputHasNoTree() => Assert.Empty(PreviewTree.Format([]));

    [Fact]
    public void FileWithoutAttributesHasNoSuffix()
    {
        var result = new NodeDir.Core.NodeResult([@"C:\Source\photo.png"]);
        var row = Assert.Single(PreviewTree.Format(result), row => row.Name == "photo.png");
        Assert.Empty(row.Suffix);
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
    public void FindDuplicatesRendersFlatFileRowsWithTheirHashesInPreview()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-find-duplicates-preview-");
        try
        {
            foreach (var name in new[] { "original.txt", "second.txt", "third.txt" })
                File.WriteAllText(Path.Combine(folder.FullName, name), "abc");
            var graph = new WorkflowGraph();
            var source = graph.Add(NodeKind.GoTo);
            source.Value = folder.FullName;
            var duplicates = graph.AddSaved(SubnetTemplate.FindDuplicates(), default);
            Assert.True(graph.Connect(source.Output, duplicates.InputPort("files")!));

            var result = graph.Capture(folder.FullName)()[duplicates].Ports["duplicates"];
            var rows = PreviewTree.Format(result).Where(row => row.Suffix.Length > 0).ToArray();
            Assert.Equal(["second.txt", "third.txt"], rows.Select(row => row.Name));
            Assert.All(rows, row => Assert.Equal(" ( Hash = BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD )", row.Suffix));
            Assert.Equal(3, folder.GetFiles().Length);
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
