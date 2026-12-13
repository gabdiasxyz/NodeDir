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

    // History owns these snapshots and treats them as immutable. Ordinary captures never share
    // dictionaries with history: clipboard and dynamic-input editors can modify their copies.
    internal static GraphData CaptureHistoryData(this WorkflowGraph graph, GraphData? previous)
    {
        if (previous is null)
            return graph.CaptureData();

        var cards = graph.Nodes;
        var nodes = previous.Nodes.Length == cards.Count ? previous.Nodes : new SavedNode[cards.Count];
        for (var i = 0; i < cards.Count; i++)
        {
            var prior = i < previous.Nodes.Length ? previous.Nodes[i] : null;
            var current = cards[i].CaptureNode(prior);
            if (ReferenceEquals(nodes, previous.Nodes))
            {
                if (ReferenceEquals(current, prior)) continue;
                nodes = (SavedNode[])previous.Nodes.Clone();
            }
            nodes[i] = current;
        }

        if (SameLinks())
            return ReferenceEquals(nodes, previous.Nodes) ? previous : new(nodes, previous.Links);
        return new(nodes, CaptureLinks(graph, cards));

        bool SameLinks()
        {
            if (previous.Links.Length != graph.Links.Count) return false;
            for (var i = 0; i < previous.Links.Length; i++)
            {
                var old = previous.Links[i];
                var link = graph.Links[i];
                if ((uint)old.From >= cards.Count || (uint)old.To >= cards.Count ||
                    cards[old.From] != link.From.Node || cards[old.To] != link.To.Node ||
                    old.Source != link.From.Id || old.Target != link.To.Id)
                    return false;
            }
            return true;
        }
    }

    public static GraphData CaptureData(this WorkflowGraph graph, IEnumerable<NodeCard>? selection = null)
    {
        var nodes = (selection ?? graph.Nodes).ToArray();
        return new(nodes.Select(n => n.CaptureNode()).ToArray(), CaptureLinks(graph, nodes));
    }

    private static SavedLink[] CaptureLinks(WorkflowGraph graph, IReadOnlyList<NodeCard> nodes)
    {
        if (graph.Links.Count == 0) return [];
        var indexes = new Dictionary<NodeCard, int>(nodes.Count);
        for (var i = 0; i < nodes.Count; i++)
            indexes.Add(nodes[i], i);
        var links = new List<SavedLink>();
        foreach (var link in graph.Links)
            if (indexes.TryGetValue(link.From.Node, out var from) && indexes.TryGetValue(link.To.Node, out var to))
                links.Add(new(from, to, link.From.Id, link.To.Id));
        return links.ToArray();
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
