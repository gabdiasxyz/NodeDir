using System.Text.Json;
using System.Text.Json.Serialization;

namespace NodeDir.Core;

public static class ProjectFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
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
        var file = JsonSerializer.Deserialize<ProjectVersion>(text, Json)?.Version switch
        {
            1 or 2 => ReadLegacy(text),
            3 or 4 => JsonSerializer.Deserialize<Document>(text, Json),
            _ => null
        };
        if (file is not { Graph: not null, Options: not null })
            throw new InvalidDataException("Unsupported or invalid NodeDir project.");
        file.Graph.Validate();
        return (file.Graph, file.Options);
    }

    public static GraphData Save(string path, GraphData graph, ProjectOptions options, string? pathBase = null)
    {
        graph.Validate();
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var sourceFolder = pathBase ?? Environment.CurrentDirectory;
        var paths = new ProjectPaths(graph);
        var working = paths.Working(sourceFolder, folder);
        var data = paths.Store(working, folder);
        var version = data.Nodes.Any(n => n.Kind == GraphPorts.Subnet || n.Kind == "remove") ||
            data.Links.Any(l => l.Source == "copied-sources") ? 4 : 3;
        WriteAtomically(path, JsonSerializer.Serialize(new Document(version, options, data), Json));
        return working;
    }

    public static GraphData ResolveWorkingPaths(GraphData graph, string pathBase, int depth = 0, string? targetBase = null)
    {
        graph.ValidateAtDepth(depth);
        return new ProjectPaths(graph).Working(pathBase, targetBase ?? pathBase);
    }

    private static Document ReadLegacy(string text)
    {
        var legacy = JsonSerializer.Deserialize<LegacyDocument>(text, Json);
        if (legacy is not { Graph: { Nodes: not null, Links: not null }, Options: not null })
            throw new InvalidDataException("Unsupported or invalid NodeDir project.");
        var nodes = legacy.Graph.Nodes.Select(old =>
        {
            if (old is not { Kind: not null, Value: not null, End: not null } || NodeRegistry.FromLegacy(old.Kind) is not { } definition)
                throw new InvalidDataException("The project contains invalid nodes.");
            var values = definition.Parameters.ToDictionary(parameter => parameter.Id, parameter => parameter.Id switch
            {
                "value" => old.Value,
                "end" => old.End,
                "descending" => old.Descending ? "true" : "false",
                "replacement" => old.Replacement ?? parameter.DefaultValue,
                _ => parameter.DefaultValue
            });
            return new SavedNode(definition.Id, old.X, old.Y, values, old.VariableType, old.EncodedFolderPath);
        }).ToArray();
        var links = legacy.Graph.Links.Select(old =>
        {
            if (old is not { Target: not null } || (uint)old.From >= nodes.Length)
                throw new InvalidDataException("The project contains an invalid connection.");
            return new SavedLink(old.From, old.To, NodeRegistry.Get(nodes[old.From].Kind).OutputId, old.Target.ToLowerInvariant());
        }).ToArray();
        return new(legacy.Version, legacy.Options, new(nodes, links));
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

    private sealed record ProjectVersion(int Version);
    private sealed record Document(int Version, ProjectOptions Options, GraphData Graph);
    private sealed record LegacyDocument(int Version, ProjectOptions Options, LegacyGraph Graph);
    private sealed record LegacyGraph(LegacyNode[] Nodes, LegacyLink[] Links);
    private sealed record LegacyLink(int From, int To, string Target = "Files");
    private sealed record LegacyNode(string Kind, double X, double Y, string Value, string End, bool Descending,
        PortType VariableType = PortType.String, bool EncodedFolderPath = false, string? Replacement = null);
}
