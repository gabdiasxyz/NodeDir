using System.IO;
using System.Diagnostics;
using NodeDir.Desktop;

namespace NodeDir.Desktop.Tests;

public sealed class GraphTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nodedir-").FullName;

    [Fact]
    public void ASecondBranchCannotRenameAReplacementFileThroughADirectoryJunction()
    {
        var real = Directory.CreateDirectory(Path.Combine(_folder, "real")).FullName;
        var alias = CreateJunction(real);
        File.WriteAllText(Path.Combine(real, "001.txt"), "first");
        File.WriteAllText(Path.Combine(real, "x.txt"), "second");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        source.Value = real;
        var aliasSource = graph.Add(NodeKind.GoTo);
        aliasSource.Value = alias;
        var sort = graph.Add(NodeKind.Sort);
        var first = graph.Add(NodeKind.Rename);
        first.Replacement = "{###}";
        var stale = graph.Add(NodeKind.Rename);
        stale.Replacement = "wrong_{###}";
        Assert.True(graph.Connect(source.Output, sort.Input));
        Assert.True(graph.Connect(sort.Output, first.Input));
        Assert.True(graph.Connect(aliasSource.Output, stale.Input));

        var preview = graph.Capture(_folder)();
        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Empty(preview[stale].Files);
        Assert.Empty(run[stale].Files);
        Assert.Equal("first", File.ReadAllText(Path.Combine(real, "000.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(real, "001.txt")));
        Assert.Empty(Directory.GetFiles(real, "wrong_*.txt"));
    }

    [Fact]
    public void CopyThenRenameNumbersTenPngsWithoutTouchingOriginals()
    {
        var sourceFolder = Directory.CreateDirectory(Path.Combine(_folder, "Screenshots")).FullName;
        var destination = Path.Combine(sourceFolder, "a");
        var originals = Enumerable.Range(1, 11).Select(i => $"screen_{i:D2}.png").ToArray();
        foreach (var name in originals)
            File.WriteAllText(Path.Combine(sourceFolder, name), name);
        File.WriteAllText(Path.Combine(sourceFolder, "ignored.jpg"), "ignored");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        source.Value = "Screenshots";
        var extensionFilter = graph.Add(NodeKind.FilterByExtension);
        extensionFilter.Value = ".png";
        var sort = graph.Add(NodeKind.Sort);
        var range = graph.Add(NodeKind.SelectRange);
        range.End = "9";
        var copy = graph.Add(NodeKind.Copy);
        copy.Value = "Screenshots/a";
        var rename = graph.Add(NodeKind.Rename);
        rename.Value = @"^screen_\d+$";
        rename.Replacement = "foto_{###}";
        var downstream = graph.Add(NodeKind.FilterByExtension);
        downstream.Value = ".png";
        var chain = new[] { source, extensionFilter, sort, range, copy, rename, downstream };
        foreach (var (from, to) in chain.Zip(chain.Skip(1)))
            Assert.True(graph.Connect(from.Output, to.Input));
        var project = Path.Combine(_folder, "Rename Screenshots.ndir");
        ProjectFile.Save(project, graph, new(), _folder);
        graph = ProjectFile.Load(project).Graph;
        var expected = Enumerable.Range(0, 10).Select(i => Path.Combine(destination, $"foto_{i:D3}.png")).ToArray();

        var preview = graph.Capture(_folder, pathBase: _folder)();
        Assert.Equal(expected, preview[graph.Nodes[6]].Files);
        Assert.All(expected, file => Assert.Contains(file, preview[graph.Nodes[6]].PlannedFiles!));
        Assert.False(Directory.Exists(destination));

        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Equal(expected, run[graph.Nodes[6]].Files);
        Assert.Equal(expected, Directory.GetFiles(destination).Order(StringComparer.Ordinal).ToArray());
        for (var i = 0; i < expected.Length; i++)
            Assert.Equal(originals[i], File.ReadAllText(expected[i]));
        foreach (var name in originals)
            Assert.Equal(name, File.ReadAllText(Path.Combine(sourceFolder, name)));
    }

    [Fact]
    public void RejectsCyclesSameDirectionAndInputsOnSources()
    {
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        var extensionFilter = graph.Add(NodeKind.FilterByExtension);
        var sort = graph.Add(NodeKind.Sort);
        Assert.True(graph.Connect(sort.Input, extensionFilter.Output));
        Assert.False(graph.Connect(sort.Output, extensionFilter.Input));
        Assert.False(graph.Connect(sort.Output, sort.Input));
        Assert.False(graph.Connect(extensionFilter.Output, sort.Output));
        Assert.False(graph.Connect(sort.Output, source.Input));
        Assert.Single(graph.Links);
    }

    [Fact]
    public void CapturingFreezesSettingsAndRewiringReplacesTheInput()
    {
        File.WriteAllText(Path.Combine(_folder, "photo.jpg"), "photo");
        var graph = new WorkflowGraph();
        var first = graph.Add(NodeKind.FilterByExtension);
        var second = graph.Add(NodeKind.FilterByExtension);
        second.Value = ".png";
        var range = graph.Add(NodeKind.SelectRange);
        graph.Connect(first.Output, range.Input);
        var captured = graph.Capture(_folder);
        graph.Connect(second.Output, range.Input);
        first.Value = ".png";

        Assert.Same(second, Assert.Single(graph.Links).From.Node);
        Assert.Single(captured()[range].Files);
        Assert.Empty(graph.Capture(_folder)()[range].Files);
        graph.Remove(second);
        Assert.Empty(graph.Links);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopyPreviewSkipsAnOutputAlreadyPlannedThroughADirectoryJunction(bool nestedDestination)
    {
        var real = Directory.CreateDirectory(Path.Combine(_folder, "real")).FullName;
        var alias = CreateJunction(real);
        var realDestination = nestedDestination ? Path.Combine(real, "new") : real;
        var aliasDestination = nestedDestination ? Path.Combine(alias, "new") : alias;
        var expected = Path.Combine(realDestination, "photo.txt");
        File.WriteAllText(Path.Combine(_folder, "photo.txt"), "original");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        var first = graph.Add(NodeKind.Copy);
        first.Value = realDestination;
        var second = graph.Add(NodeKind.Copy);
        second.Value = aliasDestination;
        Assert.True(graph.Connect(source.Output, first.Input));
        Assert.True(graph.Connect(source.Output, second.Input));

        var preview = graph.Capture(_folder)();
        Assert.Equal(expected, Assert.Single(preview[first].Files));
        Assert.Empty(preview[second].Files);
        Assert.True(Assert.Single(preview[second].Effect!.Diagnostics).Skipped);
        Assert.False(File.Exists(expected));

        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Equal(expected, Assert.Single(run[first].Files));
        Assert.Empty(run[second].Files);
        Assert.True(Assert.Single(run[second].Effect!.Diagnostics).Skipped);
        Assert.Equal("original", File.ReadAllText(expected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CachedDriveAliasSelectionCannotRenameAReplacementFile(bool extendedMutation)
    {
        File.WriteAllText(Path.Combine(_folder, "001.txt"), "first");
        File.WriteAllText(Path.Combine(_folder, "x.txt"), "second");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        source.Value = extendedMutation ? Extended(_folder) : _folder;
        var cached = graph.Add(NodeKind.GoTo);
        cached.Value = extendedMutation ? _folder : Extended(_folder);
        var rename = graph.Add(NodeKind.Rename);
        rename.Replacement = "{###}";
        var stale = graph.Add(NodeKind.Rename);
        stale.Replacement = "wrong_{###}";
        Assert.True(graph.Connect(source.Output, rename.Input));
        Assert.True(graph.Connect(cached.Output, stale.Input));

        var preview = graph.Capture(_folder)();
        Assert.Equal(new[] { Path.Combine(cached.Value, "001.txt"), Path.Combine(cached.Value, "x.txt") }, preview[cached].Files);
        Assert.Empty(preview[stale].Files);
        Assert.Equal("first", File.ReadAllText(Path.Combine(_folder, "001.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(_folder, "x.txt")));
        Assert.False(File.Exists(Path.Combine(_folder, "000.txt")));

        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Equal(new[] { Path.Combine(source.Value, "000.txt"), Path.Combine(source.Value, "001.txt") }, run[rename].Files);
        Assert.Empty(run[stale].Files);
        Assert.Equal(2, run[stale].Effect!.Diagnostics.Count);
        Assert.All(run[stale].Effect!.Diagnostics, diagnostic => Assert.Contains("already renamed", diagnostic.Reason));
        Assert.Equal("first", File.ReadAllText(Path.Combine(_folder, "000.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(_folder, "001.txt")));
        Assert.False(File.Exists(Path.Combine(_folder, "x.txt")));
        Assert.Empty(Directory.GetFiles(_folder, "wrong_*.txt"));
    }

    [Theory]
    [InlineData(@"\\nodedir.invalid\fixture\out")]
    [InlineData(@"\\?\UNC\nodedir.invalid\fixture\out")]
    [InlineData(@"//nodedir.invalid/fixture/out")]
    public void CopyRejectsNetworkDestinationsInBothModes(string destination)
    {
        // An empty local selection keeps this fixture off the network even without the guard.
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        var copy = graph.Add(NodeKind.Copy);
        copy.Value = destination;
        Assert.True(graph.Connect(source.Output, copy.Input));

        var preview = graph.Capture(_folder)()[copy];
        var run = graph.CaptureRun(_folder, default, _folder)()[copy];
        const string expected = "Copy does not support network destinations. Choose a local folder.";
        Assert.Equal(expected, preview.Error);
        Assert.Equal(expected, run.Error);
        Assert.False(preview.PreviewDeferred);
        Assert.Empty(preview.Files);
        Assert.Empty(run.Files);
    }

    private static string Extended(string path) => @"\\?\" + path;

    private string CreateJunction(string target)
    {
        var alias = Path.Combine(_folder, "alias");
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{alias}\" \"{target}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        mklink.WaitForExit();
        Assert.True(mklink.ExitCode == 0, mklink.StandardError.ReadToEnd());
        return alias;
    }

    public void Dispose()
    {
        var junction = new DirectoryInfo(Path.Combine(_folder, "alias"));
        if (junction.LinkTarget is not null)
            junction.Delete();
        Directory.Delete(_folder, recursive: true);
    }
}
