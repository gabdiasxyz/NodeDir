namespace NodeDir.Core;

public sealed record ProjectOptions(bool Autosave = false, bool AutomaticPreview = true, bool FitOnOpen = true,
    bool AutomaticallyClearTerminal = true);
public sealed record SavedNode(string Kind, double X, double Y, Dictionary<string, string> Parameters,
    PortType VariableType = PortType.String, bool EncodedFolderPath = false, string? Name = null,
    GraphData? Network = null, BoundaryPort? Port = null, string? TemplateId = null, Guid? LoopId = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal NodeResult? CliInput { get; init; }

    // Missing order means natural name order, including in prepublication project files.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int[]? BuildStringInputOrder { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? Width { get; init; }
}
public sealed record SavedLink(int From, int To, string Source, string Target);
public sealed record GraphData(SavedNode[] Nodes, SavedLink[] Links)
{
    // Project-level metadata, not part of a nested graph or clipboard fragment.
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool IsSubnetExport { get; init; }

    internal GraphData? StandaloneSubnet =>
        this is { Nodes: [{ Kind: GraphPorts.Subnet, Network: { } child }], Links.Length: 0 } ? child : null;

    public const int MaxSubnetDepth = 8;
    internal static bool HasConditionalOutputs(SavedNode node) => node.Kind == BranchNode.Id ||
        (NodeRegistry.Contains(node.Kind) && NodeRegistry.Get(node.Kind).GatesOutputsByResult) ||
        node.Network?.HasConditionalRouting == true;

    internal bool HasConditionalRouting => Nodes.Any(HasConditionalOutputs);

    internal bool HasPreviewOnlyParameters => Nodes.Any(node => node.Network?.HasPreviewOnlyParameters == true ||
        NodeRegistry.TryGet(node.Kind, out var definition) && definition.PreviewOnlyParameters);

    internal bool HasLoops => Nodes.Any(node => node.LoopId.HasValue || node.Network?.HasLoops == true);

