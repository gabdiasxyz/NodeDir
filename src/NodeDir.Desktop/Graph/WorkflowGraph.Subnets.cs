using System.IO;
using System.Windows;

namespace NodeDir.Desktop;

public sealed partial class WorkflowGraph
{
    internal int Depth { get; init; }
    private WorkflowGraph? ParentNetwork { get; set; }
    private bool HasConditionalRouting => Nodes.Any(HasConditionalOutputs);

    private static bool HasConditionalOutputs(NodeCard node) => node.Definition.Id == BranchNode.Id ||
        node.Definition.GatesOutputsByResult || node.Network?.HasConditionalRouting == true;

    private bool IsConnectedToConditionalRouting(IEnumerable<NodeCard> selection, NodeCard? containingSubnet = null)
    {
        if (ConnectedNodes(selection).Any(node => node != containingSubnet && HasConditionalOutputs(node)))
            return true;

        // A parent gate can disable this entire subnet, even without a gate on this canvas.
        return ParentNetwork is { } parent && parent.Nodes.FirstOrDefault(node => node.Network == this) is { } owner &&
            parent.IsConnectedToConditionalRouting([owner], containingSubnet: owner);
    }

    private bool UsesConditionalSchedule => ParentNetwork?.UsesConditionalSchedule ?? HasConditionalRouting;

    private static bool MayAffectExecutionOrder(NodeCard node) =>
        node.Boundary is not null || // A boundary can reach file operations on another canvas, even through a scalar port.
        node.Inputs.Concat(node.Outputs).Any(port => port.Type.IsFileFlow()) ||
        (node.Network is { } child ? child.Nodes.Any(MayAffectExecutionOrder) : node.Definition.HasEffects || node.Definition.ReportsNotice);

    private IEnumerable<NodeCard> ConnectedNodes(IEnumerable<NodeCard> selection)
    {
        var neighbors = Links.SelectMany(link => new[]
        {
            (From: link.From.Node, To: link.To.Node), (From: link.To.Node, To: link.From.Node)
        }).ToLookup(link => link.From, link => link.To);
        var pending = new Stack<NodeCard>(selection);
        var visited = new HashSet<NodeCard>();
        while (pending.TryPop(out var node))
        {
            if (!visited.Add(node))
                continue;
            yield return node;
            foreach (var neighbor in neighbors[node])
                pending.Push(neighbor);
        }
    }

    internal NodeCard AddSaved(SavedNode saved, Vector offset)
    {
        if (ParentNetwork is not null && saved.Network?.HasLoops == true)
            EnsureLoopInsertionAllowed();
        var node = CreateCard(saved, offset);
        Attach(node);
        return node;
    }

    private NodeCard CreateCard(SavedNode saved, Vector offset)
    {
        WorkflowGraph? child = null;
        if (saved.Network is { } network)
        {
            child = new() { Depth = Depth + 1 };
            network.Insert(child, default);
        }
        return new(saved, child) { Location = new Point(saved.X, saved.Y) + offset };
    }

    internal NodeCard AddBoundary(string kind, string label, PortType type, Point location, NodeParameter? parameter = null)
    {
        if (kind is not (GraphPorts.Input or GraphPorts.Output))
            throw new ArgumentException("Expected Input or Output.", nameof(kind));
        if (Depth == 0 && kind == GraphPorts.Input)
            ProjectParameterNames.Add(InputNames(), label);
        var port = new BoundaryPort(Depth == 0 ? NewPortId() : parameter?.Id ?? NewPortId(), label, type,
            Depth == 0 ? null : parameter)
        { DefaultFromPromotion = Depth == 0 && parameter is not null && type == PortType.String };
        Dictionary<string, string> settings = new();
        if (Depth == 0 && parameter is not null)
            settings[InputNode.DefaultValue] = parameter.DefaultValue;
        return AddSaved(new(kind, location.X, location.Y, settings, Port: port), default);
    }

    internal void RefreshSubnet(NodeCard subnet)
    {
        subnet.RefreshInterface();
        RemoveLinks(link => (link.From.Node == subnet && subnet.OutputPort(link.From.Id) != link.From) ||
            (link.To.Node == subnet && subnet.InputPort(link.To.Id) != link.To));
    }

