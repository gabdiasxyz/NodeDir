namespace NodeDir.Core;

public sealed record BoundaryPort(string Id, string Label, PortType Type, NodeParameter? Parameter = null);
public sealed record GraphPort(string Id, string Label, PortType Type, NodeParameter? Parameter = null,
    Func<IReadOnlyDictionary<string, string>, PortType>? ResolveType = null);

public static class GraphPorts
{
    public const string Subnet = "subnet", Input = "input", Output = "output", Boundary = "port";

    // Type remains the concrete literal/default type; only the destination can opt into accepting other value types.
    public static bool AcceptsSource(PortType source, PortType target, bool acceptsAnyValueType) => acceptsAnyValueType
        ? source is PortType.String or PortType.Number or PortType.Boolean : source == target;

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

    public static GraphPort[] Inputs(SavedNode node)
    {
        if (node.Kind == Subnet)
            return Boundaries(node, Input);
        if (node.Kind == Input)
            return [];
        if (node.Kind == Output)
            return [InternalPort(node)];
        var definition = Describe(node);
        var primary = definition.PrimaryInput ?? (definition.FileInputType is { } type ? new(definition.InputId, definition.FileInputLabel, type) : null);
        return (primary is null ? Array.Empty<GraphPort>() : [primary])
            .Concat(definition.ExtraInputs ?? [])
            .Concat(definition.Parameters.Where(p => p.Connectable).Select(p => new GraphPort(p.Id, p.Label, p.Type, p))).ToArray();
    }

    public static GraphPort[] Outputs(SavedNode node)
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
        return definition.ExtraOutputs is { } extra ? [primary, .. extra] : [primary];
    }

    private static GraphPort InternalPort(SavedNode node) => new(Boundary, node.Port!.Label, node.Port.Type);
    private static GraphPort[] Boundaries(SavedNode node, string kind) => node.Network!.Nodes.Where(n => n.Kind == kind)
        .Select(n => new GraphPort(n.Port!.Id, n.Port.Label, n.Port.Type, n.Port.Parameter)).ToArray();
}
