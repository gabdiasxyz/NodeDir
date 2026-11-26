using System.Windows;

namespace NodeDir.Desktop;

internal static class ProjectFile
{
    public static (WorkflowGraph Graph, ProjectOptions Options) Load(string path)
    {
        var (data, options, _) = Core.ProjectFile.Load(path);
        var graph = new WorkflowGraph();
        data.Insert(graph, default);
        return (graph, options);
    }

    public static GraphData Save(string path, WorkflowGraph graph, ProjectOptions options, string? pathBase = null) =>
        Core.ProjectFile.Save(path, graph.CaptureData(), options, pathBase);
}

internal static class GraphPresentation
{
    public static GraphData CaptureData(this WorkflowGraph graph, IEnumerable<NodeCard>? selection = null)
    {
        var nodes = (selection ?? graph.Nodes).ToArray();
        var indexes = nodes.Select((node, index) => (node, index)).ToDictionary(x => x.node, x => x.index);
        return new(nodes.Select(n => new SavedNode(n.Definition.Id, n.Location.X, n.Location.Y, n.CaptureParameters(), n.VariableType)).ToArray(),
            graph.Links.Where(l => indexes.ContainsKey(l.From.Node) && indexes.ContainsKey(l.To.Node))
                .Select(l => new SavedLink(indexes[l.From.Node], indexes[l.To.Node], l.From.Id, l.To.Id)).ToArray());
    }

    public static NodeCard[] Insert(this GraphData data, WorkflowGraph graph, Vector offset)
    {
        var staged = new WorkflowGraph();
        var inserted = data.Nodes.Select(saved =>
        {
            var node = staged.Add(saved.Kind, new Point(saved.X, saved.Y) + offset);
            node.SetParameters(saved.Parameters);
            node.VariableType = saved.VariableType;
            return node;
        }).ToArray();
        foreach (var link in data.Links)
            if (!staged.Connect(inserted[link.From].Output, inserted[link.To].InputPort(link.Target)!))
                throw new InvalidOperationException("Could not attach a validated project connection.");
        return graph.Import(staged);
    }
}
