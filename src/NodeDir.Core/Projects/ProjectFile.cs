using System.Text.Json;
using System.Text.Json.Serialization;

namespace NodeDir.Core;

public static class ProjectFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static (GraphData Graph, ProjectOptions Options, string Folder) Load(string path)
    {
        path = Path.GetFullPath(path);
        var text = File.ReadAllText(path);
        var file = JsonSerializer.Deserialize<ProjectVersion>(text, Json)?.Version switch
        {
            1 or 2 => ReadLegacy(text),
            3 => JsonSerializer.Deserialize<Document>(text, Json),
            _ => null
        };
        if (file is not { Graph: not null, Options: not null })
            throw new InvalidDataException("Unsupported or invalid NodeDir project.");
        file.Graph.Validate();
        var folder = Path.GetDirectoryName(path)!;
        var data = TransformPaths(file.Graph, value => ResolveRelativePath(value, folder), includeEncodedVariables: true);
        return (data, file.Options, folder);
    }

    public static GraphData Save(string path, GraphData graph, ProjectOptions options, string? pathBase = null)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var sourceFolder = pathBase ?? Environment.CurrentDirectory;
        var working = ResolveWorkingPaths(graph, sourceFolder);
        var folderVariables = working.Links.Where(FeedsFolder).Select(link => link.From).ToHashSet();
        var textVariables = working.Links.Where(link => !FeedsFolder(link)).Select(link => link.From).ToHashSet();
        working = working with
        {
            Nodes = working.Nodes.Select((node, index) =>
            {
                if (!folderVariables.Contains(index) || !NodeRegistry.Get(node.Kind).HasVariableOutput ||
                    !node.Parameters.TryGetValue("value", out var literal) || string.IsNullOrWhiteSpace(literal))
                    return node;
                var value = literal.Trim();
                var resolved = Path.GetFullPath(value, sourceFolder);
                // A shared string may also be consumed verbatim, for example as a Scan extension.
                if (textVariables.Contains(index) && !Path.IsPathFullyQualified(value))
                {
                    if (!string.Equals(resolved, Path.GetFullPath(value, folder), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Use separate variables for folder paths and text before saving in a different folder.");
                    return node;
                }
                return node with { Parameters = new(node.Parameters) { ["value"] = resolved }, EncodedFolderPath = true };
            }).ToArray()
        };
        var data = TransformPaths(working, value => MakeRelativePath(value, folder), includeEncodedVariables: true);
        WriteAtomically(path, JsonSerializer.Serialize(new Document(3, options, data), Json));
        return working;

        bool FeedsFolder(SavedLink link) =>
            NodeRegistry.Get(working.Nodes[link.To].Kind).Parameters.Any(parameter => parameter.Id == link.Target && parameter.IsFolder);
    }

    public static GraphData ResolveWorkingPaths(GraphData graph, string pathBase) =>
        TransformPaths(graph, value => Path.GetFullPath(value.Trim(), pathBase), includeEncodedVariables: false);

    private static GraphData TransformPaths(GraphData graph, Func<string, string> transform, bool includeEncodedVariables) => graph with
    {
        Nodes = graph.Nodes.Select(node =>
        {
            var folders = NodeRegistry.Get(node.Kind).Parameters.Where(parameter => parameter.IsFolder).Select(parameter => parameter.Id);
            if (includeEncodedVariables && node.EncodedFolderPath)
                folders = folders.Append("value");
            var values = new Dictionary<string, string>(node.Parameters);
            foreach (var id in folders)
                if (!string.IsNullOrWhiteSpace(values[id]))
                    values[id] = transform(values[id]);
            return node with { Parameters = values };
        }).ToArray()
    };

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

    private static string MakeRelativePath(string value, string folder)
    {
        var relative = Path.GetRelativePath(folder, Path.GetFullPath(value, folder));
        if (Path.IsPathRooted(relative))
            throw new InvalidDataException("Source folders and the project file must be on the same drive.");
        return relative.Replace('\\', '/');
    }

    private static string ResolveRelativePath(string value, string folder) => Path.IsPathRooted(value)
        ? throw new InvalidDataException("Project paths must be relative.") : Path.GetFullPath(value, folder);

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
