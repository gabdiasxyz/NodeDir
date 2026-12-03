using System.Text.Json;
using System.Text.Json.Serialization;

namespace NodeDir.Core;

public static class ProjectFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static (GraphData Graph, ProjectOptions Options, string Folder) Load(string path)
    {
        path = Path.GetFullPath(path);
        var (graph, options) = Parse(File.ReadAllText(path));
        var folder = Path.GetDirectoryName(path)!;
        return (new ProjectPaths(graph).Load(folder), options, folder);
    }

    internal static (GraphData Graph, ProjectOptions Options) Parse(string text)
    {
        var file = JsonSerializer.Deserialize<Document>(text, Json);
        if (file is not { Version: 3 or 4, Graph: not null, Options: not null })
            throw new InvalidDataException("Unsupported or invalid NodeDir project.");
        var graph = RestoreLegacySplitInputs(file.Graph);
        graph.Validate();
        return (graph, file.Options);
    }

    private static GraphData RestoreLegacySplitInputs(GraphData graph)
    {
        if (graph.Nodes is null || graph.Links is null)
            return graph; // The shared validator reports malformed documents.
        var legacyTargets = graph.Links.Where(link => link?.Target == SplitNode.Expression).Select(link => link.To).ToHashSet();
        return graph with
        {
            Nodes = graph.Nodes.Select((node, index) => node switch
            {
                { Network: { } child } => node with { Network = RestoreLegacySplitInputs(child) },
                { Kind: SplitNode.Id } when legacyTargets.Contains(index) => node with { LegacySplitExpressionInput = true },
                _ => node!
            }).ToArray()
        };
    }

    public static GraphData Save(string path, GraphData graph, ProjectOptions options, string? pathBase = null)
    {
        graph.Validate();
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var sourceFolder = pathBase ?? Environment.CurrentDirectory;
        var paths = new ProjectPaths(graph);
        var working = paths.Working(sourceFolder, folder);
        var data = PinConnectedPropertyTypes(paths.Store(working, folder));
        var version = data.Nodes.Any(n => n.Kind == GraphPorts.Subnet || n.Kind == "remove") ||
            data.Links.Any(l => l.Source == "copied-sources") ? 4 : 3;
        WriteAtomically(path, JsonSerializer.Serialize(new Document(version, options, data), Json));
        return working;
    }

    private static GraphData PinConnectedPropertyTypes(GraphData graph)
    {
        var connected = graph.Links.Where(link => link.Source == FileAttributeValues.OutputId)
            .Select(link => link.From).ToHashSet();
        return graph with
        {
            Nodes = graph.Nodes.Select((node, index) =>
            {
                if (node.Network is { } child)
                    return node with { Network = PinConnectedPropertyTypes(child) };
                if (node.Kind != ReadPropertyNode.Definition.Id || !connected.Contains(index) ||
                    node.Parameters.GetValueOrDefault(FileAttributeValues.TypeId, "Auto") != "Auto")
                    return node;
                var type = GraphPorts.Outputs(node).Single(port => port.Id == FileAttributeValues.OutputId).Type;
                return node with { Parameters = new(node.Parameters) { [FileAttributeValues.TypeId] = type.ToString() } };
            }).ToArray()
        };
    }

    public static GraphData ResolveWorkingPaths(GraphData graph, string pathBase, int depth = 0, string? targetBase = null)
    {
        graph.ValidateAtDepth(depth);
        return new ProjectPaths(graph).Working(pathBase, targetBase ?? pathBase);
    }

    public static void WriteAtomically(string path, string contents)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, contents);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private sealed record Document(int Version, ProjectOptions Options, GraphData Graph);
}
