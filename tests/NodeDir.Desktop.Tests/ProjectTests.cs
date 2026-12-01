using System.IO;
using System.Windows;
using System.Windows.Controls;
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
            void Click(string tag) => Assert.IsType<Menu>(window.FindName("MainMenu")).Items.OfType<MenuItem>()
                .SelectMany(item => item.Items.OfType<MenuItem>()).Single(item => Equals(item.Tag, tag))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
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
            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            var copy = menu.Items.OfType<MenuItem>().SelectMany(section => section.Items.OfType<MenuItem>())
                .Single(item => Equals(item.Tag, "Copy"));
            copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            window.OpenProject(targetPath);
            Exception? error = null;
            window.PasteNodes(failure => error = failure);
            Assert.Contains("computed folder paths", Assert.IsType<InvalidDataException>(error).Message);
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
