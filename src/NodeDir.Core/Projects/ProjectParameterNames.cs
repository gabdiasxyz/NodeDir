namespace NodeDir.Core;

internal static class ProjectParameterNames
{
    internal static void ValidateInterface(GraphData graph)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in graph.Nodes)
            if (node.Kind == GraphPorts.Input)
                Add(names, node.Port!.Label);
    }

    internal static void Add(HashSet<string> names, string label)
    {
        if (ProjectInputs.Name(label) is not { Length: > 0 } name || !names.Add(name))
            throw new InvalidDataException($"Input '{label}' has an empty or duplicate CLI parameter name.");
    }
}