using System.IO;
using NodeDir.Desktop;

namespace NodeDir.Desktop.Tests;

public sealed class GraphTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nodedir-").FullName;

    [Fact]
    public void ConnectedNodesEvaluateActualFilesWithoutMutatingThem()
    {
        foreach (var name in new[] { "b.jpg", "a.JPG", "c.txt" })
            File.WriteAllText(Path.Combine(_folder, name), name);

        var graph = new WorkflowGraph();
        var range = graph.Add(NodeKind.GroupRange);
        var sort = graph.Add(NodeKind.Sort);
        var scan = graph.Add(NodeKind.Scan);
        var source = graph.Add(NodeKind.GoTo);
        source.Value = _folder;
        sort.Descending = true;
        range.End = "0";
        Assert.True(graph.Connect(source.Output, scan.Input));
        Assert.True(graph.Connect(scan.Output, sort.Input));
        Assert.True(graph.Connect(sort.Output, range.Input));

        var results = graph.Capture(_folder)();
        Assert.Equal(3, results[source].Files.Count);
        Assert.Equal(2, results[scan].Files.Count);
        Assert.Equal("b.jpg", Path.GetFileName(results[sort].Files[0]));
        Assert.Equal("b.jpg", Path.GetFileName(Assert.Single(results[range].Files)));
        Assert.Equal(3, Directory.GetFiles(_folder).Length);
    }

    [Fact]
    public void RejectsCyclesSameDirectionAndInputsOnSources()
    {
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        var scan = graph.Add(NodeKind.Scan);
        var sort = graph.Add(NodeKind.Sort);
        Assert.True(graph.Connect(sort.Input, scan.Output));
        Assert.False(graph.Connect(sort.Output, scan.Input));
        Assert.False(graph.Connect(sort.Output, sort.Input));
        Assert.False(graph.Connect(scan.Output, sort.Output));
        Assert.False(graph.Connect(sort.Output, source.Input));
        Assert.Single(graph.Links);
    }

    [Fact]
    public void EmptyBranchDoesNotFallBackAndErrorsStayOnTheirBranch()
    {
        File.WriteAllText(Path.Combine(_folder, "photo.jpg"), "photo");
        var graph = new WorkflowGraph();
        var scan = graph.Add(NodeKind.Scan);
        scan.Value = ".png";
        var empty = graph.Add(NodeKind.GroupRange);
        graph.Connect(scan.Output, empty.Input);
        var broken = graph.Add(NodeKind.GroupRange);
        broken.Value = "-1";
        var blocked = graph.Add(NodeKind.Sort);
        graph.Connect(broken.Output, blocked.Input);

        var results = graph.Capture(_folder)();
        Assert.Empty(results[empty].Files);
        Assert.Null(results[empty].Error);
        Assert.NotNull(results[broken].Error);
        Assert.Contains("upstream", results[blocked].Error);
    }

    [Fact]
    public void CapturingFreezesSettingsAndRewiringReplacesTheInput()
    {
        File.WriteAllText(Path.Combine(_folder, "photo.jpg"), "photo");
        var graph = new WorkflowGraph();
        var first = graph.Add(NodeKind.Scan);
        var second = graph.Add(NodeKind.Scan);
        second.Value = ".png";
        var range = graph.Add(NodeKind.GroupRange);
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

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
