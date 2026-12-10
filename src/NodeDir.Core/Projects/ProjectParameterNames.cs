namespace NodeDir.Core;

internal static class ProjectParameterNames
{
    internal static void ValidateInterface(GraphData graph)
    {
        if (InvalidLabel(graph) is { } label)
            throw InvalidName(label);
    }

    internal static string? InvalidLabel(GraphData graph)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in graph.Nodes)
            if (node.Kind == GraphPorts.Input && !TryAdd(names, node.Port!.Label))
                return node.Port.Label;
        return null;
    }

    internal static void Add(HashSet<string> names, string label)
    {
        if (!TryAdd(names, label))
            throw InvalidName(label);
    }

    private static bool TryAdd(HashSet<string> names, string label) =>
        ProjectInputs.Name(label) is { Length: > 0 } name && names.Add(name);

    private static InvalidDataException InvalidName(string label) =>
        new($"Input '{label}' has an empty or duplicate CLI parameter name.");
}