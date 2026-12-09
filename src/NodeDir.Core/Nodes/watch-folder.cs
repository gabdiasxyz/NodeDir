namespace NodeDir.Core;

internal static class WatchFolderNode
{
    internal const string Id = "watch-folder";
    internal const string Folder = "value";
    internal const string NewFilesOnly = "new-files-only";
    internal const string ProcessExistingFiles = "process-existing-files";
    internal const string WatchFileChanges = "watch-file-changes";
    public static NodeDefinition Definition { get; } = new(Id, "Watch Folder",
        "Run when a new file arrives or, with Watch File Changes on, an existing file is written. New Files Only limits each batch to triggered files; enable Process Existing Files on Start to include one initial folder scan in that mode.",
        null, PortType.Files, [new(Folder, "FOLDER PATH", PortType.String, "", IsFolder: true),
            new(NewFilesOnly, "New Files Only", PortType.Boolean, "false", Optional: true),
            new(ProcessExistingFiles, "Process Existing Files on Start", PortType.Boolean, "false", Optional: true),
            new(WatchFileChanges, "Watch File Changes", PortType.Boolean, "false", Optional: true)], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.WatchSelection is { } selection)
            return selection;
        if (context.WatchPreviewFolder is not { } location)
            return NodeResult.Inactive;
        var (folder, key) = location;
        var files = context.ReadFolder(key).Select(file => Path.Combine(folder, Path.GetFileName(file))).ToArray();
        var names = WatchWorkflow.ParsePlaceholders(context.WatchPlaceholders);
        var paths = names.Select(name => Path.Combine(folder, name)).Concat(files).ToArray();
        return new NodeResult(paths).WithFileRoot(folder) with
        {
            Placeholders = names.Length == 0 ? null : Enumerable.Range(0, paths.Length)
                .Select(row => row < names.Length ? new PlaceholderFile() : null).ToArray()
        };
    }

    internal static (string Folder, string Key) ResolveFolder(string value, string pathBase, bool preview)
    {
        var folder = FileEntryKeys.TrimFolderOperand(value);
        if (string.IsNullOrWhiteSpace(folder))
            throw new IOException("Enter a folder path for Watch Folder.");
        var resolved = FileEntryKeys.GetLocalDestination(folder, pathBase, preview, "Watch Folder");
        if (!Directory.Exists(resolved.FolderKey))
            throw new DirectoryNotFoundException($"Watch Folder could not find: {resolved.Destination}");
        return resolved;
    }
}
