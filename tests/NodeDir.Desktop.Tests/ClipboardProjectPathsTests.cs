using System.IO;
using System.Windows;
using System.Windows.Controls;
using Nodify;

namespace NodeDir.Desktop.Tests;

public sealed class ClipboardProjectPathsTests
{
    [Fact]
    public async Task CrossProjectPasteRejectsComputedFoldersWithoutInsertingNodes()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { Verify(); completed.SetResult(); }
            catch (Exception error) { completed.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static void Verify()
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
