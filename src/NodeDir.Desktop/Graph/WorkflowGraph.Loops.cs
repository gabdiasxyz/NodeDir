using System.IO;
using System.Windows;

namespace NodeDir.Desktop;

public sealed partial class WorkflowGraph
{
    internal NodeCard AddLoop(string paletteId, Point location)
    {
        EnsureLoopInsertionAllowed();
        var counted = paletteId == NodePaletteCatalog.ForLoop;
        var type = paletteId == NodePaletteCatalog.ForEachGroup ? "File Groups" : "Files";
        var id = Guid.NewGuid();
        var start = Add(counted ? ForLoopInNode.Id : ForEachInNode.Id, default, true);
        Add(counted ? ForLoopMetadataNode.Id : ForEachMetadataNode.Id, new Vector(0, counted ? 200 : 150), false);
        var end = Add(counted ? ForLoopOutNode.Id : ForEachOutNode.Id, new Vector(266, 0), true);
        if (!counted)
            Connect(start.Output, end.Input);
        return start;

        NodeCard Add(string kind, Vector offset, bool typed)
        {
            var parameters = NodeRegistry.Get(kind).Parameters.ToDictionary(p => p.Id, p => p.DefaultValue);
            if (typed && !counted)
                parameters[ForEachInNode.Type] = type;
            return AddSaved(new(kind, location.X, location.Y, parameters, LoopId: id), offset);
        }
    }

    private bool ContainsLoops => Nodes.Any(node => node.LoopId.HasValue || node.Network?.ContainsLoops == true);

    private void EnsureLoopInsertionAllowed()
    {
        // Even disconnected descendants make their owning subnet contain a loop.
        for (var child = this; child.ParentNetwork is { } parent; child = parent)
        {
            if (!parent.Nodes.Any(node => node.LoopId.HasValue))
                continue;
            var owner = parent.Nodes.First(node => node.Network == child);
            var index = parent.Nodes.IndexOf(owner);
            if (LoopScopes.Analyze(parent.CaptureData(), validateIterations: false).Any(scope => scope.Members.Contains(index)))
                throw new InvalidDataException("Nested or overlapping loops are not supported. Add the loop outside the enclosing loop body.");
        }
    }

    internal NodeCard[] IncludeSelectedLoopBodies(IEnumerable<NodeCard> picked)
    {
        var included = picked.ToHashSet();
        var loopIds = included.Where(node => node.LoopId.HasValue).Select(node => node.LoopId).ToHashSet();
        if (loopIds.Count > 0)
            foreach (var loop in LoopScopes.Analyze(this.CaptureData(), validateIterations: false))
                if (loopIds.Contains(_nodes[loop.In].LoopId))
                    included.UnionWith(loop.Members.Select(index => _nodes[index]));
        return _nodes.Where(included.Contains).ToArray();
    }

    internal GraphData CaptureClipboardData(NodeCard[] selection)
    {
        var data = this.CaptureData(selection);
        var indexes = selection.Select((node, index) => (node, index)).ToDictionary(entry => entry.node, entry => entry.index);
        var nodes = data.Nodes.ToList();
        var links = data.Links.ToList();
        foreach (var wire in Links)
        {
            if (!FeedsLoopValue(wire) || !indexes.TryGetValue(wire.To.Node, out var target) ||
                indexes.ContainsKey(wire.From.Node) || wire.From.Type == PortType.String)
                continue;

            // Preserve the wire-derived type without carrying over data or evaluating the
            // original supplier. These unconfigured nodes fail until filled or replaced.
            var kind = wire.From.Type switch
            {
                PortType.Number or PortType.Boolean => "variable",
                PortType.Files => "file-set-operations",
                PortType.FileGroups => "group-set-operations",
                _ => throw new InvalidDataException("The selected For Loop has an unsupported VALUE type.")
            };
            var definition = NodeRegistry.Get(kind);
            var parameters = definition.Parameters.ToDictionary(p => p.Id, p => p.DefaultValue);
            var start = data.Nodes[target];
            var anchor = new SavedNode(kind, start.X - 260, start.Y, parameters,
                VariableType: definition.HasVariableOutput ? wire.From.Type : PortType.String);
            links.Add(new(nodes.Count, target, GraphPorts.Outputs(anchor)[0].Id, wire.To.Id));
            nodes.Add(anchor);
        }
        return new(nodes.ToArray(), links.ToArray());
    }

    private static bool FeedsLoopValue(NodeLink link) => ForLoopInNode.IsValuePort(link.To.Node.Definition.Id, link.To.Id);

    internal void ApplyLoopPortTypes(GraphData data)
    {
        foreach (var (index, type) in GraphPorts.ResolveLoopTypes(data))
        {
            var node = _nodes[index];
            node.Output.SetType(type);
            if (node.Definition.Id == ForLoopInNode.Id)
                node.OutputPort(ForEachInNode.Previous)!.SetType(type);
            else
                node.Input.SetType(type);
        }
    }

    private void RefreshLoopPortTypes()
    {
        ApplyLoopPortTypes(this.CaptureData());
        // Update the whole chain before pruning: Item -> Result remains compatible
        // when both ends change, as do polymorphic inputs on other blocks.
        RemoveLinks(link => !link.To.AcceptsSource(link.From));
    }
}
