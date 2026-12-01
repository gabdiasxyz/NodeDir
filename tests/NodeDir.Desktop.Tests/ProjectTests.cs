using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using Nodify;

namespace NodeDir.Desktop.Tests;

public sealed class ProjectTests
{
    [Fact]
    public void RoundTripRestoresGraphAndPreferencesWithPortablePaths()
    {
        var directory = Directory.CreateTempSubdirectory("nodedir-project-");
        try
        {
            var file = Path.Combine(directory.FullName, "Test.ndir");
            var graph = new WorkflowGraph();
            var source = graph.Add(NodeKind.GoTo, new Point(12, 34));
            source.Value = Path.Combine(directory.FullName, "photos", "trip");
            var range = graph.Add(NodeKind.SelectRange);
            range.End = "9";
            Assert.True(graph.Connect(source.Output, range.Input));
            ProjectFile.Save(file, graph, new(true, false));
            Assert.Contains("photos/trip", File.ReadAllText(file));
            using (var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)))
            {
                var root = document.RootElement;
                Assert.Equal(3, root.GetProperty("version").GetInt32());
                var saved = root.GetProperty("graph");
                var nodes = saved.GetProperty("nodes");
                Assert.Equal("goto", nodes[0].GetProperty("kind").GetString());
                Assert.Equal("select-range", nodes[1].GetProperty("kind").GetString());
                Assert.Equal("9", nodes[1].GetProperty("parameters").GetProperty("end").GetString());
                Assert.Equal("files", saved.GetProperty("links")[0].GetProperty("source").GetString());
                Assert.Equal("files", saved.GetProperty("links")[0].GetProperty("target").GetString());
            }
            Assert.DoesNotContain(directory.FullName.Replace("\\", "\\\\"), File.ReadAllText(file));

