using System.Windows;

namespace NodeDir.Desktop;

internal static class ProjectFile
{
    public static (WorkflowGraph Graph, ProjectOptions Options) Load(string path) => Load(path, out _);

    public static (WorkflowGraph Graph, ProjectOptions Options) Load(string path, out bool subnetExport)
    {
        var (data, options, _) = Core.ProjectFile.Load(path);
        subnetExport = data.IsSubnetExport;
        var graph = new WorkflowGraph();
        data.Insert(graph, default);
        return (graph, options);
    }

    public static GraphData Save(string path, WorkflowGraph graph, ProjectOptions options, string? pathBase = null,
        bool preserveAlias = true, bool subnetExport = false) =>
        Core.ProjectFile.Save(path, graph.CaptureData(), options, pathBase, preserveAlias, subnetExport);
}

internal static class GraphPresentation
{
    public static void ApplyWorkingPaths(this GraphData data, WorkflowGraph graph)
    {
        for (var i = 0; i < data.Nodes.Length; i++)
        {
            var saved = data.Nodes[i];
            var card = graph.Nodes[i];
            card.SetParameters(saved.Parameters);
            card.EncodedFolderPath = saved.EncodedFolderPath;
            if (saved.Network is { } network && card.Network is { } child)
                network.ApplyWorkingPaths(child);
        }
    }

    public static GraphData CaptureData(this WorkflowGraph graph, IEnumerable<NodeCard>? selection = null)
    {
        var nodes = (selection ?? graph.Nodes).ToArray();
        var indexes = nodes.Select((node, index) => (node, index)).ToDictionary(x => x.node, x => x.index);
        return new(nodes.Select(n => n.CaptureNode()).ToArray(),
            graph.Links.Where(l => indexes.ContainsKey(l.From.Node) && indexes.ContainsKey(l.To.Node))
                .Select(l => new SavedLink(indexes[l.From.Node], indexes[l.To.Node], l.From.Id, l.To.Id)).ToArray());
    }

    public static NodeCard[] Insert(this GraphData data, WorkflowGraph graph, Vector offset)
    {
        var staged = new WorkflowGraph { Depth = graph.Depth };
        var inserted = data.Nodes.Select(saved => staged.AddSaved(saved, offset)).ToArray();
        staged.ApplyInferredPortTypes(data);
        foreach (var link in data.Links)
            if (!staged.Connect(inserted[link.From].OutputPort(link.Source)!, inserted[link.To].InputPort(link.Target)!, validateScope: false))
                throw new InvalidOperationException("Could not attach a validated project connection.");
        return graph.Import(staged);
    }
}
