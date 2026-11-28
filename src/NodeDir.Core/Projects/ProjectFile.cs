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
        var file = JsonSerializer.Deserialize<Document>(text, Json);
        if (file is not { Version: 3 or 4, Graph: not null, Options: not null })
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
