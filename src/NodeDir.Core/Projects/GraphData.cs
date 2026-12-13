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
public sealed record SavedLink(int From, int To, string Source, string Target)
{
    private int? from = From, to = To;

    public int From { get => from ?? -1; init => from = value; }
    public int To { get => to ?? -1; init => to = value; }
    internal string? MissingEndpoint => from is null ? "from" : to is null ? "to" : null;

    // Let JSON set each index independently so validation can distinguish an omitted field from node zero.
    [System.Text.Json.Serialization.JsonConstructor]
    private SavedLink() : this(0, 0, null!, null!) => (from, to) = (null, null);
}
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

    internal void Validate(int depth) => Validate(depth, "graph");

    private void Validate(int depth, string path)
    {
        ValidateNodes(depth, path);
        var loopTypes = GraphPorts.ResolveInferredTypes(this);
        var inputs = Nodes.Select((node, index) => GraphPorts.Inputs(node, loopTypes.GetValueOrDefault(index, PortType.String)).ToDictionary(port => port.Id)).ToArray();
        var outputs = Nodes.Select((node, index) => GraphPorts.Outputs(node, loopTypes.GetValueOrDefault(index, PortType.String)).ToDictionary(port => port.Id)).ToArray();
        var targets = new HashSet<(int, string)>();
        for (var index = 0; index < Links.Length; index++)
        {
            var link = Links[index];
            if (link is null)
                throw InvalidLink("expected a link object.");
            if (link.MissingEndpoint is { } missing)
                throw InvalidLink($"'{missing}' is required.");
            if ((uint)link.From >= Nodes.Length)
                throw InvalidLink($"from index {link.From} does not refer to a node.");
            if ((uint)link.To >= Nodes.Length)
                throw InvalidLink($"to index {link.To} does not refer to a node.");
            if (link.Target == SplitNode.Expression && Nodes[link.To].Kind == SplitNode.Id)
                throw InvalidLink($"target '{link.Target}' on {Endpoint(link.To)}: Split does not accept a wire into its saved condition. Use the literal condition or connect a Boolean.");
            if (link.Source is null || !outputs[link.From].TryGetValue(link.Source, out var source))
                throw InvalidLink($"source '{link.Source ?? "<missing>"}' is not an output port on {Endpoint(link.From)}.");
            if (link.Target is null || !inputs[link.To].TryGetValue(link.Target, out var target))
                throw InvalidLink($"target '{link.Target ?? "<missing>"}' is not an input port on {Endpoint(link.To)}.");
            if (!GraphPorts.AcceptsSource(source.Type, target, Nodes[link.To]))
                throw InvalidLink($"source '{source.Id}' ({source.Type}) on {Endpoint(link.From)} is incompatible with target '{target.Id}' ({target.Type}) on {Endpoint(link.To)}.");
            if (!targets.Add((link.To, link.Target)))
                throw InvalidLink($"target '{target.Id}' on {Endpoint(link.To)} already has a connection.");

            string Endpoint(int nodeIndex) => $"nodes[{nodeIndex}] ({Nodes[nodeIndex].Kind})";
            InvalidDataException InvalidLink(string reason) => new($"The project contains an invalid connection at {path}.links[{index}]: {reason}");
        }

        if (!HasAcyclicTopology())
            throw new InvalidDataException($"The project contains a connection cycle in {path}.");
        if (Nodes.Any(node => node.LoopId.HasValue))
            LoopScopes.Analyze(this);
    }

    // History can contain unfinished literals. Check the entire topology without validating settings.
    internal bool HasAcyclicTopology()
    {
        if (Links.Length == 0) return true;
        var dependents = new List<int>?[Nodes.Length];
        var dependencies = new int[Nodes.Length];
        foreach (var link in Links)
        {
            if (link is null || link.MissingEndpoint is not null ||
                (uint)link.From >= Nodes.Length || (uint)link.To >= Nodes.Length)
                return false;
            (dependents[link.From] ??= []).Add(link.To);
            dependencies[link.To]++;
        }

        var ready = new Queue<int>();
        for (var i = 0; i < dependencies.Length; i++)
            if (dependencies[i] == 0)
                ready.Enqueue(i);
        var visited = 0;
        while (ready.TryDequeue(out var node))
        {
            visited++;
            if (dependents[node] is not { } children) continue;
            foreach (var dependent in children)
                if (--dependencies[dependent] == 0)
                    ready.Enqueue(dependent);
        }
        return visited == Nodes.Length;
    }

    private void ValidateNodes(int depth, string path)
    {
        if (depth > MaxSubnetDepth)
            throw new InvalidDataException($"Subnets can be nested at most {MaxSubnetDepth} levels deep ({path}).");
        if (Nodes is null || Links is null)
            throw new InvalidDataException($"The project contains an invalid graph at {path}: expected a {(Nodes is null ? "nodes" : "links")} array.");
        var boundaries = new HashSet<(string, string)>();
        var projectInputs = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < Nodes.Length; index++)
        {
            var node = Nodes[index];
            if (node is null)
                throw InvalidNode("expected a node object.");
            if (node.Kind is null)
                throw InvalidNode("kind is required.");
            if (node.Parameters is null)
                throw InvalidNode("parameters must be an object; use {} if there are no settings.");
            if (!double.IsFinite(node.X)) throw InvalidNode("x must be finite.");
            if (!double.IsFinite(node.Y)) throw InvalidNode("y must be finite.");
            if (node.VariableType is not (PortType.String or PortType.Number or PortType.Boolean))
                throw InvalidNode("variableType must be String, Number, or Boolean.");
            if (LoopScopes.IsBoundary(node.Kind))
            {
                if (node.LoopId is null || node.LoopId == Guid.Empty)
                    throw InvalidNode("loopId must be a nonempty GUID shared by the loop's In, Out, and Metadata cards.");
            }
            else if (node.LoopId is not null)
                throw InvalidNode("loopId is only supported on loop boundary cards.");
            switch (node.Kind)
            {
                case GraphPorts.Subnet:
                    if (node.Network is null) throw InvalidNode("network must contain the subnet's graph.");
                    if (node.Port is not null) throw InvalidNode("port belongs on Input or Output cards, not the subnet itself.");
                    if (string.IsNullOrWhiteSpace(node.Name)) throw InvalidNode("name must not be blank for a subnet.");
                    node.Network.Validate(depth + 1, $"{path}.nodes[{index}].network");
                    break;
                case GraphPorts.Input or GraphPorts.Output:
                    if (node.Network is not null) throw InvalidNode("network is only supported on a subnet.");
                    if (node.Name is not null) throw InvalidNode("use port.label instead of name for an Input or Output.");
                    if (node.Port is not { } port) throw InvalidNode("port must declare the boundary's id, label, and type.");
                    if (string.IsNullOrWhiteSpace(port.Id)) throw InvalidNode("port.id must not be blank.");
                    if (!boundaries.Add((node.Kind, port.Id))) throw InvalidNode($"port.id '{port.Id}' is already used by another {node.Kind}.");
                    if (string.IsNullOrWhiteSpace(port.Label)) throw InvalidNode("port.label must not be blank.");
                    if (!Enum.IsDefined(port.Type)) throw InvalidNode($"port.type '{port.Type}' is not a supported type.");
                    if (port.DefaultFromPromotion && (node.Kind != GraphPorts.Input || port.Type != PortType.String))
                        throw InvalidNode("port.defaultFromPromotion is only supported on String Input cards.");
                    if (port.Parameter is { } p)
                    {
                        if (node.Kind != GraphPorts.Input || port.Type is PortType.IterationFailures || port.Type.IsFileFlow())
                            throw InvalidNode("port.parameter is only supported on a scalar subnet Input.");
                        if (p.Id != port.Id) throw InvalidNode("port.parameter.id must match port.id.");
                        if (p.Type != port.Type) throw InvalidNode("port.parameter.type must match port.type.");
                        if (string.IsNullOrWhiteSpace(p.Label)) throw InvalidNode("port.parameter.label must not be blank.");
                        if (p.DefaultValue is null || !p.AcceptsChoiceValue(p.DefaultValue) ||
                            (p.Type == PortType.Boolean && p.DefaultValue is not ("true" or "false")))
                            throw InvalidNode("port.parameter.defaultValue must be a valid literal for its declared type and choices.");
                        if (p.AcceptsAnyValueType || !p.Connectable)
                            throw InvalidNode("port.parameter must be connectable and accept only its declared value type.");
                        if ((p.IsProjectPath || p.IsExecutable) && p.Type != PortType.String)
                            throw InvalidNode("port.parameter path and executable fields must be String.");
                        if ((p.IsFolder && (p.IsExecutable || p.IsZipPath || p.IsFilePath)) ||
                            (p.IsZipPath && (p.IsExecutable || p.IsFilePath)) || (p.IsExecutable && p.IsFilePath))
                            throw InvalidNode("port.parameter cannot declare multiple path kinds.");
                    }
                    if (depth == 0 && node.Kind == GraphPorts.Input)
                    {
                        if (port.Parameter is not null)
                            throw InvalidNode($"port.parameter is not supported on a root Input ('{port.Label}'); use Set Default and Default Value, not subnet parameter metadata.");
                        if (ProjectInputs.Name(port.Label) is not { Length: > 0 } name || !projectInputs.Add(name))
                            throw InvalidNode($"port.label '{port.Label}' has an empty or duplicate CLI parameter name.");
                    }
                    break;
                default:
                    if (!NodeRegistry.Contains(node.Kind)) throw InvalidNode("unknown kind; use a built-in node kind ID.");
                    if (node.Network is not null) throw InvalidNode("network is only supported on a subnet.");
                    if (node.Port is not null) throw InvalidNode("port is only supported on an Input or Output.");
                    if (node.Name is not null) throw InvalidNode("name is only supported on a subnet.");
                    break;
            }
            if (!BuildStringNode.HasValidOrder(node))
                throw InvalidNode("buildStringInputOrder must be a permutation of the saved dynamic input indices on a node that supports them.");
            var definition = GraphPorts.Describe(node);
            // Optional registry settings may use their defaults; promoted subnet fields require a stored value.
            if (node.EncodedFolderPath && !definition.HasVariableOutput)
                throw InvalidNode("encodedFolderPath requires a node with a variable output type.");
            foreach (var id in node.Parameters.Keys)
                if (!definition.Parameters.Any(p => p.Id == id))
                    throw InvalidNode($"unknown parameters key '{id}'; check the setting ID and any dynamic type selector.");
            foreach (var parameter in definition.Parameters)
            {
                if (!node.Parameters.TryGetValue(parameter.Id, out var value))
                {
                    if (node.Kind == GraphPorts.Subnet || !parameter.Optional)
                        throw InvalidNode($"parameters['{parameter.Id}'] is required.");
                    continue;
                }
                if (value is null)
                    throw InvalidNode($"parameters['{parameter.Id}'] must be a string, not null.");
                if (!parameter.AcceptsChoiceValue(value))
                {
                    var choiceValues = parameter.Choices!.Select((_, index) => parameter.ChoiceValue(index));
                    throw InvalidNode($"parameters['{parameter.Id}'] must be one of: {string.Join(", ", choiceValues)}.");
                }
                if (parameter.Type == PortType.Boolean && !(node.Kind == GraphPorts.Input && parameter.Id == InputNode.DefaultValue) &&
                    value is not ("true" or "false"))
                    throw InvalidNode($"parameters['{parameter.Id}'] must be \"true\" or \"false\".");
            }

            InvalidDataException InvalidNode(string reason) =>
                new($"The project contains invalid nodes or subnet ports at {path}.nodes[{index}] ({node?.Kind ?? "unknown kind"}): {reason}");
        }
    }
}