    internal void PromoteRoot(NodeField field, string? name = null)
    {
        var target = field.Port;
        if (Depth != 0 || !_nodes.Contains(target.Node) || !field.Definition.Connectable ||
            field.Definition.AcceptsAnyValueType || !target.IsEditable || target.Node.Definition.Id == GraphPorts.Input)
            throw new InvalidDataException("Choose an unconnected, wireable parameter to promote.");
        var parameter = field.Definition with { Label = name ?? field.Definition.Label, DefaultValue = field.Value };
        var input = AddBoundary(GraphPorts.Input, parameter.Label, target.Type, target.Node.Location - new Vector(240, 0), parameter);
        Connect(input.Output, target);
    }

    internal void Promote(NodeCard subnet, NodePort target, string? name = null)
    {
        if (!_nodes.Contains(subnet) || subnet.Network is not { } child || !child.Nodes.Contains(target.Node) ||
            target.Node.Fields.FirstOrDefault(f => f.Port == target) is not { Definition.Connectable: true } field ||
            !target.IsEditable)
            throw new InvalidDataException("Choose an unconnected, wireable parameter to promote.");
        if (field.Definition.AcceptsAnyValueType)
            throw new InvalidDataException("Cannot promote a polymorphic input to a subnet parameter.");
        var label = child.PromotionLabel(field.Definition.Label, name);
        var parameter = field.Definition with { Id = NewPortId(), Label = label, DefaultValue = field.Value, TypeSelector = null };
        var input = child.AddBoundary(GraphPorts.Input, parameter.Label, parameter.Type,
            target.Node.Location - new Vector(240, 0), parameter);
        child.Connect(input.Output, target);
        RefreshSubnet(subnet);
    }

    private HashSet<string> InputNames() => _nodes.Where(node => node.Definition.Id == GraphPorts.Input)
        .Select(node => ProjectInputs.Name(node.Boundary!.Label)).ToHashSet(StringComparer.Ordinal);

    private string PromotionLabel(string defaultLabel, string? name)
    {
        var names = InputNames();
        var label = name ?? defaultLabel;
        var normalized = ProjectInputs.Name(label);
        if (name is null && normalized.Length > 0)
            for (var suffix = 2; names.Contains(ProjectInputs.Name(label)); suffix++)
            {
                label = $"{defaultLabel} {suffix}";
                // A legacy label can have an unmatched '(' that hides a suffix from the CLI.
                if (ProjectInputs.Name(label) == normalized)
                    label = $"{suffix} {defaultLabel}";
            }
        ProjectParameterNames.Add(names, label);
        return label;
    }

