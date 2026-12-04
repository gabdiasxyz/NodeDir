namespace NodeDir.Core;

internal static class GoToNode
{
    public static NodeDefinition Definition { get; } = new("goto", "Go To", "Read a folder",
        null, PortType.Files, [new("value", "FOLDER PATH", PortType.String, "", IsFolder: true)], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        var folder = FileEntryKeys.TrimFolderOperand(context.Value("value"));
        var root = folder.Length == 0 ? Path.GetFullPath(context.DefaultFolder) : Path.GetFullPath(folder, context.PathBase);
        return new NodeResult(context.ReadFolder(root)).WithFileRoot(root);
    }

    public static IReadOnlyList<string> ListFolder(string folder)
    {
        folder = Path.GetFullPath(folder);
        return DebugFileJournal.IsInsideCache(folder) ? [] : Directory.EnumerateFiles(folder)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }
}
