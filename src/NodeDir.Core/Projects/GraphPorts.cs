namespace NodeDir.Core;

public sealed record BoundaryPort(string Id, string Label, PortType Type, NodeParameter? Parameter = null);
public sealed record GraphPort(string Id, string Label, PortType Type, NodeParameter? Parameter = null);

public static class GraphPorts
{
    public const string Subnet = "subnet", Input = "input", Output = "output", Boundary = "port";

    public static NodeDefinition Describe(SavedNode node)
    {
        if (node.Kind == Subnet)
            return new(Subnet, node.Name ?? "Subnet", "Double-click to edit the internal graph", null, PortType.Files,
                Inputs(node).Select(port => port.Parameter).OfType<NodeParameter>().ToArray(),
                _ => throw new InvalidOperationException("Subnets require a workflow context."), HasEffects: true);
        var definition = NodeRegistry.Get(node.Kind);
        return node.Port is not { } port ? definition : definition with { Name = $"{definition.Name}: {port.Label}" };
    }

    public static GraphPort[] Inputs(SavedNode node)
    {
        if (node.Kind == Subnet)
            return Boundaries(node, Input);
        if (node.Kind == Input)
            return [];
        if (node.Kind == Output)
            return [InternalPort(node)];
        var definition = NodeRegistry.Get(node.Kind);
        return (definition.HasFileInput ? new GraphPort[] { new(NodeDefinition.FilesPort, definition.FileInputLabel, PortType.Files) } : [])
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
        var definition = NodeRegistry.Get(node.Kind);
        var primary = definition.PrimaryOutput ?? new GraphPort(definition.OutputId,
            definition.OutputType?.ToString() ?? "Value", definition.OutputType ?? node.VariableType);
        return definition.ExtraOutputs is { } extra ? [primary, .. extra] : [primary];
    }

    private static GraphPort InternalPort(SavedNode node) => new(Boundary, node.Port!.Label, node.Port.Type);
    private static GraphPort[] Boundaries(SavedNode node, string kind) => node.Network!.Nodes.Where(n => n.Kind == kind)
        .Select(n => new GraphPort(n.Port!.Id, n.Port.Label, n.Port.Type, n.Port.Parameter)).ToArray();
}