            var restored = ProjectFile.Load(file);
            Assert.Equal(new ProjectOptions(true, false), restored.Options);
            Assert.Equal(source.Value, restored.Graph.Nodes[0].Value);
            Assert.Equal(source.Location, restored.Graph.Nodes[0].Location);
            Assert.Equal("9", restored.Graph.Nodes[1].End);
            Assert.Single(restored.Graph.Links);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void UnsupportedProjectFormatsAndRemovedNodeIdsAreRejected(int version)
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-legacy-");
        try
        {
            var path = Path.Combine(folder.FullName, "Legacy.ndir");
            var node = version < 3
                ? """{"kind":"GroupRange","value":"1","end":"9"}"""
                : """{"kind":"group-range","parameters":{"value":"1","end":"9"}}""";
            File.WriteAllText(path, $$$"""
                {"version":{{{version}}},"options":{},"graph":{"nodes":[{{{node}}}],"links":[]}}
                """);

            Assert.Throws<InvalidDataException>(() => ProjectFile.Load(path));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void PastingASelectionCopiesOnlyItsInternalLinksAndOffsetsTheNodes()
    {
        var source = new WorkflowGraph();
        var folder = source.Add(NodeKind.GoTo);
        var scan = source.Add(NodeKind.Scan);
        var sort = source.Add(NodeKind.Sort);
        source.Connect(folder.Output, scan.Input);
        source.Connect(scan.Output, sort.Input);
        var dest = new WorkflowGraph();

        var pasted = source.CaptureData([scan, sort]).Insert(dest, new Vector(20, 40));
        Assert.Equal(new Point(20, 40), pasted[0].Location);
        Assert.NotSame(scan, pasted[0]);
        var link = Assert.Single(dest.Links);
        Assert.Same(pasted[0], link.From.Node);
        Assert.Same(pasted[1], link.To.Node);
    }

    [Fact]
    public Task CrossProjectPasteRejectsComputedFoldersWithoutInsertingNodes() => RunOnSta(VerifyCrossProjectPaste);

    [Fact]
    public Task RejectedCollapseShowsANonModalErrorBanner() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            // Check the in-app surface before invoking the command, so a modal regression
            // on the original implementation cannot leave this test waiting for input.
            var banner = Assert.IsType<Border>(window.FindName("ErrorBanner"));
            Assert.Equal(Visibility.Collapsed, banner.Visibility);
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var branch = graph.Add("branch");
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(branch);
            var expected = Assert.Throws<InvalidDataException>(() => graph.Collapse([branch])).Message;
            ClickMenu(window, "Collapse");

            Assert.Equal(Visibility.Visible, banner.Visibility);
            Assert.Equal(VerticalAlignment.Bottom, banner.VerticalAlignment);
            Assert.False(banner.IsHitTestVisible);
            var text = Assert.IsType<TextBlock>(banner.Child);
            Assert.Collection(text.Inlines,
                prefix =>
                {
                    var label = Assert.IsType<Run>(prefix);
                    Assert.Equal("ERROR:", label.Text);
                    Assert.Equal(FontWeights.Bold, label.FontWeight);
                },
                message => Assert.Equal(" " + expected, Assert.IsType<Run>(message).Text));
            Assert.Same(branch, Assert.Single(graph.Nodes));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task OpeningMultipleProjectsReportsEachFailureAndOpensValidFiles() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("nodedir-open-batch-");
        var window = new MainWindow
        {
            ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000
        };
        try
        {
            var first = Path.Combine(fixture.FullName, "Broken First.ndir");
            var valid = Path.Combine(fixture.FullName, "Valid.ndir");
            var last = Path.Combine(fixture.FullName, "Broken Last.ndir");
            File.WriteAllText(first, "{");
            File.WriteAllText(last, "{");
            var graph = new WorkflowGraph();
            graph.Add("add");
            ProjectFile.Save(valid, graph, new());
            window.Show();

            window.OpenProjects([first, valid, last]);

            Assert.Equal("add", Assert.Single(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes).Definition.Id);
            Assert.Equal(2, Assert.IsType<ListBox>(window.FindName("ProjectTabs")).Items.Count);
            var message = Assert.IsType<Run>(window.FindName("ErrorBannerMessage"));
            Assert.Contains("Broken First.ndir", message.Text);
            PumpUntil(() => message.Text.Contains("Broken Last.ndir", StringComparison.Ordinal), TimeSpan.FromSeconds(6));
        }
        finally
        {
            window.Close();
            fixture.Delete(recursive: true);
        }
    });

    [Fact]
    public Task RepeatedErrorsRestartTheBannerLifetime() => RunOnSta(() =>
    {
        var window = new MainWindow
        {
            ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000
        };
        try
        {
            window.Show();
            var banner = Assert.IsType<Border>(window.FindName("ErrorBanner"));
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(graph.Add("branch"));

            ClickMenu(window, "Collapse");
            Assert.True(banner.HasAnimatedProperties);
            PumpUntil(() => banner.Opacity == 1, TimeSpan.FromSeconds(2));
            var elapsed = Stopwatch.StartNew();
            PumpUntil(() => elapsed.Elapsed >= TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(2));
            ClickMenu(window, "Collapse");

            // Check after the first notification would have expired, while the second is still holding.
            PumpUntil(() => elapsed.Elapsed >= TimeSpan.FromSeconds(3.45), TimeSpan.FromSeconds(3));
            Assert.Equal(Visibility.Visible, banner.Visibility);
            Assert.Equal(1, banner.Opacity);
            PumpUntil(() => banner.Opacity is > 0 and < 1, TimeSpan.FromSeconds(2));
            PumpUntil(() => banner.Visibility == Visibility.Collapsed, TimeSpan.FromSeconds(2));
            Assert.False(banner.HasAnimatedProperties);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task SavingKeepsUndoAndRedoUntilTheProjectIsClosed() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("nodedir-session-history-");
        var window = new MainWindow();
        try
        {
            var path = Path.Combine(fixture.FullName, "History.ndir");
            var graph = new WorkflowGraph();
            graph.Add("add");
            ProjectFile.Save(path, graph, new(AutomaticPreview: false));
            window.OpenProject(path);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(Current().Nodes[0]);
            Click("Copy");
            Click("Paste");
            Click("Paste");
            Assert.Equal(3, Current().Nodes.Count);
            Click("Undo");
            Assert.Equal(2, Current().Nodes.Count);
            Click("Save");
            Click("Undo");
            Assert.Single(Current().Nodes);
            Click("Redo");
            Assert.Equal(2, Current().Nodes.Count);
            Click("Redo");
            Assert.Equal(3, Current().Nodes.Count);
            Click("Undo");
            Assert.Equal(2, Current().Nodes.Count);
            Click("Save");
            Click("Close");
            window.OpenProject(path);

            Assert.Equal(2, Current().Nodes.Count);
            Click("Undo");
            Assert.Equal(2, Current().Nodes.Count);
            Click("Redo");
            Assert.Equal(2, Current().Nodes.Count);
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(new[] { "graph", "options", "version" }, document.RootElement.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal(3, document.RootElement.GetProperty("version").GetInt32());

            WorkflowGraph Current() => Assert.IsType<WorkflowGraph>(window.DataContext);
            void Click(string tag) => ClickMenu(window, tag);
        }
        finally { window.Close(); fixture.Delete(recursive: true); }
    });

    private static async Task RunOnSta(Action action)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); completed.SetResult(); }
            catch (Exception error) { completed.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        if (condition())
            return;
        var elapsed = Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) => { if (condition() || elapsed.Elapsed >= timeout) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(condition());
    }

    private static void ClickMenu(MainWindow window, string tag) =>
        Assert.IsType<Menu>(window.FindName("MainMenu")).Items.OfType<MenuItem>()
            .SelectMany(item => item.Items.OfType<MenuItem>()).Single(item => Equals(item.Tag, tag))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    private static void VerifyCrossProjectPaste()
    {
        var fixture = Directory.CreateTempSubdirectory("clipboard-paths-");
        var window = new MainWindow();
        try
        {
            var source = fixture.CreateSubdirectory("source");
            var target = fixture.CreateSubdirectory("target");
            File.WriteAllText(Path.Combine(source.CreateSubdirectory("data").FullName, "source.txt"), "source");
            File.WriteAllText(Path.Combine(target.CreateSubdirectory("data").FullName, "target.txt"), "target");
            var sourcePath = Path.Combine(source.FullName, "source.ndir");
            var targetPath = Path.Combine(target.FullName, "target.ndir");
            var graph = new WorkflowGraph();
            var concat = graph.Add("concat");
            concat.Value = "da";
            concat.Fields.Single(field => field.Definition.Id == "right").Value = "ta";
            var goTo = graph.Add("goto");
            Assert.True(graph.Connect(concat.Output, goTo.ValuePort));
            ProjectFile.Save(sourcePath, graph, new(AutomaticPreview: false), source.FullName);
            ProjectFile.Save(targetPath, new WorkflowGraph(), new(AutomaticPreview: false), target.FullName);

            window.OpenProject(sourcePath);
            var current = Assert.IsType<WorkflowGraph>(window.DataContext);
            var results = current.Capture(source.FullName, pathBase: source.FullName)();
            Assert.Equal("source.txt", Path.GetFileName(Assert.Single(results[current.Nodes[1]].Files)));
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var selection = editor.SelectedItems;
            Assert.NotNull(selection);
            foreach (var card in current.Nodes)
                selection.Add(card);
            ClickMenu(window, "Copy");

            window.OpenProject(targetPath);
            ClickMenu(window, "Paste");
            var banner = Assert.IsType<Border>(window.FindName("ErrorBanner"));
            Assert.Equal(Visibility.Visible, banner.Visibility);
            Assert.Contains("computed folder paths", Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
            var receiving = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.Empty(receiving.Nodes);
            Assert.Empty(receiving.Links);
        }
        finally
        {
            // The red case inserts nodes; avoid a Save Changes dialog during cleanup.
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            foreach (var tab in tabs.Items.Cast<object>())
                tab.GetType().GetMethod("MarkSaved")!.Invoke(tab, ["fixture"]);
            window.Close();
            fixture.Delete(recursive: true);
        }
    }
}
