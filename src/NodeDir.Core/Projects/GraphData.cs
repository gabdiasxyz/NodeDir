namespace NodeDir.Core;

public sealed record ProjectOptions(bool Autosave = false, bool AutomaticPreview = true, bool FitOnOpen = true);
public sealed record SavedNode(string Kind, double X, double Y, Dictionary<string, string> Parameters,
    PortType VariableType = PortType.String, bool EncodedFolderPath = false);
public sealed record SavedLink(int From, int To, string Source, string Target);
public sealed record GraphData(SavedNode[] Nodes, SavedLink[] Links)
{
    public void Validate()
    {
        ValidateNodes();
        var definitions = Nodes.Select(node => NodeRegistry.Get(node.Kind)).ToArray();
        var targets = new HashSet<(int, string)>();
        var dependents = Nodes.Select(_ => new List<int>()).ToArray();
        var dependencies = new int[Nodes.Length];
        foreach (var link in Links)
        {
            if (link is not { Source: not null, Target: not null } || (uint)link.From >= Nodes.Length ||
                (uint)link.To >= Nodes.Length || definitions[link.From].OutputId != link.Source ||
                !targets.Add((link.To, link.Target)))
                throw new InvalidDataException("The project contains an invalid connection.");

            var fromType = definitions[link.From].OutputType ?? Nodes[link.From].VariableType;
            var target = definitions[link.To];
            var toType = link.Target == NodeDefinition.FilesPort ? target.FileInputType
                : target.Parameters.FirstOrDefault(p => p.Id == link.Target && p.Connectable)?.Type;
            if (fromType != toType)
                throw new InvalidDataException("The project contains an invalid connection.");
            dependents[link.From].Add(link.To);
            dependencies[link.To]++;
        }

        // Validate the entire graph before executing any node, including independent branches.
        var ready = new Queue<int>(Enumerable.Range(0, Nodes.Length).Where(i => dependencies[i] == 0));
        var visited = 0;
        while (ready.TryDequeue(out var node))
        {
            visited++;
            foreach (var dependent in dependents[node])
                if (--dependencies[dependent] == 0)
                    ready.Enqueue(dependent);
        }
        if (visited != Nodes.Length)
            throw new InvalidDataException("The project contains a connection cycle.");
    }

    private void ValidateNodes()
    {
        if (Nodes is null || Links is null || Nodes.Any(n => n is not { Kind: not null, Parameters: not null } || !NodeRegistry.Contains(n.Kind) ||
            n.VariableType is not (PortType.String or PortType.Integer or PortType.Boolean) || !double.IsFinite(n.X) || !double.IsFinite(n.Y) ||
            !ValidParameters(n)))
            throw new InvalidDataException("The project contains invalid nodes.");

        static bool ValidParameters(SavedNode node)
        {
            var definition = NodeRegistry.Get(node.Kind);
            return (!node.EncodedFolderPath || definition.HasVariableOutput) &&
                node.Parameters.Count == definition.Parameters.Count && definition.Parameters.All(parameter =>
                    node.Parameters.TryGetValue(parameter.Id, out var value) && value is not null &&
                    (parameter.Type != PortType.Boolean || value is "true" or "false"));
        }
    }
}
