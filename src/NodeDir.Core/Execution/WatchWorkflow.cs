namespace NodeDir.Core;

public static class WatchWorkflow
{
    public static string NormalizePlaceholders(string value) => string.Join(", ", ParsePlaceholders(value));

    internal static string[] ParsePlaceholders(string value)
    {
        var names = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Any(name => !FileSafety.IsValidFilename(name)))
            throw new ArgumentException("Watch Folder placeholders must be simple file names without directories.");
        return names;
    }

    public static bool ContainsWatcher(GraphData graph) => graph.Nodes?.Any(node => node?.Kind == WatchFolderNode.Id ||
        node?.Network is { } child && ContainsWatcher(child)) == true;

    public static async Task RunAsync(GraphData graph, string defaultFolder, string pathBase, Action started,
        Action<IReadOnlyDictionary<int, NodeResult>, IReadOnlyList<WorkflowNotice>> onRun, CancellationToken token,
        Action? onFolderChanged = null)
    {
        graph.Validate();
        if (graph.Nodes.Any(node => node.Network is { } child && ContainsWatcher(child)))
            throw new InvalidDataException("Place Watch Folder on the root graph, not inside a subnet.");
        if (graph.HasLoops)
            throw new InvalidDataException("Watch Folder cannot run projects containing loop blocks yet.");
        var indices = Enumerable.Range(0, graph.Nodes.Length).Where(index => graph.Nodes[index].Kind == WatchFolderNode.Id).ToArray();
        if (indices.Length == 0)
            throw new InvalidDataException("This project does not contain Watch Folder.");
        WorkflowEvaluation.ValidateWatchStructure(graph, indices, token);
        var folders = indices.Select(index =>
        {
            var (folder, key) = WatchFolderNode.ResolveFolder(graph.Nodes[index].Parameters[WatchFolderNode.Folder], pathBase, preview: false);
            return new FolderArrivalSource.Folder(index, folder, key);
        }).ToArray();
        if (folders.Select(folder => folder.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != folders.Length)
            throw new InvalidDataException("Use only one Watch Folder per physical folder.");
        var watched = folders.Select(folder => folder.Key).ToArray();
        using var arrivals = new FolderArrivalSource(folders, onFolderChanged);
        using var cancelArrivals = token.Register(arrivals.Dispose);
        token.ThrowIfCancellationRequested();
        started();
        while (true)
        {
            var (folder, paths) = await arrivals.NextAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // Retain the user-facing spelling and per-file root of the settled selection.
            var files = paths.Select(path => Path.Combine(folder.Display, Path.GetFileName(path))).ToArray();
            var selection = new NodeResult(files).WithFileRoot(folder.Display);
            var notices = new List<WorkflowNotice>();
            var result = new WorkflowEvaluation(defaultFolder, pathBase, true, token, notices.Add,
                new WatchRun(folder.Node, selection, watched)).Evaluate(graph);
            onRun(result, notices);
        }
    }
}

internal sealed record WatchRun(int Node, NodeResult Selection, string[] WatchedFolders)
{
    public void CheckDestination(string directoryKey)
    {
        for (var current = Path.TrimEndingDirectorySeparator(directoryKey); current is not null; current = Path.GetDirectoryName(current))
            if (WatchedFolders.Contains(current, StringComparer.OrdinalIgnoreCase))
                throw new IOException("Watch Folder cannot write into a watched folder or its subfolders. Use a destination outside the watched tree.");
    }
}