    internal NodeCard Collapse(IEnumerable<NodeCard> selection)
    {
        var picked = selection.ToHashSet();
        var cards = _nodes.ToArray();
        var indexes = Enumerable.Range(0, cards.Length).Where(i => picked.Contains(cards[i])).ToArray();
        if (indexes.Length == 0 || indexes.Any(i => cards[i].Boundary is not null))
            throw new InvalidDataException("Select one or more nodes other than Input or Output.");
        var selectedCards = indexes.Select(i => cards[i]);
        if (ConnectedNodes(selectedCards).Any(node => node.LoopId.HasValue || node.Network?.CaptureData().HasLoops == true))
            throw new InvalidDataException("Cannot collapse a connected part of the graph containing a loop.");
        if (IsConnectedToConditionalRouting(selectedCards))
            throw new InvalidDataException("Cannot collapse nodes in a branch containing a Branch or On Failure node. Select nodes outside that branch.");
        var conditional = UsesConditionalSchedule;
        // Conditional routing anywhere in the project changes execution to terminal scheduling. A new
        // subnet can delay file work even in a disconnected component; the eager order check
        // cannot establish safety there. Isolated scalar work cannot reschedule file operations.
        if (conditional && ConnectedNodes(selectedCards).Any(MayAffectExecutionOrder))
            throw new InvalidDataException("Cannot guarantee the workflow execution order after collapsing these nodes in a project with a Branch or On Failure node. Select nodes independent of file operations and subnet boundaries.");
        var original = this.CaptureData();
        var inside = indexes.Select(i => original.Nodes[i]).ToList();
        var innerIndex = indexes.Select((outer, i) => (outer, i)).ToDictionary(p => p.outer, p => p.i);
        var outerCards = cards.Where(n => !picked.Contains(n)).ToList();
        var position = indexes[0];
        var outerIndex = cards.Select((node, i) => (node, i)).Where(p => !picked.Contains(p.node))
            .Select((p, i) => (p.i, mapped: i < position ? i : i + 1)).ToDictionary(p => p.i, p => p.mapped);
        var outerLinks = new List<SavedLink>();
        var innerLinks = new List<SavedLink>();
        var values = new Dictionary<string, string>();
        var exports = new Dictionary<(int, string), string>();
        var origin = new Point(inside.Min(n => n.X), inside.Min(n => n.Y));
        var right = inside.Max(n => n.X) + 240;
        var inputCount = 0;
        var outputCount = 0;
        foreach (var link in original.Links)
        {
            var fromInside = innerIndex.TryGetValue(link.From, out var from);
            var toInside = innerIndex.TryGetValue(link.To, out var to);
            if (fromInside && toInside)
                innerLinks.Add(link with { From = from, To = to });
            else if (!fromInside && !toInside)
                outerLinks.Add(link with { From = outerIndex[link.From], To = outerIndex[link.To] });
            else if (toInside)
            {
                var target = GraphPorts.Inputs(original.Nodes[link.To]).Single(p => p.Id == link.Target);
                if (target.AcceptsAnyType || target.AcceptsAnyValueType || target.Parameter?.AcceptsAnyValueType == true)
                    throw new InvalidDataException("Cannot create a subnet boundary for a polymorphic input. Select its source node too.");
                var id = $"in-{++inputCount}";
                NodeParameter? parameter = null;
                if (target.Parameter is { } setting)
                {
                    values[id] = original.Nodes[link.To].Parameters[link.Target];
                    parameter = setting with { Id = id, DefaultValue = values[id], TypeSelector = null };
                }
                innerLinks.Add(new(inside.Count, to, GraphPorts.Boundary, link.Target));
                inside.Add(new(GraphPorts.Input, origin.X - 240, origin.Y + (inputCount - 1) * 100, new(),
                    Port: new(id, target.Label, target.Type, parameter)));
                outerLinks.Add(new(outerIndex[link.From], position, link.Source, id));
            }
            else
            {
                if (!exports.TryGetValue((link.From, link.Source), out var id))
                {
                    var source = cards[link.From].OutputPort(link.Source)!;
                    id = $"out-{++outputCount}";
                    exports.Add((link.From, link.Source), id);
                    innerLinks.Add(new(from, inside.Count, link.Source, GraphPorts.Boundary));
                    inside.Add(new(GraphPorts.Output, right, origin.Y + (outputCount - 1) * 100, new(),
                        Port: new(id, source.Label, source.Type)));
                }
                outerLinks.Add(new(position, outerIndex[link.To], id, link.Target));
            }
        }
        var saved = new SavedNode(GraphPorts.Subnet, origin.X, origin.Y, values, Name: "Subnet", Network: new(inside.ToArray(), innerLinks.ToArray()));
        var outer = outerCards.Select(n => n.CaptureNode()).ToList();
        outer.Insert(position, saved);
        // A path that leaves and re-enters the selection cannot be represented as one DAG node.
        // Match the committed link order: retained links first, followed by the subnet's links.
        var boundaryLinks = outerLinks.Where(l => l.From == position || l.To == position).ToArray();
        var candidate = new GraphData(outer.ToArray(), [.. outerLinks.Where(l => l.From != position && l.To != position), .. boundaryLinks]);
        candidate.ValidateAtDepth(Depth);
        if (!conditional)
            WorkflowEvaluation.ValidateCollapseOrder(original, candidate, indexes);
        var subnet = CreateCard(saved, default);
        // The replacement has already been validated. Do not re-infer types while
        // its boundary wires are temporarily absent, or surviving wires may be pruned.
        foreach (var link in _links.Where(link => picked.Contains(link.From.Node) || picked.Contains(link.To.Node)).ToArray())
            RemoveLink(link);
        foreach (var node in selectedCards)
            RemoveCard(node);
        Attach(subnet, position);
        foreach (var link in boundaryLinks)
            AddLink(new(_nodes[link.From].OutputPort(link.Source)!, _nodes[link.To].InputPort(link.Target)!));
        ApplyInferredPortTypes(candidate);
        return subnet;
    }

    internal static string NewPortId() => Guid.NewGuid().ToString("N");
}
