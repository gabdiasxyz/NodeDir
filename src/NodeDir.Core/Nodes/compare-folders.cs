namespace NodeDir.Core;

internal static class CompareFoldersNode
{
    internal const string Id = "compare-folders";
    private const string FolderA = "folder-a", FolderB = "folder-b";
    private const string OnlyB = "only-b", CommonA = "common-a", CommonB = "common-b";
    private static readonly StringComparer RelativePathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public static NodeDefinition Definition { get; } = new(Id, "Compare Folders",
        "Recursively compare local folders by relative file path, not contents; skip links inside the trees",
        null, PortType.Files, [new(FolderA, "FOLDER A", PortType.String, "", IsFolder: true),
            new(FolderB, "FOLDER B", PortType.String, "", IsFolder: true)], Evaluate,
        PrimaryOutput: new("only-a", "Only A", PortType.Files),
        ExtraOutputs: [new(OnlyB, "Only B", PortType.Files), new(CommonA, "Common A", PortType.Files), new(CommonB, "Common B", PortType.Files)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        var a = FileEntryKeys.TrimFolderOperand(context.Value(FolderA));
        var b = FileEntryKeys.TrimFolderOperand(context.Value(FolderB));
        if (a.Length == 0 || b.Length == 0)
            return new([], "Enter paths for Folder A and Folder B.");

        var (aRoot, aKey) = FileEntryKeys.GetLocalSourceFolder(a, context.PathBase, context.Preview is not null);
        var (bRoot, bKey) = FileEntryKeys.GetLocalSourceFolder(b, context.PathBase, context.Preview is not null);
        var aPaths = RelativeFiles(aKey, context);
        var bPaths = RelativeFiles(bKey, context);
        var aSet = aPaths.ToHashSet(RelativePathComparer);
        var bSet = bPaths.ToHashSet(RelativePathComparer);

        NodeResult Select(string root, string[] files, HashSet<string> other, bool common)
        {
            var paths = files.Where(path =>
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                return other.Contains(path) == common;
            }).Select(path => Path.Combine(root, path)).ToArray();
            return new NodeResult(paths).WithFileRoot(root);
        }

        return Select(aRoot, aPaths, bSet, common: false) with
        {
            Ports = new Dictionary<string, NodeResult>
            {
                [OnlyB] = Select(bRoot, bPaths, aSet, common: false),
                [CommonA] = Select(aRoot, aPaths, bSet, common: true),
                [CommonB] = Select(bRoot, bPaths, aSet, common: true)
            }
        };
    }

    private static string[] RelativeFiles(string root, NodeContext context)
    {
        if (context.IsPreviewTreeEmpty?.Invoke(root) == true)
            return [];
        var files = new List<string>();
        var pending = new Stack<(DirectoryInfo Folder, string Relative)>();
        pending.Push((new(root), ""));
        while (pending.TryPop(out var item))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in item.Folder.EnumerateFileSystemInfos())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var attributes = entry.Attributes;
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                var relative = Path.Combine(item.Relative, entry.Name);
                if (entry is DirectoryInfo folder)
                    pending.Push((folder, relative));
                else
                    files.Add(relative);
            }
        }
        return files.Order(RelativePathComparer).ThenBy(path => path, StringComparer.Ordinal).ToArray();
    }
}