using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using NodeDir.Core;
using PortDescription = McpProjectTools.PortDescription;

internal static partial class McpAuthoringGuide
{
    private const string ResourcePrefix = "NodeDir.Cli.Authoring.";
    private const string SubnetRules = "A subnet requires a nonblank name and a network with nodes and links. Each child Input or Output supplies the corresponding wrapper port ID and type via port.id and port.type. Inside the network, wire boundaries via the literal port ID 'port'. A scalar child Input may declare port.parameter with id, label, type, and defaultValue; its id and type must match port. Save a string-valued key of that id in the wrapper's parameters, even if it is wired. Use {} when nothing is promoted.";

    internal static NodeDetail DescribeNode([Description("Exact registry kind, subnet, or a template:<id> palette ID from list_examples.")] string kind)
    {
        if (kind.StartsWith(TemplatePrefix, StringComparison.Ordinal))
            return DescribeTemplate(kind);
        if (kind == GraphPorts.Subnet)
        {
            var subnet = NodeProjects.Value[NodePrefix + kind];
            return new(kind, "Subnet", "Encapsulate a saved graph behind named typed ports.", true,
                [], [], [], subnet.Behavior, subnet.Example,
                [NodePrefix + kind], ["kind", "parameters", "name", "network"], null, null, [], null);
        }

        if (!NodeRegistry.TryGet(kind, out var definition))
            throw new McpException("Unknown node kind. Use an exact kind ID from list_nodes, subnet, or a template:<id> from list_examples.");
        var guide = NodeProjects.Value[NodePrefix + kind];
        var boundary = kind is GraphPorts.Input or GraphPorts.Output;
        var node = new SavedNode(kind, 0, 0, new(), Port: boundary ? new(GraphPorts.Boundary, "Value", PortType.String) : null);
        var defaults = Shape(node);

        string[] requiredNodeFields = boundary ? ["kind", "parameters", "port"]
            : LoopScopes.IsBoundary(kind) ? ["kind", "parameters", "loopId"] : ["kind", "parameters"];
        return new(kind, definition.Name, definition.Description, definition.HasEffects,
            defaults.Settings, defaults.Inputs, defaults.Outputs, guide.Behavior, guide.Example, [NodePrefix + kind], requiredNodeFields,
            BuildStringNode.HasDynamicInputs(kind) ? DescribeDynamicInputs() : null,
            boundary ? new(["id", "label", "type"], GraphPorts.Boundary, Enum.GetValues<PortType>()
                .Select(type => new TypeVariant(type, Shape(node with { Port = node.Port! with { Type = type } }))).ToArray()) : null,
            SelectorVariants(node, defaults), DescribeTypeRule(node, definition));
    }

    private static DynamicInputs DescribeDynamicInputs()
    {
        var (type, input) = BuildStringNode.InputParameters(0);
        return new("buildStringInputOrder", "input-{suffix}", "input-{suffix}-type", "Input{referenceSuffix}",
            Setting.From(input), Setting.From(type),
            "Write both the operand and its -type setting for each input, even if the operand is wired. Only the operand is a wire target. Suffixes a through z use indices 0 through 25; numeric suffix 0 starts at index 26. Omit the order field for natural index order, or give a permutation of the saved indices (e.g. [2,0] places C before A). No operands are implicit. Use uppercase letters for references. In a template use {InputA} for rendered text or $([InputA] + 1) for an NCalc expression with a Number Input A.");
    }

    private static SelectorVariant[] SelectorVariants(SavedNode node, NodeShape defaults) =>
        GraphPorts.Describe(node).Parameters.Where(p => p.Choices is not null)
            .SelectMany(p => Enumerable.Range(0, p.Choices!.Count).Select(i =>
            {
                var value = p.ChoiceValue(i);
                return new SelectorVariant(p.Id, value, Shape(node with { Parameters = new() { [p.Id] = value } }));
            }))
            .Where(variant => !variant.Shape.Settings.Select(p => p.Type).SequenceEqual(defaults.Settings.Select(p => p.Type)) ||
                !variant.Shape.Inputs.SequenceEqual(defaults.Inputs) || !variant.Shape.Outputs.SequenceEqual(defaults.Outputs))
            .ToArray();

    private static TypeRule? DescribeTypeRule(SavedNode node, NodeDefinition definition)
    {
        if (definition.HasVariableOutput)
            return new("variableType", null, new[] { PortType.String, PortType.Number, PortType.Boolean }
                .Select(type => new TypeVariant(type, Shape(node with { VariableType = type }))).ToArray());
        if (node.Kind is ForLoopInNode.Id or ForLoopOutNode.Id || definition.ForwardsInput)
        {
            var counted = node.Kind is ForLoopInNode.Id or ForLoopOutNode.Id;
            var source = counted ? ForLoopInNode.Value : definition.InputId;
            var sourceKind = counted ? ForLoopInNode.Id : node.Kind;
            return new(null, new(sourceKind, source), Enum.GetValues<PortType>()
                .Where(type => !counted || type is not PortType.IterationFailures)
                .Select(type => new TypeVariant(type, Shape(node, type))).ToArray());
        }
        return null;
    }

    private static NodeShape Shape(SavedNode node, PortType? inferredType = null) => new(
        GraphPorts.Describe(node).Parameters.Select(Setting.From).ToArray(),
        GraphPorts.Inputs(node, inferredType).Select(PortDescription.From).ToArray(),
        GraphPorts.Outputs(node, inferredType).Select(PortDescription.From).ToArray());