    public void Validate() => Validate(0);
    public void ValidateAtDepth(int depth)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(depth);
        Validate(depth);
    }

    internal void Validate(int depth)
    {
        ValidateNodes(depth);
        var loopTypes = GraphPorts.ResolveInferredTypes(this);
        var inputs = Nodes.Select((node, index) => GraphPorts.Inputs(node, loopTypes.GetValueOrDefault(index, PortType.String)).ToDictionary(port => port.Id)).ToArray();
        var outputs = Nodes.Select((node, index) => GraphPorts.Outputs(node, loopTypes.GetValueOrDefault(index, PortType.String)).ToDictionary(port => port.Id)).ToArray();
        var targets = new HashSet<(int, string)>();
        var dependents = Nodes.Select(_ => new List<int>()).ToArray();
        var dependencies = new int[Nodes.Length];
        foreach (var link in Links)
        {
            if (link is { Target: SplitNode.Expression } && (uint)link.To < Nodes.Length && Nodes[link.To].Kind == SplitNode.Id)
                throw new InvalidDataException("Split does not accept a wire into its saved condition. Use the literal condition or connect a Boolean.");
            if (link is not { Source: not null, Target: not null } || (uint)link.From >= Nodes.Length ||
                (uint)link.To >= Nodes.Length || !outputs[link.From].TryGetValue(link.Source, out var source) ||
                !inputs[link.To].TryGetValue(link.Target, out var target) ||
                !GraphPorts.AcceptsSource(source.Type, target, Nodes[link.To]) ||
                !targets.Add((link.To, link.Target)))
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
        if (Nodes.Any(node => node.LoopId.HasValue))
            LoopScopes.Analyze(this);
    }

    private void ValidateNodes(int depth)
    {
        if (depth > MaxSubnetDepth)
            throw new InvalidDataException($"Subnets can be nested at most {MaxSubnetDepth} levels deep.");
        if (Nodes is null || Links is null)
            throw new InvalidDataException("The project contains an invalid graph.");
        var boundaries = new HashSet<(string, string)>();
        var projectInputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in Nodes)
        {
            if (node is not { Kind: not null, Parameters: not null } || !double.IsFinite(node.X) || !double.IsFinite(node.Y) ||
                node.VariableType is not (PortType.String or PortType.Number or PortType.Boolean))
                throw InvalidNode();
            if (LoopScopes.IsBoundary(node.Kind) != node.LoopId.HasValue || node.LoopId == Guid.Empty)
                throw InvalidNode();
            switch (node.Kind)
            {
                case GraphPorts.Subnet:
                    if (node.Network is null || node.Port is not null || string.IsNullOrWhiteSpace(node.Name))
                        throw InvalidNode();
                    node.Network.Validate(depth + 1);
                    break;
                case GraphPorts.Input or GraphPorts.Output:
                    if (node.Network is not null || node.Name is not null || node.Port is not { } port ||
                        string.IsNullOrWhiteSpace(port.Id) || string.IsNullOrWhiteSpace(port.Label) || !Enum.IsDefined(port.Type) ||
                        !boundaries.Add((node.Kind, port.Id)) ||
                        (port.DefaultFromPromotion && (node.Kind != GraphPorts.Input || port.Type != PortType.String)) ||
                        (port.Parameter is { } p &&
                        (node.Kind != GraphPorts.Input || port.Type is PortType.IterationFailures || port.Type.IsFileFlow() || p.Id != port.Id || p.Type != port.Type || p.AcceptsAnyValueType ||
                         string.IsNullOrWhiteSpace(p.Label) || p.DefaultValue is null || !p.AcceptsChoiceValue(p.DefaultValue) || !p.Connectable ||
                         ((p.IsProjectPath || p.IsExecutable) && p.Type != PortType.String) ||
                         (p.IsFolder && (p.IsExecutable || p.IsZipPath || p.IsFilePath)) ||
                         (p.IsZipPath && (p.IsExecutable || p.IsFilePath)) || (p.IsExecutable && p.IsFilePath) ||
                         (p.Type == PortType.Boolean && p.DefaultValue is not ("true" or "false")))))
                        throw InvalidNode();
                    if (depth == 0 && node.Kind == GraphPorts.Input)
                    {
                        if (port.Parameter is not null)
                            throw new InvalidDataException($"A root Input ('{port.Label}') must use Set Default and Default Value, not subnet parameter metadata.");
                        if (ProjectInputs.Name(port.Label) is not { Length: > 0 } name || !projectInputs.Add(name))
                            throw new InvalidDataException($"Input '{port.Label}' has an empty or duplicate CLI parameter name.");
                    }
                    break;
                default:
                    if (!NodeRegistry.Contains(node.Kind) || node.Network is not null || node.Port is not null || node.Name is not null)
                        throw InvalidNode();
                    break;
            }
            if (!BuildStringNode.HasValidOrder(node))
                throw InvalidNode();
            var definition = GraphPorts.Describe(node);
            // Optional registry settings may use their defaults; promoted subnet fields require a stored value.
            if ((node.EncodedFolderPath && !definition.HasVariableOutput) ||
                node.Parameters.Keys.Any(id => !definition.Parameters.Any(p => p.Id == id)) ||
                definition.Parameters.Any(p => node.Parameters.TryGetValue(p.Id, out var value)
                    ? value is null || !p.AcceptsChoiceValue(value) ||
                        (p.Type == PortType.Boolean && !(node.Kind == GraphPorts.Input && p.Id == InputNode.DefaultValue) &&
                            value is not ("true" or "false"))
                    : node.Kind == GraphPorts.Subnet || !p.Optional))
                throw InvalidNode();
        }
    }

    private static InvalidDataException InvalidNode() => new("The project contains invalid nodes or subnet ports.");
}
