using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using NodeDir.Core;
using Nodify;

namespace NodeDir.Desktop.Tests;

public sealed class PreviewTests
{
    [Fact]
    public async Task CompareFoldersPreviewShowsSecondaryOutputsWhenOnlyAIsEmpty()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try
            {
                VerifyPreview();
                completed.SetResult();
            }
            catch (Exception error) { completed.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(15));

        static void VerifyPreview()
        {
            var folder = Directory.CreateTempSubdirectory("nodedir-compare-preview-");
            try
            {
                var a = folder.CreateSubdirectory("A");
                var b = folder.CreateSubdirectory("B");
                File.WriteAllText(Path.Combine(a.FullName, "shared.txt"), "from A");
                File.WriteAllText(Path.Combine(b.FullName, "shared.txt"), "from B");
                File.WriteAllText(Path.Combine(b.FullName, "b-only.txt"), "only B");
                var graph = new WorkflowGraph();
                var compare = graph.Add("compare-folders");
                compare.Fields.Single(field => field.Definition.Id == "folder-a").Value = a.FullName;
                compare.Fields.Single(field => field.Definition.Id == "folder-b").Value = b.FullName;
                var passThrough = graph.Add("null");
                Assert.True(graph.Connect(compare.ExtraOutputs.Single(port => port.Id == "only-b"), passThrough.Input));
                var path = Path.Combine(folder.FullName, "Compare.ndir");
                ProjectFile.Save(path, graph, new(AutomaticPreview: true), folder.FullName);

                var window = new MainWindow(new(), shortcutPath: Path.Combine(folder.FullName, "shortcuts.json"),
                    preferencesPath: Path.Combine(folder.FullName, "preferences.json"));
                try
                {
                    window.OpenProject(path);
                    var active = Assert.IsType<WorkflowGraph>(window.DataContext);
                    var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
                    var status = Assert.IsType<TextBlock>(window.FindName("PreviewStatus"));
                    var files = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
                    var preview = Assert.IsType<MenuItem>(window.FindName("RunButton"));
                    window.Measure(new Size(1300, 800));
                    window.Arrange(new Rect(0, 0, 1300, 800));
                    Select(active.Nodes[1]);
                    Assert.Contains("Run Preview", status.Text);
                    preview.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, preview));

                    var elapsed = Stopwatch.StartNew();
                    while (files.Items.Count == 0 && elapsed.Elapsed < TimeSpan.FromSeconds(5))
                    {
                        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                        Thread.Sleep(10);
                    }
                    Assert.Equal(new[] { "B/", "b-only.txt" }, RowNames());

                    Select(active.Nodes[0]);
                    Assert.NotEqual("No matching files", status.Text);
                    Assert.Equal(new[] { "Only A (0)", "Only B (1)", "B/", "b-only.txt", "Common A (1)", "A/",
                        "shared.txt", "Common B (1)", "B/", "shared.txt" }, RowNames());

                    IEnumerable<string> RowNames() => files.Items.Cast<PreviewRow>().Select(row => row.Name);

                    void Select(NodeCard node)
                    {
                        var selection = editor.SelectedItems!;
                        var removed = selection.Cast<object>().ToArray();
                        selection.Clear();
                        selection.Add(node);
                        editor.SelectedItem = node;
                        // An unshown editor has no native selection event source.
                        editor.RaiseEvent(new SelectionChangedEventArgs(Selector.SelectionChangedEvent, removed, new object[] { node }));
                    }
                }
                finally { window.Close(); }
            }
            finally { folder.Delete(recursive: true); }
        }
    }

    [Theory]
    [InlineData("[]", "Valid (0)", "Invalid (1)")]
    [InlineData("{}", "Valid (1)", "Invalid (0)")]
    [InlineData(null, "Valid (0)", "Invalid (0)")]
    public async Task ValidateJsonPreviewShowsBothFilePartitions(string? json, string validLabel, string invalidLabel)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try { VerifyPreview(); completed.SetResult(); }
            catch (Exception error) { completed.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        void VerifyPreview()
        {
            var fixture = Directory.CreateTempSubdirectory("validate-json-preview-");
            var window = new MainWindow(new(), startupArguments: [], shortcutPath: Path.Combine(fixture.FullName, "keys.json"));
            try
            {
                var path = Path.Combine(fixture.CreateSubdirectory("input").FullName, "example.json");
                if (json is not null) File.WriteAllText(path, json);
                var graph = new WorkflowGraph();
                var source = graph.Add(NodeKind.GoTo);
                source.Value = "input";
                var validate = graph.Add("validate-json");
                validate.Fields.Single(field => field.Definition.Id == "schema").Value = "{\"type\":\"object\"}";
                Assert.True(graph.Connect(source.Output, validate.Input));
                var project = Path.Combine(fixture.FullName, "project.ndir");
                ProjectFile.Save(project, graph, new(AutomaticPreview: false), fixture.FullName);
                window.OpenProject(project);

                var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
                var selected = Assert.IsType<WorkflowGraph>(window.DataContext).Nodes[1];
                editor.SelectedItem = selected;
                editor.RaiseEvent(new SelectionChangedEventArgs(Selector.SelectionChangedEvent, Array.Empty<NodeCard>(), new[] { selected }));
                var status = Assert.IsType<TextBlock>(window.FindName("PreviewStatus"));
                Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                timer.Tick += (_, _) =>
                {
                    if (status.Text is "1 file" or "No matching files" or "Output unavailable" || elapsed.Elapsed > TimeSpan.FromSeconds(5))
                        frame.Continue = false;
                };
                timer.Start();
                try { Dispatcher.PushFrame(frame); }
                finally { timer.Stop(); }

                Assert.Equal(json is null ? "No matching files" : "1 file", status.Text);
                var rows = Assert.IsType<ListBox>(window.FindName("PreviewFiles")).Items.Cast<PreviewRow>().Select(row => row.Name)
                    .Where(name => name == "example.json" || name.StartsWith("Valid (", StringComparison.Ordinal) || name.StartsWith("Invalid (", StringComparison.Ordinal));
                Assert.Equal(json switch { "[]" => [validLabel, invalidLabel, "example.json"], "{}" => [validLabel, "example.json", invalidLabel], _ => [validLabel, invalidLabel] }, rows);
                if (json is not null) Assert.Equal(json, File.ReadAllText(path));
            }
            finally { window.Close(); fixture.Delete(recursive: true); }
        }
    }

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