    internal static ProjectFormat DescribeProjectFormat() => new(
        4, ["version", "subnetExport", "options", "graph"], ["nodes", "links"], ["kind", "parameters"],
        ["from", "to", "source", "target"], 0, GraphPorts.Boundary,
        "Use version 4, an explicit Boolean subnetExport (false for ordinary projects, true for a single standalone subnet wrapper), options ({} is allowed), and graph. The project JSON text accepts // line comments and /* ... */ block comments outside strings; validation and execution ignore them. Every graph, including a subnet network, requires nodes and links arrays. A node requires kind and parameters (use {} when there are no settings); x and y are optional finite layout coordinates defaulting to zero. All stored parameter values are JSON strings, including Number and Boolean values. Use describe_node to distinguish required settings, defaults, choices, and connectable parameters. Relative file operands are based on the saved project's directory, not the client working directory.",
        "For every link supply both from and to, even when either is 0. They index the same containing graph's nodes array. source and target are exact output and input port IDs, not labels. A setting can be a target only if connectable. A connected required setting still needs a saved value. Each target receives at most one wire, and cycles are rejected. Match port types unless the target accepts any type or accepts any value type (String, Number, Boolean; For Loop In's value port also accepts Files and FileGroups). Diagnostic locations also use zero-based indices.",
        DescribeDynamicInputs(),
        "Input and Output require port.id, port.label, and port.type. On their own graph, Input emits from 'port' and Output receives at 'port'. A root Input's label defines its CLI parameter name; use set-default and default-value in parameters, not port.parameter. These settings can also receive wires. Use describe_node for type variants.",
        SubnetRules,
        "Use one In, Out, and Metadata card from the same loop family in the same graph with a shared nonempty UUID in loopId. For Each In and Out need the same item type. Loop membership follows wires from In and Metadata until Out; route body results through Out before connecting to consumers outside the body. Loops cannot overlap or nest. See the node:for-loop-in example for a complete wiring.",
        $"Authoring tools accept at most {ProjectFile.MaxDocumentBytes} bytes of UTF-8 JSON, excluding an optional UTF-8 BOM in existing files. Revisions hash the original bytes, including any BOM; writes omit the BOM. Use get_example to retrieve complete JSON, validate_project to check your edited document, and write_project to save it. Structure validation and saving do not run the workflow or test access to workflow operands.");


    private static Stream OpenResource(string name) => typeof(McpAuthoringGuide).Assembly.GetManifestResourceStream(ResourcePrefix + name)
        ?? throw new InvalidOperationException($"Missing embedded authoring resource '{name}'.");

    internal sealed record ExampleInfo(string Id, string Title, string Description);
    internal sealed record ExampleCatalog(ExampleInfo[] Examples);
    internal sealed record ExampleDocument(ExampleInfo Example, string Json)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TemplateUsage? Usage { get; init; }
    }
    internal sealed record ProjectFormat(int Version, string[] DocumentFields, string[] GraphFields, string[] NodeFields,
        string[] LinkFields, int NodeIndexBase, string InternalBoundaryPortId, string Document, string Wiring,
        DynamicInputs DynamicInputs, string Boundaries, string Subnets, string Loops, string Authoring);
    internal sealed record NodeDetail(string Kind, string Name, string Description, bool HasEffects, Setting[] Settings,
        PortDescription[] Inputs, PortDescription[] Outputs, string Behavior, string Example, string[] ProjectExamples,
        string[] RequiredNodeFields,
        DynamicInputs? DynamicInputs, BoundaryShape? Boundary, SelectorVariant[] SelectorVariants, TypeRule? TypeRule)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SavedKind { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? TemplateId { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TemplateUsage? Usage { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Authoring { get; init; }
    }
    internal sealed record DynamicInputs(string OrderField, string OperandIdPattern, string SelectorIdPattern,
        string ReferencePattern, Setting Operand, Setting TypeSelector, string Rules);
    internal sealed record BoundaryShape(string[] PortFields, string InternalPortId, TypeVariant[] Variants);
    internal sealed record SelectorVariant(string SettingId, string Value, NodeShape Shape);
    internal sealed record TypeRule(string? SavedField, PortTypeSource? InferredFrom, TypeVariant[] Variants);
    internal sealed record PortTypeSource(string Kind, string InputPortId);
    internal sealed record NodeShape(Setting[] Settings, PortDescription[] Inputs, PortDescription[] Outputs);
    internal sealed record TypeVariant(PortType Type, NodeShape Shape);
    internal sealed record Setting(string Id, string Label, PortType Type, string DefaultValue, bool Required,
        bool Connectable, bool AcceptsSeries, bool AcceptsAnyValueType, IReadOnlyList<string>? Choices,
        string[]? ChoiceValues, string? TypeSelector, bool IsFolder, bool IsFilePath, bool IsZipPath, bool IsExecutable,
        bool LiteralPath, bool Multiline, string? SuggestionSourceId)
    {
        internal static Setting From(NodeParameter p) => new(p.Id, p.Label, p.Type, p.DefaultValue, !p.Optional,
            p.Connectable, p.AcceptsSeries, p.AcceptsAnyValueType, p.Choices,
            p.Choices is null ? null : Enumerable.Range(0, p.Choices.Count).Select(p.ChoiceValue).ToArray(),
            p.TypeSelector, p.IsFolder, p.IsFilePath, p.IsZipPath, p.IsExecutable, p.LiteralPath, p.Multiline, p.SuggestionSourceId);
    }
}
