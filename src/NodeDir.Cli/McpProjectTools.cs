using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NodeDir.Core;

internal sealed class McpProjectTools(ProjectWorkspace workspace)
{
    private const string SubnetAuthoring = "A subnet is not a registry entry. Save kind 'subnet' with a name, parameters, and a network containing its nodes and links.";
    private static readonly NodeCatalog Catalog = new(NodeRegistry.All.Select(Describe).ToArray());

    public McpServerOptions Options() => new()
    {
        ServerInfo = new Implementation
        {
            Name = "nodedir",
            Version = typeof(McpProjectTools).Assembly.GetName().Version!.ToString()
        },
        ServerInstructions = "Use list_nodes to discover kinds, describe_node for a kind's authoring details (including subnet), describe_project_format for saved JSON rules, and list_examples/get_example for complete validated projects. Validate before writing in the configured workspace. No tool runs a project.",
        ToolCollection = new()
        {
            Tool("list_nodes", ListNodes, "List built-in node registry entries, or get one entry's default settings and ports. Use describe_node for detailed authoring help. " + SubnetAuthoring),
            Tool("describe_node", McpAuthoringGuide.DescribeNode, "Describe one exact node kind, subnet, or template:<id> palette ID: saved settings, typed ports, effects, and authoring examples."),
            Tool("describe_project_format", McpAuthoringGuide.DescribeProjectFormat, "Explain the saved .ndir document, wire endpoints and IDs, dynamic inputs, typed boundaries, subnet promotions, and loop trios."),
            Tool("list_examples", McpAuthoringGuide.ListExamples, "List complete .ndir examples for registry nodes, subnet, and shipped templates. Optionally filter by category or exact kind. Listing does not run a project."),
            Tool("get_example", McpAuthoringGuide.GetExample, "Return a complete, structurally validated .ndir document by exact example ID. Does not access the workspace or run the workflow. Some examples have effects if run explicitly."),
            Tool("read_project", ReadProject, "Read and structurally validate a saved project. Returns its complete JSON text and revision."),
            Tool("validate_project", ValidateProject, "Check a complete NodeDir project JSON document without running it or accessing its graph operands."),
            Tool("write_project", WriteProject, "Validate and save complete JSON. Existing projects require their exact prior revision.", readOnly: false)
        }
    };

    private static McpServerTool Tool(string name, Delegate method, string description, bool readOnly = true) =>
        McpServerTool.Create(method, new McpServerToolCreateOptions
        {
            Name = name,
            Description = description,
            UseStructuredContent = true,
            ReadOnly = readOnly,
            Destructive = !readOnly,
            OpenWorld = false,
            SerializerOptions = ProjectCommands.Json
        });

    private static NodeCatalog ListNodes([Description("Optional exact registry kind ID, e.g. build-string. Omit to list all registry entries.")] string? kind = null)
    {
        if (kind is null) return Catalog;
        if (kind == GraphPorts.Subnet)
            throw new McpException(SubnetAuthoring);
        var node = Catalog.Nodes.FirstOrDefault(node => node.Kind == kind)
            ?? throw new McpException("Unknown node kind. Use an exact kind ID from list_nodes.");
        return new([node]);
    }

    private ProjectDocument ReadProject([Description("Workspace-relative path ending in .ndir.")] string path) =>
        ReportDocumentErrors(() => workspace.Read(path));

    private static ProjectValidation ValidateProject([Description("Complete .ndir document as a JSON string.")] string json) =>
        ReportDocumentErrors(() => ProjectCommands.Validate(json));

    private ProjectRevision WriteProject([Description("Workspace-relative path ending in .ndir.")] string path,
        [Description("Complete .ndir document as a JSON string.")] string json,
        [Description("Exact revision from read_project or write_project. Omit or pass null only to create a new file.")] string? expectedRevision = null) =>
        ReportDocumentErrors(() => workspace.Write(path, json, expectedRevision));

    private static T ReportDocumentErrors<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (Exception error) when (StartupCommands.IsDocumentError(error))
        {
            throw new McpException(error.Message, error);
        }
    }

    private static NodeDescription Describe(NodeDefinition definition)
    {
        var boundary = definition.Id is GraphPorts.Input or GraphPorts.Output
            ? new BoundaryPort(GraphPorts.Boundary, "Value", PortType.String) : null;
        var node = new SavedNode(definition.Id, 0, 0, new(), Port: boundary);
        var fields = GraphPorts.Describe(node).Parameters.ToArray();
        return new(definition.Id, definition.Name, definition.Description, definition.HasEffects, fields,
            GraphPorts.Inputs(node).Select(PortDescription.From).ToArray(),
            GraphPorts.Outputs(node).Select(PortDescription.From).ToArray());
    }

    private sealed record NodeCatalog(NodeDescription[] Nodes);
    private sealed record NodeDescription(string Kind, string Name, string Description, bool HasEffects,
        NodeParameter[] Settings, PortDescription[] Inputs, PortDescription[] Outputs);
    internal sealed record PortDescription(string Id, string Label, PortType Type, bool AcceptsAnyType, bool AcceptsAnyValueType)
    {
        public static PortDescription From(GraphPort port) => new(port.Id, port.Label, port.Type, port.AcceptsAnyType,
            port.AcceptsAnyValueType || port.Parameter?.AcceptsAnyValueType == true);
    }
}
