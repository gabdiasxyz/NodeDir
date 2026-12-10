using System.Text.Json;
using NodeDir.Core;

internal static class ProjectArguments
{
    internal const string ParameterUsage = " [--param name=value]...";

    internal static bool TryParse(ReadOnlySpan<string> arguments, out RunPermissions permissions,
        out Dictionary<string, string> values, out string? parameterError)
    {
        permissions = default;
        values = new(StringComparer.Ordinal);
        parameterError = null;
        var flags = new List<string>();
        for (var i = 0; i < arguments.Length; i++)
        {
            var arg = arguments[i];
            if (arg != "--param") { flags.Add(arg); continue; }
            var pair = ++i == arguments.Length ? "" : arguments[i];
            var equals = pair.IndexOf('=');
            if (equals < 0)
            {
                parameterError = "--param requires name=value.";
                return false;
            }
            var key = pair[..equals].Trim();
            if (key.Length == 0)
            {
                parameterError = "--param requires a nonempty name in name=value.";
                return false;
            }
            if (!values.TryAdd(key, pair[(equals + 1)..]))
            {
                parameterError = $"Duplicate project parameter '{key}'.";
                return false;
            }
        }
        return RunPermissions.TryParse(flags.ToArray(), out permissions);
    }

    private static GraphData? ExportedSubnet(GraphData graph) =>
        graph.IsSubnetExport ? graph.StandaloneSubnet : null;

    internal static void ValidateNames(GraphData graph) => ProjectParameterNames.ValidateInterface(ExportedSubnet(graph) ?? graph);

    internal static GraphData Bind(GraphData graph, string folder, IReadOnlyDictionary<string, string> values)
    {
        ValidateNames(graph);
        var exported = ExportedSubnet(graph);
        var interfaceGraph = exported ?? graph;
        var ports = interfaceGraph.Nodes.Where(node => node.Kind == GraphPorts.Input)
            .ToDictionary(node => ProjectInputs.Name(node.Port!.Label), StringComparer.Ordinal);
        foreach (var key in values.Keys)
            if (!ports.ContainsKey(key)) throw new InvalidDataException($"Unknown project parameter '{key}'.");
        var bound = interfaceGraph with { Nodes = interfaceGraph.Nodes.Select(node =>
        {
            if (node.Kind != GraphPorts.Input || !values.TryGetValue(ProjectInputs.Name(node.Port!.Label), out var value)) return node;
            if (value is null) throw new InvalidDataException("A project parameter value cannot be null.");
            var result = ProjectInputs.Parse(node.Port!, value, folder, cli: true);
            if (result.Error is { } error) throw new InvalidDataException(error);
            return node with { CliInput = result };
        }).ToArray() };
        if (exported is null)
        {
            WorkflowEvaluation.ValidateCliInputDefaults(bound, folder, exportedSubnet: false);
            return bound;
        }

        // Keep the wrapper as the standalone execution root, including its saved bindings.
        // Export consumers would change which child branches run and in what order.
        var project = graph with { Nodes = [graph.Nodes[0] with { Network = bound }] };
        WorkflowEvaluation.ValidateCliInputDefaults(project, folder, exportedSubnet: true);
        return project;
    }

    internal static void Describe(GraphData graph, bool detailed)
    {
        var interfaceGraph = ExportedSubnet(graph) ?? graph;
        Console.WriteLine("Project parameters:");
        var any = false;
        for (var i = 0; i < interfaceGraph.Nodes.Length; i++)
        {
            var node = interfaceGraph.Nodes[i];
            if (node.Kind != GraphPorts.Input) continue;
            any = true;
            var consumers = interfaceGraph.Links.Where(link => link.From == i)
                .Select(link => GraphPorts.Describe(interfaceGraph.Nodes[link.To]).Name).Distinct();
            Console.WriteLine($"  {ProjectInputs.Name(node.Port!.Label)} (Input {Quote(node.Port.Label)} from {string.Join(", ", consumers.DefaultIfEmpty("unconnected"))})");
        }
        if (!any) Console.WriteLine("  (none)");

        Console.WriteLine("\nNodes (graph order):");
        if (graph.Nodes.Length == 0) Console.WriteLine("  (none)");
        DescribeNodes(graph, detailed, "  ", "");
    }

    private static void DescribeNodes(GraphData graph, bool detailed, string indent, string prefix)
    {
        var types = GraphPorts.ResolveInferredTypes(graph);
        for (var i = 0; i < graph.Nodes.Length; i++)
        {
            var node = graph.Nodes[i];
            var definition = GraphPorts.Describe(node);
            var number = $"{prefix}{i + 1}";
            if (detailed && i != 0) Console.WriteLine();
            Console.WriteLine($"{indent}{number}. {definition.Name}" + (GraphData.HasConditionalOutputs(node) ? " [runtime-controlled routing]" : ""));
            if (detailed)
                foreach (var parameter in definition.Parameters)
                {
                    var wire = graph.Links.FirstOrDefault(link => link.To == i && link.Target == parameter.Id);
                    var literal = Quote(node.Parameters.GetValueOrDefault(parameter.Id, parameter.DefaultValue));
                    if (wire is null) Console.WriteLine($"{indent}    {parameter.Label}: {literal}");
                    else
                    {
                        var source = graph.Nodes[wire.From];
                        var port = GraphPorts.Outputs(source, types.GetValueOrDefault(wire.From)).Single(p => p.Id == wire.Source);
                        Console.WriteLine($"{indent}    {parameter.Label}: from {prefix}{wire.From + 1}. {GraphPorts.Describe(source).Name} / {port.Label}");
                        Console.WriteLine($"{indent}      Saved value when disconnected: {literal}");
                    }
                }
            if (node.Network is { } child) DescribeNodes(child, detailed, indent + "    ", number + ".");
        }
    }

    private static readonly JsonSerializerOptions DisplayJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string Quote(string value) => JsonSerializer.Serialize(value, DisplayJson);
}
