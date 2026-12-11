using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        var (graph, options, folder, _) = LoadWithAlias(path);
        return (graph, options, folder);
    }

    internal static (GraphData Graph, ProjectOptions Options, string Folder, string? Alias) LoadWithAlias(string path)
    {
        path = Path.GetFullPath(path);
        var (graph, options, alias) = ParseDocument(File.ReadAllText(path));
        var folder = Path.GetDirectoryName(path)!;
        return (new ProjectPaths(graph).Load(folder), options, folder, alias);
    }

    internal static (GraphData Graph, ProjectOptions Options) Parse(string text)
    {
        var (graph, options, _) = ParseDocument(text);
        return (graph, options);
    }

    internal static (GraphData Graph, ProjectOptions Options, string? Alias) ReadStructure(string path) =>
        ParseDocument(File.ReadAllText(path));

    private static (GraphData Graph, ProjectOptions Options, string? Alias) ParseDocument(string text)
    {
        var file = JsonSerializer.Deserialize<Document>(text, Json);
        if (file is not { Version: 3 or 4, Graph: not null, Options: not null })
            throw new InvalidDataException("Unsupported or invalid NodeDir project.");
        var graph = RestoreLegacySplitInputs(file.Graph);
        graph.Validate();
        // Before the marker existed, valid sole-wrapper exports and ordinary saves could
        // be identical. Keep the legacy CLI interface unless the child could not expose it.
        var subnetExport = file.SubnetExport ?? (graph.StandaloneSubnet is { } child && ProjectParameterNames.InvalidLabel(child) is null);
        if (file.SubnetExport == true)
            ValidateSubnetExport(graph);
        return (graph with { IsSubnetExport = subnetExport }, file.Options, file.Alias);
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

    public static GraphData Save(string path, GraphData graph, ProjectOptions options, string? pathBase = null,
        bool preserveAlias = true, bool subnetExport = false)
    {
        graph.Validate();
        if (subnetExport)
            ValidateSubnetExport(graph);
        graph = graph with { IsSubnetExport = subnetExport };
        path = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(path)!;
        var sourceFolder = pathBase ?? Environment.CurrentDirectory;
        var paths = new ProjectPaths(graph);
        var working = paths.Working(sourceFolder, folder);
        var data = PinConnectedPropertyTypes(paths.Store(working, folder));
        var version = data.Nodes.Any(n => n.Kind == GraphPorts.Subnet || n.Kind == "remove") ||
            data.Links.Any(l => l.Source == "copied-sources") ? 4 : 3;
        WithWriteLock(path, () => WriteAtomically(path,
            JsonSerializer.Serialize(new Document(version, options, data, preserveAlias ? ReadAlias(path) : null, subnetExport), Json)));
        return working;
    }

    private static void ValidateSubnetExport(GraphData graph) => ProjectParameterNames.ValidateInterface(
        graph.StandaloneSubnet ?? throw new InvalidDataException("A subnet export must contain a single standalone subnet."));

    internal static string? ReadAlias(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                string? alias = null;
                foreach (var property in document.RootElement.EnumerateObject())
                    if (property.Name.Equals("alias", StringComparison.OrdinalIgnoreCase))
                        alias = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                return alias;
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            // A missing or replaced project has no alias to preserve.
        }
        return null;
    }

    internal static void SetAlias(string path, string? alias, string? expectedAlias) => WithWriteLock(path, () =>
    {
        var text = File.ReadAllText(path);
        var (graph, _, previousAlias) = ParseDocument(text);
        if (previousAlias != expectedAlias)
            throw new IOException("The project's alias changed. Retry the command.");
        _ = new ProjectPaths(graph).Load(Path.GetDirectoryName(path)!);
        if (previousAlias == alias) return;
        var document = JsonNode.Parse(text)!.AsObject();
        foreach (var key in document.Select(property => property.Key)
                     .Where(key => key.Equals("alias", StringComparison.OrdinalIgnoreCase)).ToArray())
            document.Remove(key);
        if (alias is not null) document["alias"] = alias;
        WriteAtomically(path, document.ToJsonString(Json), requireExisting: true);
    });

    internal static void WithWriteLock(string path, Action action)
    {
        var key = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
        using var mutex = new Mutex(false, "NodeDir.File." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                throw new IOException($"Another NodeDir process is updating '{path}'. Retry the command.");
        }
        catch (AbandonedMutexException) { } // Ownership is granted; atomic writes leave a complete file.
        try { action(); }
        finally { mutex.ReleaseMutex(); }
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

    // Convert exposed clipboard defaults after rebasing the original subnet, before replacing its port IDs.
    public static GraphData ConvertClipboardRootFolders(SavedNode rebasedWrapper, GraphData root) =>
        new ProjectPaths(root).ConvertClipboardRootFolders(rebasedWrapper);

    public static void WriteAtomically(string path, string contents) => WriteAtomically(path, contents, requireExisting: false);

    internal static void WriteAtomically(string path, string contents, bool requireExisting, Encoding? encoding = null)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (encoding is null)
                File.WriteAllText(temporary, contents);
            else
                File.WriteAllText(temporary, contents, encoding);
            if (requireExisting)
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private sealed record Document(int Version, ProjectOptions Options, GraphData Graph, string? Alias = null, bool? SubnetExport = null);
}
