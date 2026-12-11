using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using NodeDir.Core;

internal static partial class McpAuthoringGuide
{
    private const string NodePrefix = "node:";
    private const string TemplatePrefix = "template:";
    private const string TemplateAuthoring = "The palette ID is for discovery; the saved node has kind 'subnet', a bare templateId, and the shipped network. " +
        "Match wrapper wires to child boundary IDs; use 'port' inside the child graph. Input precedence is CLI override (where available), containing wire, enabled local default (wired Default Value takes priority over its literal), then the promoted wrapper fallback. Keep saved fallback keys even when wired. " +
        "Wires index saved node order, not execution order; dependencies and Run Queue govern execution. Keep per-file values with their original file rows to preserve provenance when filtering or reordering. " +
        "Validation reads no workflow operands. Preview may defer effects or return samples; inspect them separately from the outcome of an explicit Run.";

    private static readonly Lazy<Dictionary<string, NodeProject>> NodeProjects = new(LoadNodeProjects);
    private static readonly Dictionary<string, SubnetTemplate.CatalogEntry> TemplateCatalog =
        SubnetTemplate.Catalog.ToDictionary(item => item.PaletteId, StringComparer.Ordinal);
    private static readonly Lazy<Dictionary<string, TemplateFixture>> TemplateFixtures = new(LoadTemplateFixtures);

    internal static ExampleCatalog ListExamples(
        [Description("Optional exact example category: node or template.")] string? category = null,
        [Description("Optional exact registry kind, subnet, or template:<id> palette ID. Matches the dedicated example.")] string? kind = null)
    {
        if (category is not (null or "node" or "template"))
            throw new McpException("Unknown example category. Use node or template.");
        if (kind is not null)
        {
            if (category is null or "template" && TemplateCatalog.TryGetValue(kind, out var template))
                return new([TemplateInfo(template)]);
            if (category is null or "node" && NodeProjects.Value.TryGetValue(NodePrefix + kind, out var node))
                return new([node.Info]);
            return new([]);
        }
        return new([
            .. (category is null or "node" ? NodeProjects.Value.Values.Select(node => node.Info) : []),
            .. (category is null or "template" ? TemplateCatalog.Values.Select(TemplateInfo) : [])
        ]);
    }

    internal static ExampleDocument GetExample([Description("Exact bundled example ID from list_examples, without the .ndir extension.")] string id)
    {
        ExampleDocument reply;
        if (TemplateCatalog.TryGetValue(id, out var template))
            reply = BuildTemplateExample(template);
        else if (id.StartsWith(NodePrefix, StringComparison.Ordinal) && NodeProjects.Value.TryGetValue(id, out var node))
            reply = new(node.Info, node.Json);
        else
            throw new McpException("Unknown example ID. Use an exact ID from list_examples.");
        ProjectCommands.Validate(reply.Json);
        return reply;
    }

    private static ExampleInfo TemplateInfo(SubnetTemplate.CatalogEntry template) =>
        new(template.PaletteId, template.Name, template.Description);

    private static NodeDetail DescribeTemplate(string id)
    {
        if (!TemplateCatalog.TryGetValue(id, out var template))
            throw new McpException("Unknown template palette ID. Use list_examples with category 'template'.");
        var wrapper = SubnetTemplate.Instantiate(id);
        var shape = Shape(wrapper);
        var usage = TemplateUse(TemplateFixtures.Value[id]);
        return new(id, template.Name, template.Description, HasEffects(wrapper), shape.Settings, shape.Inputs, shape.Outputs,
            usage.Composition, usage.ExpectedOutput, [id], ["kind", "parameters", "name", "network"], null, null, [], null)
        {
            SavedKind = GraphPorts.Subnet, TemplateId = wrapper.TemplateId, Usage = usage, Authoring = TemplateAuthoring
        };

        static bool HasEffects(SavedNode node) => node.Network is { } network
            ? network.Nodes.Any(HasEffects)
            : NodeRegistry.Get(node.Kind).HasEffects;
    }

