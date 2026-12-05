using System.IO;

namespace NodeDir.Desktop.Tests;

public sealed class VariableTests
{
    [Fact]
    public void SavingInAnotherFolderPreservesAConnectedRelativeSource()
    {
        using var folder = new TemporaryProjectFolder();
        var graph = new WorkflowGraph();
        var variable = graph.Add(NodeKind.Variable);
        variable.Value = "photos";
        var source = graph.Add(NodeKind.GoTo);
        Assert.True(graph.Connect(variable.Output, source.ValuePort));
        var photos = Directory.CreateDirectory(Path.Combine(folder.Path, "photos"));
        var photo = Path.Combine(photos.FullName, "photo.jpg");
        File.WriteAllText(photo, "photo");
        var destination = Directory.CreateDirectory(Path.Combine(folder.Path, "projects"));
        var path = Path.Combine(destination.FullName, "flow.ndir");

        ProjectFile.Save(path, graph, new(), folder.Path);
        var reopened = ProjectFile.Load(path).Graph;
        Assert.Equal(photo, Assert.Single(reopened.Capture(folder.Path, pathBase: destination.FullName)()[reopened.Nodes[1]].Files));
    }

    private sealed class TemporaryProjectFolder : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("nodedir-rebase-");
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }

    [Fact]
    public void TypedVariablesOverrideOnlyTheConnectedParametersAndRoundTrip()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-typed-");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "a.jpg"), "a");
            File.WriteAllText(Path.Combine(folder.FullName, "b.png"), "b");
            var graph = new WorkflowGraph();
            var extensionFilter = graph.Add(NodeKind.FilterByExtension);
            var range = graph.Add(NodeKind.SelectRange);
            var extension = graph.Add(NodeKind.Variable);
            extension.Value = ".png";
            var index = graph.Add(NodeKind.Variable);
            index.VariableType = PortType.Number;
            index.Value = "0";
            Assert.True(graph.Connect(extensionFilter.Output, range.Input));
            Assert.False(graph.Connect(index.Output, extensionFilter.ValuePort));
            Assert.True(graph.Connect(extension.Output, extensionFilter.ValuePort));
            Assert.True(graph.Connect(index.Output, range.ValuePort));
            Assert.True(graph.Connect(index.Output, range.EndPort));
            Assert.False(extensionFilter.ValuePort.IsEditable);
            var path = Path.Combine(folder.FullName, "flow.ndir");
            ProjectFile.Save(path, graph, new());
            var restored = ProjectFile.Load(path).Graph;
            Assert.Equal(4, restored.Links.Count);
            var output = restored.Capture(folder.FullName)()[restored.Nodes[1]];
            Assert.Equal("b.png", Path.GetFileName(Assert.Single(output.Files)));
            Assert.True(graph.Disconnect(extensionFilter.ValuePort));
            Assert.True(extensionFilter.ValuePort.IsEditable);
            Assert.Equal("a.jpg", Path.GetFileName(Assert.Single(graph.Capture(folder.FullName)()[range].Files)));
            index.VariableType = PortType.Boolean;
            Assert.Single(graph.Links);
            Assert.True(range.EndPort.IsEditable);
        }
        finally { folder.Delete(recursive: true); }
    }
    [Fact]
    public void ASharedStringKeepsItsLiteralWhenAlsoUsedAsARelativeFolder()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-variable-path-");
        try
        {
            var graph = new WorkflowGraph();
            var variable = graph.Add(NodeKind.Variable);
            variable.Value = ".jpg";
            var source = graph.Add(NodeKind.GoTo);
            var extensionFilter = graph.Add(NodeKind.FilterByExtension);
            var photos = folder.CreateSubdirectory(variable.Value);
            var photo = Path.Combine(photos.FullName, "photo.jpg");
            File.WriteAllText(photo, "photo");
            Assert.True(graph.Connect(variable.Output, source.ValuePort));
            Assert.True(graph.Connect(variable.Output, extensionFilter.ValuePort));
            Assert.True(graph.Connect(source.Output, extensionFilter.Input));
            var path = Path.Combine(folder.FullName, "typed.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            var reopened = ProjectFile.Load(path).Graph;
            var output = reopened.Capture(folder.FullName, pathBase: folder.FullName)();
            Assert.Equal(".jpg", output[reopened.Nodes[0]].Scalar);
            Assert.Equal(photo, Assert.Single(output[reopened.Nodes[2]].Files));

            var elsewhere = Path.Combine(folder.CreateSubdirectory("projects").FullName, "typed.ndir");
            Assert.Throws<InvalidDataException>(() => ProjectFile.Save(elsewhere, graph, new(), folder.FullName));
            Assert.False(File.Exists(elsewhere));
            Assert.Equal(".jpg", variable.Value);

            variable.Value = Path.GetPathRoot(folder.FullName)![..2] + ".jpg";
            Assert.True(Path.IsPathRooted(variable.Value));
            Assert.False(Path.IsPathFullyQualified(variable.Value));
            Assert.Throws<InvalidDataException>(() => ProjectFile.Save(elsewhere, graph, new(), folder.FullName));
            Assert.False(File.Exists(elsewhere));

            variable.Value = photos.FullName;
            ProjectFile.Save(path, graph, new(), folder.FullName);
            Assert.DoesNotContain(photos.FullName.Replace("\\", "\\\\"), File.ReadAllText(path));
            Assert.Equal(photos.FullName, ProjectFile.Load(path).Graph.Nodes[0].Value);
        }
        finally { folder.Delete(recursive: true); }
    }
}
