using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace NodeDir.Core;

public static partial class ProjectFile
{
    private const int CurrentVersion = 4;
    internal const int MaxDocumentBytes = 16 * 1024 * 1024;
    private static readonly Encoding DocumentEncoding = new UTF8Encoding(false, throwOnInvalidBytes: true);
    // Consume a UTF-8 BOM as a preamble, without switching back to a replacement decoder.
    private static readonly Encoding ProjectReaderEncoding = new UTF8Encoding(true, throwOnInvalidBytes: true);
    private static readonly JsonDocumentOptions ProjectDocumentJson = new() { CommentHandling = JsonCommentHandling.Skip };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        AllowDuplicateProperties = false,
        ReadCommentHandling = JsonCommentHandling.Skip,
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
        return LoadProjectText(path, ReadProjectText(path));
    }

    internal static (GraphData Graph, ProjectOptions Options, string? Comments) LoadForEditor(string path)
    {
        path = Path.GetFullPath(path);
        var text = ReadProjectText(path);
        var (graph, options, _, _) = LoadProjectText(path, text);
        return (graph, options, CollectComments(text));
    }

    private static (GraphData Graph, ProjectOptions Options, string Folder, string? Alias) LoadProjectText(string path, string text)
    {
        var (graph, options, alias) = ParseDocument(text);
        var folder = Path.GetDirectoryName(path)!;
        return (new ProjectPaths(graph).Load(folder), options, folder, alias);
    }

    private static string? CollectComments(string text)
    {
        if (!text.Contains("//", StringComparison.Ordinal) && !text.Contains("/*", StringComparison.Ordinal))
            return null;

        // The editor rewrites the graph. Keep comment text in source order above
        // the new JSON, without relying on fields or nodes staying in place.
        var bytes = DocumentEncoding.GetBytes(text);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow });
        StringBuilder? comments = null;
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.Comment) continue;
            var start = (int)reader.TokenStartIndex;
            var end = (int)reader.BytesConsumed;
            while (end > start && bytes[end - 1] is (byte)'\r' or (byte)'\n') end--;
            (comments ??= new()).Append(DocumentEncoding.GetString(bytes.AsSpan(start, end - start))).Append('\n');
        }
        return comments?.ToString();
    }

    internal static (GraphData Graph, ProjectOptions Options) Parse(string text)
    {
        var (graph, options, _) = ParseDocument(text);
        return (graph, options);
    }

    internal static (GraphData Graph, ProjectOptions Options, string? Alias) ReadStructure(string path)
    {
        var project = ParseDocument(ReadProjectText(path));
        new ProjectPaths(project.Graph).ValidateSaved();
        return project;
    }

    /// <summary>Reads size-limited UTF-8 authoring JSON without its optional BOM, and hashes the original bytes for the revision.</summary>
    public static (string Json, string Revision) ReadDocument(string path)
    {
        using var file = OpenDocument(path);
        return ReadDocument(file);
    }

    internal static (string Json, string Revision) ReadDocument(Stream file)
    {
        var snapshot = ReadDocumentSnapshot(file);
        _ = InspectDocument(snapshot.Json);
        return snapshot;
    }

    /// <summary>Checks the current project format and graph without evaluating the graph or its operands.</summary>
    public static void ValidateDocument(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        CheckDocumentSize(DocumentEncoding.GetByteCount(json));
        _ = InspectDocument(json);
    }

    /// <summary>Publishes authored JSON with relative operands based at the target directory and retains the target's CLI alias.</summary>
    /// <param name="path">The target project path.</param>
    /// <param name="json">A document in the current project format.</param>
    /// <param name="expectedRevision">Null to create only; otherwise, the revision returned by <see cref="ReadDocument"/> or a prior write.</param>
    /// <returns>The revision of the published bytes.</returns>
    public static string WriteDocument(string path, string json, string? expectedRevision)
    {
        path = NormalizeProjectPath(path);
        string revision = null!;
        WithNormalizedWriteLock(path, () =>
        {
            using var current = expectedRevision is null ? null : OpenDocument(path);
            revision = WriteDocument(json, expectedRevision, current, (bytes, replace) =>
                PublishAtomically(path, temporary => File.WriteAllBytes(temporary, bytes), replace, overwrite: false));
        });
        return revision;
    }

    // The caller owns the target's lock and controls how the verified stream is opened and published.
    internal static string WriteDocument(string json, string? expectedRevision, Stream? current, Action<byte[], bool> publish)
    {
        ArgumentNullException.ThrowIfNull(json);
        CheckDocumentSize(DocumentEncoding.GetByteCount(json));
        var (hasAlias, authoredAlias) = InspectDocument(json);
        string? existingAlias = null;
        if (expectedRevision is not null)
        {
            var snapshot = ReadDocumentSnapshot(current ?? throw new FileNotFoundException("The saved project is missing."));
            if (!string.Equals(snapshot.Revision, expectedRevision, StringComparison.Ordinal))
                throw new IOException("The project's revision changed. Read the document before retrying.");
            existingAlias = InspectDocument(snapshot.Json).Alias;
        }
        if (hasAlias && !string.Equals(authoredAlias, existingAlias, StringComparison.Ordinal))
            throw new InvalidDataException("Project authoring cannot change the project's CLI alias.");

        // Insert only the missing alias; keep the original graph, comments and editor metadata.
        if (!hasAlias && existingAlias is not null)
            json = InsertAlias(json, existingAlias);
        CheckDocumentSize(DocumentEncoding.GetByteCount(json));
        var bytes = DocumentEncoding.GetBytes(json);
        publish(bytes, expectedRevision is not null);
        return DocumentRevision(bytes);
    }

    private static string InsertAlias(string json, string alias)
    {
        var bytes = DocumentEncoding.GetBytes(json);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("Invalid NodeDir project.");
        var offset = DocumentEncoding.GetCharCount(bytes.AsSpan(0, (int)reader.BytesConsumed));
        return json.Insert(offset, "\"alias\":" + JsonSerializer.Serialize(alias) + ",");
    }

    private static (bool HasAlias, string? Alias) InspectDocument(string json)
    {
        using var document = JsonDocument.Parse(json, ProjectDocumentJson);
        var root = document.RootElement;
        var (graph, _, alias) = ValidateDocumentModel(root.Deserialize<Document>(Json));
        new ProjectPaths(graph).ValidateSaved();
        var aliasCount = root.EnumerateObject().Count(property => property.Name.Equals("alias", StringComparison.OrdinalIgnoreCase));
        if (aliasCount > 1)
            throw new InvalidDataException("A project document cannot contain multiple alias properties.");
        return (aliasCount == 1, alias);
    }

    private static FileStream OpenDocument(string path) => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static (string Json, string Revision) ReadDocumentSnapshot(Stream file)
    {
        var bytes = ReadAuthoringBytes(file);
        return (DecodeAuthoringInput(bytes), DocumentRevision(bytes));
    }

    private static string ReadProjectText(string path)
    {
        // Local loading and alias lookup must also work for projects saved before the write limit.
        using var reader = new StreamReader(OpenDocument(path), ProjectReaderEncoding);
        return reader.ReadToEnd();
    }

    private static byte[] ReadAuthoringBytes(Stream file)
    {
        var length = file.Length;
        CheckDocumentSize(length, allowUtf8Preamble: true);
        var bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1)
            throw new IOException("The project changed while it was being read. Retry the read.");
        return bytes;
    }

    internal static string DecodeAuthoringInput(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        CheckDocumentSize(bytes.Length);
        return DocumentEncoding.GetString(bytes);
    }

    private static string DocumentRevision(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static void CheckDocumentSize(long length, bool allowUtf8Preamble = false)
    {
        if (length > MaxDocumentBytes + (allowUtf8Preamble ? Encoding.UTF8.Preamble.Length : 0))
            throw new InvalidDataException($"NodeDir project documents may not exceed {MaxDocumentBytes} bytes.");
    }

    private static (GraphData Graph, ProjectOptions Options, string? Alias) ParseDocument(string text) =>
        ValidateDocumentModel(JsonSerializer.Deserialize<Document>(text, Json));

    private static (GraphData Graph, ProjectOptions Options, string? Alias) ValidateDocumentModel(Document? file)
    {
        if (file is null)
            throw new InvalidDataException("Invalid NodeDir project.");
        if (file.Version != CurrentVersion)
            throw new InvalidDataException($"Unsupported NodeDir project version. Expected version {CurrentVersion}.");
        if (file.Options is null || file.Graph is null)
            throw new InvalidDataException("Invalid NodeDir project: options and graph are required.");
        if (file.SubnetExport is not bool subnetExport)
            throw new InvalidDataException("Invalid NodeDir project: a Boolean subnetExport marker is required.");

        var graph = file.Graph;
        graph.Validate();
        if (subnetExport)
            ValidateSubnetExport(graph);
        return (graph with { IsSubnetExport = subnetExport }, file.Options, file.Alias);
    }

    public static GraphData Save(string path, GraphData graph, ProjectOptions options, string? pathBase = null,
        bool preserveAlias = true, bool subnetExport = false) =>
        Save(path, graph, options, pathBase, preserveAlias, subnetExport, ProjectSaveMode.CreateOrOverwrite, out _);

    internal static GraphData Save(string path, GraphData graph, ProjectOptions options, string? pathBase,
        bool preserveAlias, bool subnetExport, ProjectSaveMode mode, out string fingerprint, string? comments = null)
    {
        graph.Validate();
        if (subnetExport)
            ValidateSubnetExport(graph);
        graph = graph with { IsSubnetExport = subnetExport };
        path = NormalizeProjectPath(path);
        var folder = Path.GetDirectoryName(path)!;
        var sourceFolder = pathBase ?? Environment.CurrentDirectory;
        var paths = new ProjectPaths(graph);
        var working = paths.Working(sourceFolder, folder);
        var data = PinConnectedPropertyTypes(paths.Store(working, folder));
        byte[] published = null!;
        WithNormalizedWriteLock(path, () =>
        {
            var document = new Document(CurrentVersion, options, data, preserveAlias ? ReadAlias(path) : null, subnetExport);
            published = comments is null ? JsonSerializer.SerializeToUtf8Bytes(document, Json)
                : DocumentEncoding.GetBytes(comments + JsonSerializer.Serialize(document, Json));
            CheckDocumentSize(published.Length);
            PublishAtomically(path, temporary => File.WriteAllBytes(temporary, published),
                requireExisting: mode == ProjectSaveMode.ReplaceExisting, overwrite: mode == ProjectSaveMode.CreateOrOverwrite);
        });
        fingerprint = DocumentRevision(published);
        return working;
    }

    private static void ValidateSubnetExport(GraphData graph) => ProjectParameterNames.ValidateInterface(
        graph.StandaloneSubnet ?? throw new InvalidDataException("A subnet export must contain a single standalone subnet."));

    internal static string? ReadAlias(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(ReadProjectText(path), ProjectDocumentJson);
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

    internal static void SetAlias(string path, string? alias, string? expectedAlias)
    {
        path = NormalizeProjectPath(path);
        WithNormalizedWriteLock(path, () => UpdateAlias(path, alias, expectedAlias));
    }

    private static void UpdateAlias(string path, string? alias, string? expectedAlias)
    {
        var text = ReadProjectText(path);
        var (graph, _, previousAlias) = ParseDocument(text);
        if (previousAlias != expectedAlias)
            throw new IOException("The project's alias changed. Retry the command.");
        new ProjectPaths(graph).ValidateSaved();
        if (previousAlias == alias) return;
        var document = JsonNode.Parse(text, documentOptions: ProjectDocumentJson)!.AsObject();
        foreach (var key in document.Select(property => property.Key)
                     .Where(key => key.Equals("alias", StringComparison.OrdinalIgnoreCase)).ToArray())
            document.Remove(key);
        if (alias is not null) document["alias"] = alias;
        var updated = document.ToJsonString(Json);
        CheckDocumentSize(DocumentEncoding.GetByteCount(updated));
        WriteAtomically(path, updated, requireExisting: true);
    }

    // State registries may take this lock before their directory exists.
    internal static void WithWriteLock(string path, Action action) =>
        WithPathWriteLock(NormalizeProjectPath(path), action);

    private static void WithPathWriteLock(string path, Action action) =>
        WithWriteLockKey(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path, path, action);

    private static void WithWriteLockKey(string key, string path, Action action, bool machineWide = false)
    {
        var prefix = machineWide ? @"Global\NodeDir.File." : "NodeDir.File.";
        using var mutex = new Mutex(false, prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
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

    internal static void WriteAtomically(string path, string contents, bool requireExisting, Encoding? encoding = null) =>
        PublishAtomically(path, temporary =>
        {
            if (encoding is null)
                File.WriteAllText(temporary, contents);
            else
                File.WriteAllText(temporary, contents, encoding);
        }, requireExisting, overwrite: true);

    private static void PublishAtomically(string path, Action<string> stage, bool requireExisting, bool overwrite)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            stage(temporary);
            if (requireExisting)
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path, overwrite);
        }
        finally { File.Delete(temporary); }
    }

    private sealed record Document(int Version, ProjectOptions Options, GraphData Graph, string? Alias = null, bool? SubnetExport = null);
}

internal enum ProjectSaveMode { CreateOrOverwrite, ReplaceExisting, CreateNew }
