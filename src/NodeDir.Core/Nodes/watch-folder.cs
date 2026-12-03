namespace NodeDir.Core;

internal static class WatchFolderNode
{
    internal const string Id = "watch-folder";
    internal const string Folder = "value";
    public static NodeDefinition Definition { get; } = new(Id, "Watch Folder",
        "Run when a new file arrives; select all files directly in the folder", null, PortType.Files,
        [new(Folder, "FOLDER PATH", PortType.String, "", IsFolder: true, Connectable: false)], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.WatchSelection is { } selection)
            return selection;
        if (context.Preview is null)
            return NodeResult.Inactive;
        var (folder, key) = ResolveFolder(context.Value(Folder), context.PathBase, preview: true);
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
        if (folder.Length == 0)
            throw new IOException("Enter a folder path for Watch Folder.");
        var resolved = FileEntryKeys.GetLocalDestination(folder, pathBase, preview, "Watch Folder");
        if (!Directory.Exists(resolved.FolderKey))
            throw new DirectoryNotFoundException($"Watch Folder could not find: {resolved.Destination}");
        return resolved;
    }
}