    private static ExampleDocument BuildTemplateExample(SubnetTemplate.CatalogEntry template)
    {
        var fixture = TemplateFixtures.Value[template.PaletteId];
        var shipped = JsonNode.Parse(SubnetTemplate.ReadDocument(template.PaletteId))!;
        var wrapper = shipped["graph"]!["nodes"]![0]!.AsObject();
        // Project only the shipped interface. Retain the exact serialized child network and its saved order.
        var saved = wrapper.Deserialize<SavedNode>(ProjectCommands.Json)!;
        var inputs = GraphPorts.Inputs(saved);
        var outputs = GraphPorts.Outputs(saved);
        var boundaryInputs = inputs.Where(port => port.Parameter is null).ToArray();
        RequireCoverage(fixture.Inputs.Keys, boundaryInputs.Select(port => port.Id), template.PaletteId + " fixture inputs");
        var parameters = wrapper["parameters"]!.AsObject();
        foreach (var (key, value) in fixture.Parameters)
        {
            if (!parameters.ContainsKey(key))
                throw new InvalidDataException($"Unknown fixture parameter '{key}' for '{template.PaletteId}'.");
            parameters[key] = value;
        }

        var nodes = new JsonArray(wrapper.DeepClone());
        var links = new JsonArray();
        nodes[0]!["x"] = 320;
        nodes[0]!["y"] = 0;
        foreach (var port in boundaryInputs)
        {
            var from = nodes.Count;
            nodes.Add(Boundary(GraphPorts.Input, port, 0, (from - 1) * 140, new()
            {
                [InputNode.SetDefault] = "true", [InputNode.DefaultValue] = fixture.Inputs[port.Id]
            }));
            Link(from, 0, GraphPorts.Boundary, port.Id);
        }
        foreach (var id in fixture.AbsoluteParameters ?? [])
        {
            // Some shipped recipes demand absolute paths for both launch and output guard. Use the
            // same portable Build Path value for both, without reading the project directory in MCP.
            if (!fixture.Parameters.TryGetValue(id, out var path))
                throw new InvalidDataException($"No fixture path for '{template.PaletteId}' parameter '{id}'.");
            var from = nodes.Count;
            nodes.Add(new JsonObject
            {
                ["kind"] = "build-path", ["x"] = 0, ["y"] = (from - 1) * 140,
                ["parameters"] = new JsonObject { ["base"] = ".", ["relative"] = path }
            });
            Link(from, 0, "value", id);
        }
        for (var index = 0; index < outputs.Length; index++)
        {
            var to = nodes.Count;
            nodes.Add(Boundary(GraphPorts.Output, outputs[index], 680, index * 140, new()));
            Link(0, to, outputs[index].Id, GraphPorts.Boundary);
        }
        // Disable editor auto-preview for examples with disposable placeholders/effects. Execution is separate.
        var document = new JsonObject
        {
            ["version"] = shipped["version"]!.DeepClone(), ["subnetExport"] = false,
            ["options"] = new JsonObject { ["automaticPreview"] = false },
            ["graph"] = new JsonObject { ["nodes"] = nodes, ["links"] = links }
        };
        return new(TemplateInfo(template), document.ToJsonString(new JsonSerializerOptions(ProjectCommands.Json) { WriteIndented = true }))
        {
            Usage = TemplateUse(fixture)
        };

        void Link(int from, int to, string source, string target) => links.Add(new JsonObject
        {
            ["from"] = from, ["to"] = to, ["source"] = source, ["target"] = target
        });

        static JsonObject Boundary(string kind, GraphPort port, int x, int y, JsonObject parameters) => new()
        {
            ["kind"] = kind, ["x"] = x, ["y"] = y, ["parameters"] = parameters,
            ["port"] = new JsonObject { ["id"] = port.Id, ["label"] = port.Label, ["type"] = port.Type.ToString() }
        };
    }

    private static TemplateUsage TemplateUse(TemplateFixture fixture)
    {
        string[] warnings = ["MCP only retrieves and structurally validates the document. Use a disposable fixture and run it explicitly.",
            .. (fixture.WindowsTool is { } tool ? new[] { $"Windows: {tool}. Run launches the tool and writes outputs; start with a vacant destination. Review the shipped command and pass --allow-run-tool for explicit CLI execution." } : []),
            .. (fixture.Warnings ?? [])];
        return new(fixture.Setup, fixture.ExpectedOutput, warnings, fixture.Composition);
    }

    private static Dictionary<string, NodeProject> LoadNodeProjects()
    {
        var titles = NodeRegistry.All.ToDictionary(item => item.Id, item => item.Name, StringComparer.Ordinal);
        titles.Add(GraphPorts.Subnet, "Subnet");
        var projects = new Dictionary<string, NodeProject>(StringComparer.Ordinal);
        using var stream = OpenResource("examples.nodes.json");
        using var document = JsonDocument.Parse(stream);
        foreach (var item in document.RootElement.EnumerateObject())
        {
            var id = NodePrefix + item.Name;
            var description = item.Value.GetProperty("description").GetString();
            var behavior = item.Value.GetProperty("behavior").GetString();
            var recipe = item.Value.GetProperty("example").GetString();
            var example = item.Value.GetProperty("document");
            if (!titles.TryGetValue(item.Name, out var title) || string.IsNullOrWhiteSpace(description) ||
                string.IsNullOrWhiteSpace(behavior) || string.IsNullOrWhiteSpace(recipe) ||
                example.ValueKind != JsonValueKind.Object ||
                !projects.TryAdd(id, new(new(id, title, description), behavior, recipe, example.GetRawText())))
                throw new InvalidDataException($"Unexpected, incomplete, or duplicate node guide '{id}'.");
        }
        RequireCoverage(projects.Keys, titles.Keys.Select(kind => NodePrefix + kind), "node examples");
        return projects;
    }

    private static Dictionary<string, TemplateFixture> LoadTemplateFixtures()
    {
        using var stream = OpenResource("examples.templates.json");
        using var document = JsonDocument.Parse(stream);
        var fixtures = document.RootElement.EnumerateObject().ToDictionary(item => TemplatePrefix + item.Name,
            item => item.Value.Deserialize<TemplateFixture>(ProjectCommands.Json)!, StringComparer.Ordinal);
        RequireCoverage(fixtures.Keys, TemplateCatalog.Keys, "template examples");
        if (fixtures.Values.Any(fixture => string.IsNullOrWhiteSpace(fixture.Composition)))
            throw new InvalidDataException("Every template requires a description of how it is assembled.");
        return fixtures;
    }

    private static void RequireCoverage(IEnumerable<string> actual, IEnumerable<string> expected, string resource)
    {
        if (!actual.ToHashSet(StringComparer.Ordinal).SetEquals(expected))
            throw new InvalidDataException($"Embedded {resource} must cover exactly the corresponding shipped inventory.");
    }

    private sealed record NodeProject(ExampleInfo Info, string Behavior, string Example, string Json);
    private sealed record TemplateFixture(Dictionary<string, string> Parameters, Dictionary<string, string> Inputs,
        string Setup, string ExpectedOutput, string Composition, string? WindowsTool = null, string[]? Warnings = null, string[]? AbsoluteParameters = null);
    internal sealed record TemplateUsage(string Setup, string ExpectedOutput, string[] Warnings, string Composition);
}
