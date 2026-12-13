namespace NodeDir.Core;

public sealed record BoundaryPort(string Id, string Label,
    [property: System.Text.Json.Serialization.JsonRequired] PortType Type, NodeParameter? Parameter = null)
{
    // A promoted field keeps its receiving grammar when moved into a String Input default.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DefaultFromPromotion { get; init; }
}
public sealed record GraphPort(string Id, string Label, PortType Type, NodeParameter? Parameter = null,
    Func<IReadOnlyDictionary<string, string>, PortType>? ResolveType = null, bool AcceptsAnyType = false, bool AcceptsAnyValueType = false);

public static class GraphPorts
{
    public const string Subnet = "subnet", Input = "input", Output = "output", Boundary = "port";

    // Type remains the concrete literal/default type; only the destination can opt into accepting other value types.
    public static bool AcceptsSource(PortType source, PortType target, bool acceptsAnyValueType, bool acceptsFileFlow = false,
        bool acceptsAnyType = false) => acceptsAnyType || (acceptsAnyValueType
        ? source is PortType.String or PortType.Number or PortType.Boolean || (acceptsFileFlow && source.IsFileFlow()) : source == target);

    internal static bool AcceptsSource(PortType source, GraphPort target, SavedNode node) =>
        AcceptsSource(source, target.Type, target.AcceptsAnyValueType || target.Parameter?.AcceptsAnyValueType == true,
            ForLoopInNode.IsValuePort(node.Kind, target.Id), target.AcceptsAnyType);

    // Resolve input-derived outputs together: a counted loop and a forwarding node
    // can feed one another in either order in the saved link list.
    public static Dictionary<int, PortType> ResolveInferredTypes(GraphData graph)
    {
        var types = new Dictionary<int, PortType>();
        var inputs = new Dictionary<int, string>();
        for (var index = 0; index < graph.Nodes.Length; index++)
        {
            var kind = graph.Nodes[index].Kind;
            if (kind == ForLoopInNode.Id)
                inputs.Add(index, ForLoopInNode.Value);
            else if (NodeRegistry.TryGet(kind, out var definition) && definition!.ForwardsInput)
                inputs.Add(index, definition.InputId);
        }
        if (inputs.Count == 0)
            return types;
        var starts = inputs.Keys.Where(index => graph.Nodes[index].Kind == ForLoopInNode.Id)
            .ToLookup(index => graph.Nodes[index].LoopId);
        var loopStartsByEnd = graph.Nodes.Select((node, index) => (node, index))
            .Where(entry => entry.node.Kind == ForLoopOutNode.Id)
            .ToDictionary(entry => entry.index, entry => starts[entry.node.LoopId].FirstOrDefault(-1));
        var sources = graph.Links.Where(link => link is not null && inputs.TryGetValue(link.To, out var id) &&
            link.Target == id && (uint)link.From < graph.Nodes.Length).ToLookup(link => link.To);
        var forwarded = new List<(int From, int To)>();
        foreach (var index in inputs.Keys)
        {
            var type = PortType.String;
            if (sources[index].FirstOrDefault() is { } link)
            {
                var source = graph.Nodes[link.From];
                var definition = Describe(source);
                var inferred = definition.ForwardsInput && link.Source == definition.OutputId ||
                    source.Kind == ForLoopInNode.Id && link.Source is ForEachInNode.Item or ForEachInNode.Previous;
                var dependency = inferred ? link.From : source.Kind == ForLoopOutNode.Id && link.Source == ForEachOutNode.Result
                    ? loopStartsByEnd[link.From] : -1;
                if (dependency >= 0)
                {
                    forwarded.Add((dependency, index));
                    continue;
                }
                if (Outputs(source).FirstOrDefault(port => port.Id == link.Source) is { } output)
                    type = output.Type;
            }
            types[index] = InferredType(index, type);
        }

        var dependents = forwarded.ToLookup(edge => edge.From, edge => edge.To);
        var ready = new Queue<int>(types.Keys);
        while (ready.TryDequeue(out var index))
            foreach (var next in dependents[index])
            {
                types[next] = InferredType(next, types[index]);
                ready.Enqueue(next);
            }
        // Unresolved cycles and incomplete pairs are diagnosed by graph validation.
        foreach (var index in inputs.Keys)
            types.TryAdd(index, PortType.String);
        foreach (var (end, start) in loopStartsByEnd)
            types[end] = types.GetValueOrDefault(start, PortType.String);
        return types;

        PortType InferredType(int index, PortType type) => graph.Nodes[index].Kind == ForLoopInNode.Id &&
            !AcceptsSource(type, PortType.String, acceptsAnyValueType: true, acceptsFileFlow: true) ? PortType.String : type;
    }

    public static NodeDefinition Describe(SavedNode node)
    {
        if (node.Kind == Subnet)
            return new(Subnet, node.Name ?? "Subnet", "Double-click to edit the internal graph", null, PortType.Files,
                Inputs(node).Select(port => port.Parameter).OfType<NodeParameter>().ToArray(),
                _ => throw new InvalidOperationException("Subnets require a workflow context."), HasEffects: true);
        var definition = NodeRegistry.Get(node.Kind);
        if (definition.AdditionalParameters is { } additional)
            definition = definition with { Parameters = definition.DynamicParametersAfterFields
                ? [.. definition.Parameters, .. additional(node)] : [.. additional(node), .. definition.Parameters] };
        if (node.Port is { } port)
            return definition with
            {
                Name = $"{definition.Name}: {port.Label}",
                Parameters = node.Kind == Input ? InputNode.Defaults(port.Type) : []
            };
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
        if (node.Kind == Output)
            return [InternalPort(node)];
        var definition = Describe(node);
        var primary = definition.PrimaryInput ?? (definition.FileInputType is { } type ? new(definition.InputId, definition.FileInputLabel, type) : null);
        if ((node.Kind == ForLoopOutNode.Id || definition.ForwardsInput) && loopType is { } resultType)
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
        if ((node.Kind == ForLoopOutNode.Id || definition.ForwardsInput) && loopType is { } resultType)
            primary = primary with { Type = resultType };
        if (node.Kind == ForEachInNode.Id && primary.Type == PortType.FileGroups)
            return [primary, .. definition.ExtraOutputs!, new(ForEachInNode.Files, "Files", PortType.Files)];
        return definition.ExtraOutputs is { } extra ? [primary, .. extra] : [primary];
    }

    private static GraphPort InternalPort(SavedNode node) => new(Boundary, node.Port!.Label, node.Port.Type);
    private static GraphPort[] Boundaries(SavedNode node, string kind) => node.Network!.Nodes.Where(n => n.Kind == kind)
        .Select(n => new GraphPort(n.Port!.Id, n.Port.Label, n.Port.Type, n.Port.Parameter)).ToArray();
}
