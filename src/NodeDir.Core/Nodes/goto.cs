namespace NodeDir.Core;

internal static class GoToNode
{
    public static NodeDefinition Definition { get; } = new("goto", "GoTo", "Go To", "\uE8B7", "Read a folder",
        null, PortType.Files, [new("value", "FOLDER PATH", PortType.String, "", IsFolder: true)], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        var folder = FileEntryKeys.TrimFolderOperand(context.Value("value"));
        return new(context.ReadFolder(folder.Length == 0 ? context.DefaultFolder : Path.GetFullPath(folder, context.PathBase)));
    }

    public static IReadOnlyList<string> ListFolder(string folder)
        => Directory.EnumerateFiles(Path.GetFullPath(folder))
            .Order(StringComparer.Ordinal)
            .ToArray();
}
