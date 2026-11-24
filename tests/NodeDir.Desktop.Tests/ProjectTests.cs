using System.IO;
using System.Windows;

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
            var range = graph.Add(NodeKind.GroupRange);
            range.End = "9";
            Assert.True(graph.Connect(source.Output, range.Input));
            ProjectFile.Save(file, graph, new(true, false));
            Assert.Contains("photos/trip", File.ReadAllText(file));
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

        var pasted = GraphData.Capture(source, [scan, sort]).Insert(dest, new Vector(20, 40));
        Assert.Equal(new Point(20, 40), pasted[0].Location);
        Assert.NotSame(scan, pasted[0]);
        var link = Assert.Single(dest.Links);
        Assert.Same(pasted[0], link.From.Node);
        Assert.Same(pasted[1], link.To.Node);
    }
    [Fact]
    public void VersionOneProjectsStillOpenWithFileConnections()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-legacy-");
        try
        {
            var path = Path.Combine(folder.FullName, "Legacy.ndir");
            File.WriteAllText(path, """
                {"version":1,"options":{"automaticPreview":true},"graph":{
                    "nodes":[{"kind":"GoTo","x":0,"y":0,"value":".","end":"2","descending":false},
                             {"kind":"Scan","x":10,"y":0,"value":".jpg","end":"2","descending":false}],
                    "links":[{"from":0,"to":1}]}}
                """);
            var (graph, options) = ProjectFile.Load(path);
            Assert.True(options.AutomaticPreview);
            Assert.Equal(folder.FullName, graph.Nodes[0].Value);
            Assert.Same(graph.Nodes[1].Input, Assert.Single(graph.Links).To);
        }
        finally { folder.Delete(recursive: true); }
    }
}
