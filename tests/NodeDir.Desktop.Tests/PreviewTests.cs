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

    [Fact]
    public void WatchPlaceholdersAndRealFilesShareEachExtensionGroupInPreview()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-groups-");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "real.png"), "png fixture");
            File.WriteAllText(Path.Combine(folder.FullName, "real.txt"), "text fixture");
            var graph = new GraphData([new("watch-folder", 0, 0, new() { ["value"] = folder.FullName }),
                new("read-property", 0, 0, new() { ["value"] = "System.FileExtension", ["attribute"] = "Extension", ["type"] = "String" }),
                new("group-by-attribute", 0, 0, new() { ["attribute"] = "Extension" })],
                [new(0, 1, "files", "files"), new(1, 2, "files", "files")]);
            var result = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName, watchPlaceholders: "sample.png, sample.txt")[2];
            Assert.Null(result.Error);
            Assert.Equal(2, result.Groups.Count);
            var rows = PreviewTree.Groups(result).ToArray();
            Assert.Equal(new[] { "group: Extension_0", folder.Name + "/", "sample.png", "real.png", "",
                "group: Extension_1", folder.Name + "/", "sample.txt", "real.txt" }, rows.Select(row => row.Name));
            Assert.Equal(new[] { "sample.png", "sample.txt" }, rows.Where(row => row.IsPlaceholder).Select(row => row.Name));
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
    public void WatchPlaceholdersShowSyntheticMoveEffectsAndLeaveTheRealFileAndDefaultsUntouched()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-move-");
        try
        {
            var inbox = folder.CreateSubdirectory("input");
            var original = Path.Combine(inbox.FullName, "shared.txt");
            File.WriteAllText(original, "real contents");
            var move = SubnetTemplate.Move();
            move.Parameters["destination"] = "out";
            var graph = new GraphData([new("watch-folder", 0, 0, new() { ["value"] = "input" }), move,
                new("rename", 0, 0, new() { ["value"] = "^.+$", ["replacement"] = "changed" })],
                [new(0, 1, "files", "source"), new(1, 2, "moved", "files")]);
            var results = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName, watchPlaceholders: "shared.txt");
            var sampleRows = PreviewTree.Format(results[1]).Where(row => row.IsPlaceholder).ToArray();
            Assert.Contains(sampleRows, row => row.Name == "shared.txt" && row.IsPlanned);
            Assert.Contains(sampleRows, row => row.Name == "shared.txt" && row.IsRemoved);
            Assert.Contains(PreviewTree.Format(results[2]), row => row.Name == "changed.txt" && row.IsPlaceholder && row.IsChanged);
            Assert.Contains(PreviewTree.Format(results[0]), row => row.Name == "shared.txt" && row.IsPlaceholder && !row.IsPlanned && !row.IsRemoved);
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "out")));
            Assert.Equal("real contents", File.ReadAllText(original));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void PlaceholderVisibilityHidesOnlyTheSyntheticOccurrenceAndCanBeReenabledAfterCopy()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-visibility-");
        try
        {
            var inbox = folder.CreateSubdirectory("input");
            File.WriteAllText(Path.Combine(inbox.FullName, "shared.txt"), "real contents");
            var graph = new GraphData([new("watch-folder", 0, 0, new() { ["value"] = "input" }),
                new("set-placeholder-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String", ["value"] = "sample" }),
                new("placeholder-visibility", 0, 0, new() { ["value"] = "false" }),
                new("copy", 0, 0, new() { ["value"] = "out" }), new("placeholder-visibility", 0, 0, new() { ["value"] = "true" })],
                [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "files", "files"), new(3, 4, "files", "files")]);
            var results = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName, watchPlaceholders: "shared.txt");
            Assert.Equal(2, results[3].Files.Count);
            Assert.False(Assert.Single(PreviewTree.Format(results[3]), row => row.Name == "shared.txt").IsPlaceholder);
            var visible = PreviewTree.Format(results[4]).Where(row => row.Name == "shared.txt").ToArray();
            Assert.Equal(new[] { true, false }, visible.Select(row => row.IsPlaceholder));
            Assert.Equal(new[] { " ( Tag = sample )", "" }, visible.Select(row => row.Suffix));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "out")));
        }
        finally { folder.Delete(recursive: true); }
    }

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
            var rows = PreviewTree.Format(result).Where(row => row.Inline is not null).ToArray();
            Assert.Equal(["second.txt", "third.txt"], rows.Select(row => row.Name));
            Assert.All(rows, row =>
            {
                Assert.Equal(" ( Hash = [View] )", string.Concat(row.Inline!.Select(part => part.Text)));
                var full = Assert.Single(row.Inline!, part => part.Attribute is not null).Attribute!;
                Assert.Equal("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", full.Value);
                Assert.Equal(row.Name, full.Filename);
            });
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
