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

    internal static bool ContainsNestedWatcher(GraphData graph) =>
        graph.Nodes.Any(node => node.Network is { } child && ContainsWatcher(child));

    public static async Task RunAsync(GraphData graph, string defaultFolder, string pathBase, Action started,
        Action<IReadOnlyDictionary<int, NodeResult>, IReadOnlyList<WorkflowNotice>> onRun, CancellationToken token,
        Action? onFolderChanged = null, DebugFileJournal? journal = null, OpenWithAuthorization? openWith = null,
        RunToolAuthorization? runTool = null, int pollSeconds = -1)
    {
        graph.Validate();
        journal?.ValidateTextWriter(graph);
        WorkflowRunner.ValidateRunTools(graph, journal, runTool, "starting Watch Folder");
        if (journal is not null && OpenWithAuthorization.ContainsOpenWith(graph))
            throw journal.Refuse("Open With cannot run in Debug Mode because its effects are not reversible.");
        foreach (var application in OpenWithAuthorization.ConfiguredApplications(graph))
            if (openWith?.CanConsider(application) != true)
                throw new InvalidOperationException($"Open With requires explicit approval for '{application}'.");
        if (openWith is null && OpenWithAuthorization.ContainsOpenWith(graph))
            throw new InvalidOperationException("Open With requires explicit approval before starting Watch Folder.");
        if (ContainsNestedWatcher(graph))
            throw new InvalidDataException("Place Watch Folder on the root graph, not inside a subnet.");
        var indices = Enumerable.Range(0, graph.Nodes.Length).Where(index => graph.Nodes[index].Kind == WatchFolderNode.Id).ToArray();
        if (indices.Length == 0)
            throw new InvalidDataException("This project does not contain Watch Folder.");
        WorkflowEvaluation.ValidateWatchStructure(graph, indices, token);
        var folders = WorkflowEvaluation.ArmWatchFolders(graph, defaultFolder, pathBase, indices, token);
        if (folders.Select(folder => folder.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != folders.Length)
            throw new InvalidDataException("Use only one Watch Folder per physical folder.");
        var watched = folders.Select(folder => folder.Key).ToArray();
        using var arrivals = new FolderArrivalSource(folders, onFolderChanged, pollSeconds);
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
                new WatchRun(folder.Node, selection, watched) { PublishStagedFile = arrivals.PublishStagedFile },
                journal: journal, openWith: openWith, runTool: runTool).Evaluate(graph);
            onRun(result, notices);
            if (journal?.Failure is not null) return;
        }
    }
}

internal sealed record WatchRun(int Node, NodeResult Selection, string[] WatchedFolders)
{
    internal Func<string, string, bool>? PublishStagedFile { get; init; }

    public void CheckDestination(string directoryKey)
    {
        // Arrivals are nonrecursive. A child is protected only if it is also monitored directly.
        if (WatchedFolders.Contains(Path.TrimEndingDirectorySeparator(directoryKey), StringComparer.OrdinalIgnoreCase))
            throw new IOException("Watch Folder cannot write into a watched folder. Use a destination that is not monitored.");
    }
}
