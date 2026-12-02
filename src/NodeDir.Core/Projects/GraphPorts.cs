namespace NodeDir.Core;

public sealed record BoundaryPort(string Id, string Label, PortType Type, NodeParameter? Parameter = null);
public sealed record GraphPort(string Id, string Label, PortType Type, NodeParameter? Parameter = null,
    Func<IReadOnlyDictionary<string, string>, PortType>? ResolveType = null);

public static class GraphPorts
{
    public const string Subnet = "subnet", Input = "input", Output = "output", Boundary = "port";

    // Type remains the concrete literal/default type; only the destination can opt into accepting other value types.
    public static bool AcceptsSource(PortType source, PortType target, bool acceptsAnyValueType, bool acceptsFileFlow = false) => acceptsAnyValueType
        ? source is PortType.String or PortType.Number or PortType.Boolean || (acceptsFileFlow && source.IsFileFlow()) : source == target;

    // A counted block's VALUE determines both boundaries. Out-to-VALUE chains can
    // forward another block's type, independently of card and wire order.
    public static Dictionary<int, PortType> ResolveLoopTypes(GraphData graph)
    {
        var types = new Dictionary<int, PortType>();
        var starts = graph.Nodes.Select((node, index) => (node, index))
            .Where(entry => entry.node.Kind == ForLoopInNode.Id).ToLookup(entry => entry.node.LoopId, entry => entry.index);
        if (starts.Count == 0)
            return types;

        var ends = graph.Nodes.Select((node, index) => (node, index))
            .Where(entry => entry.node.Kind == ForLoopOutNode.Id).ToLookup(entry => entry.node.LoopId, entry => entry.index);
        var sources = graph.Links.Where(link => link is { Target: ForLoopInNode.Value } && (uint)link.From < graph.Nodes.Length)
            .ToLookup(link => link.To);
        var forwarded = new List<(int From, int To)>();
        foreach (var group in starts)
            foreach (var start in group)
            {
                var type = PortType.String;
                if (sources[start].FirstOrDefault() is { } link)
                {
                    var node = graph.Nodes[link.From];
                    if ((node.Kind == ForLoopOutNode.Id && link.Source == ForEachOutNode.Result) ||
                        (node.Kind == ForLoopInNode.Id && link.Source is ForEachInNode.Item or ForEachInNode.Previous))
                    {
                        var from = node.Kind == ForLoopInNode.Id ? link.From : starts[node.LoopId].FirstOrDefault(-1);
                        if (from >= 0)
                        {
                            forwarded.Add((from, start));
                            continue;
                        }
                    }
                    else if (Outputs(node).FirstOrDefault(port => port.Id == link.Source) is { } output &&
                        AcceptsSource(output.Type, type, acceptsAnyValueType: true, acceptsFileFlow: true))
                        type = output.Type;
                }
                types[start] = type;
            }

        var dependents = forwarded.ToLookup(edge => edge.From, edge => edge.To);
        var ready = new Queue<int>(types.Keys);
        while (ready.TryDequeue(out var start))
            foreach (var next in dependents[start])
            {
                types[next] = types[start];
                ready.Enqueue(next);
            }
        // Unresolved cycles and incomplete pairs are diagnosed by graph validation.
        foreach (var group in starts)
            foreach (var end in ends[group.Key])
                types[end] = types.GetValueOrDefault(group.First(), PortType.String);
        return types;
    }

    public static NodeDefinition Describe(SavedNode node)
    {
        if (node.Kind == Subnet)
            return new(Subnet, node.Name ?? "Subnet", "Double-click to edit the internal graph", null, PortType.Files,
                Inputs(node).Select(port => port.Parameter).OfType<NodeParameter>().ToArray(),
                _ => throw new InvalidOperationException("Subnets require a workflow context."), HasEffects: true);
        var definition = NodeRegistry.Get(node.Kind);
        if (node.Port is { } port)
            return definition with { Name = $"{definition.Name}: {port.Label}" };
        if (!definition.Parameters.Any(p => p.TypeSelector is not null) && definition.PrimaryInput?.ResolveType is null && definition.PrimaryOutput?.ResolveType is null &&
            definition.ExtraOutputs?.Any(p => p.ResolveType is not null) != true)
            return definition;
        return definition with
        {
            Parameters = definition.Parameters.Select(p => p.TypeSelector is { } selector
                ? p with { Type = NodeTypes.Selected(node.Parameters, selector, definition.Parameters.Single(field => field.Id == selector).DefaultValue) } : p).ToArray(),
            PrimaryInput = definition.PrimaryInput is { } input ? Resolve(input) : null,
            PrimaryOutput = definition.PrimaryOutput is { } primary ? Resolve(primary) : null,
            ExtraOutputs = definition.ExtraOutputs?.Select(Resolve).ToArray()
        };

        GraphPort Resolve(GraphPort p) => p.ResolveType is { } resolve ? p with { Type = resolve(node.Parameters) } : p;
    }

    public static GraphPort[] Inputs(SavedNode node, PortType? loopType = null)
    {
        if (node.Kind == Subnet)
            return Boundaries(node, Input);
        if (node.Kind == Input)
            return [];
        if (node.Kind == Output)
            return [InternalPort(node)];
        var definition = Describe(node);
        var primary = definition.PrimaryInput ?? (definition.FileInputType is { } type ? new(definition.InputId, definition.FileInputLabel, type) : null);
        if (node.Kind == ForLoopOutNode.Id && loopType is { } resultType)
            primary = primary! with { Type = resultType };
        return (primary is null ? Array.Empty<GraphPort>() : [primary])
            .Concat(definition.ExtraInputs ?? [])
            .Concat(definition.Parameters.Where(p => p.Connectable).Select(p => new GraphPort(p.Id, p.Label,
                ForLoopInNode.IsValuePort(node.Kind, p.Id) ? loopType ?? p.Type : p.Type, p))).ToArray();
    }

    public static GraphPort[] Outputs(SavedNode node, PortType? loopType = null)
    {
        if (node.Kind == Subnet)
            return Boundaries(node, Output);
        if (node.Kind == Input)
            return [InternalPort(node)];
        if (node.Kind == Output)
            return [];
        var definition = Describe(node);
        var primary = definition.PrimaryOutput ?? new GraphPort(definition.OutputId,
            definition.OutputType == PortType.FileGroups ? "File Groups" : definition.OutputType?.ToString() ?? "Value",
            definition.OutputType ?? node.VariableType);
        if (node.Kind == ForLoopInNode.Id && loopType is { } itemType)
            return [primary with { Type = itemType }, definition.ExtraOutputs![0] with { Type = itemType }];
        if (node.Kind == ForLoopOutNode.Id && loopType is { } resultType)
            primary = primary with { Type = resultType };
        if (node.Kind == ForEachInNode.Id && primary.Type == PortType.FileGroups)
            return [primary, .. definition.ExtraOutputs!, new(ForEachInNode.Files, "Files", PortType.Files)];
        return definition.ExtraOutputs is { } extra ? [primary, .. extra] : [primary];
    }

    private static GraphPort InternalPort(SavedNode node) => new(Boundary, node.Port!.Label, node.Port.Type);
    private static GraphPort[] Boundaries(SavedNode node, string kind) => node.Network!.Nodes.Where(n => n.Kind == kind)
        .Select(n => new GraphPort(n.Port!.Id, n.Port.Label, n.Port.Type, n.Port.Parameter)).ToArray();
}
