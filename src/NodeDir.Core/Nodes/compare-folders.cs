namespace NodeDir.Core;

internal static class CompareFoldersNode
{
    internal const string Id = "compare-folders";
    private const string FolderA = "folder-a", FolderB = "folder-b";
    private const string OnlyB = "only-b", CommonA = "common-a", CommonB = "common-b";
    private static readonly NodeParameter MaxDepth = new("max-depth", "Max Depth (-1 = Unlimited)", PortType.Number, "-1", Optional: true);
    private static readonly NodeParameter UseDefaultFolder = new("use-default-folder", "Use Default Folder When Both Blank",
        PortType.Boolean, "false", Connectable: false, Optional: true);
    private static readonly NodeParameter SeparateDestination = new("separate-destination", "B Is a Separate Destination (May Not Exist Yet)",
        PortType.Boolean, "false", Connectable: false, Optional: true);
    private static readonly StringComparer RelativePathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public static NodeDefinition Definition { get; } = new(Id, "Compare Folders",
        "Recursively compare local folders by relative file path, not contents; skip links inside the trees",
        null, PortType.Files, [new(FolderA, "FOLDER A", PortType.String, "", IsFolder: true),
            new(FolderB, "FOLDER B", PortType.String, "", IsFolder: true), MaxDepth, UseDefaultFolder, SeparateDestination], Evaluate,
        PrimaryOutput: new("only-a", "Only A", PortType.Files),
        ExtraOutputs: [new(OnlyB, "Only B", PortType.Files), new(CommonA, "Common A", PortType.Files), new(CommonB, "Common B", PortType.Files)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (!TypedValue.TryNumber(context.Value(MaxDepth), out var depth) || depth < -1 || depth > int.MaxValue || depth != decimal.Truncate(depth))
            return new([], "Max Depth must be a nonnegative whole number (0 = root only), or -1 for unlimited.");
        var maxDepth = depth == -1 ? int.MaxValue : (int)depth;
        var a = FileEntryKeys.TrimFolderOperand(context.Value(FolderA));
        var b = FileEntryKeys.TrimFolderOperand(context.Value(FolderB));
        var pathBase = context.PathBase;
        var useDefaultFolder = context.Value(UseDefaultFolder) == "true";
        if (a.Length == 0 && b.Length == 0 && useDefaultFolder)
        {
            a = b = context.DefaultFolder;
            pathBase = Environment.CurrentDirectory;
        }
        if (a.Length == 0 || b.Length == 0)
            return new([], "Enter paths for Folder A and Folder B.");

        var preview = context.Preview is not null;
        var separate = context.Value(SeparateDestination) == "true";
        var (aRoot, aKey) = FileEntryKeys.GetLocalSourceFolder(a, pathBase, preview);
        var (bRoot, bKey) = separate
            ? FileEntryKeys.GetLocalDestination(b, pathBase, preview, "Compare Folders", requireOrdinaryFolders: true, allowMissingFolders: true)
            : a == b ? (aRoot, aKey) : FileEntryKeys.GetLocalSourceFolder(b, pathBase, preview);
        if (separate && (FileSelectionPaths.IsSameOrWithin(aKey, bKey) || FileSelectionPaths.IsSameOrWithin(bKey, aKey)))
            return new([], "The source and destination folders must be separate, not nested.");
        // The Go Recursive recipe opts into the default folder and supplies one
        // operand to both sides. At depth zero, match Go To's ordinal order.
        var aOrder = useDefaultFolder && a == b && maxDepth == 0 ? StringComparer.Ordinal : RelativePathComparer;
        var aPaths = RelativeFiles(aKey, maxDepth, aOrder, context);
        // Windows source keys have verified drive roots. Fold only the drive
        // letter; directory names can be case-sensitive. Keep both display paths.
        if (aKey == bKey || (OperatingSystem.IsWindows() &&
            char.ToUpperInvariant(aKey[0]) == char.ToUpperInvariant(bKey[0]) && aKey.AsSpan(1).SequenceEqual(bKey.AsSpan(1))))
            return new NodeResult([]).WithFileRoot(aRoot) with
            {
                Ports = new Dictionary<string, NodeResult>
                {
                    [OnlyB] = new NodeResult([]).WithFileRoot(bRoot),
                    [CommonA] = Select(aRoot, aPaths),
                    [CommonB] = Select(bRoot, aPaths)
                }
            };

        var bPaths = separate && ArchiveFiles.CheckFolder(bKey, context.Preview) != bKey
            ? ReadMissingDestination() : RelativeFiles(bKey, maxDepth, RelativePathComparer, context);
        var aSet = aPaths.ToHashSet(RelativePathComparer);
        var bSet = bPaths.ToHashSet(RelativePathComparer);

        string[] ReadMissingDestination()
        {
            // An absent directory can still have files planned by an earlier effect.
            _ = context.IsPreviewTreeEmpty?.Invoke(bKey, maxDepth);
            return [];
        }

        NodeResult Select(string root, string[] files, HashSet<string>? other = null, bool common = false)
        {
            var paths = files.Where(path =>
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                return other is null || other.Contains(path) == common;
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

    private static string[] RelativeFiles(string root, int maxDepth, StringComparer order, NodeContext context)
    {
        if (DebugFileJournal.IsInsideCache(root) || context.IsPreviewTreeEmpty?.Invoke(root, maxDepth) == true)
            return [];
        var files = new List<string>();
        var pending = new Stack<(DirectoryInfo Folder, string Relative, int Depth)>();
        pending.Push((new(root), "", 0));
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
                {
                    if (item.Depth < maxDepth && !DebugFileJournal.IsCacheDirectoryName(entry.Name))
                        pending.Push((folder, relative, item.Depth + 1));
                }
                else
                    files.Add(relative);
            }
        }
        return files.Order(order).ThenBy(path => path, StringComparer.Ordinal).ToArray();
    }
}