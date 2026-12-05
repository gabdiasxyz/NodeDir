namespace NodeDir.Core;

/// <summary>Runs a workflow or plans its effects without writing files.</summary>
/// <remarks>
/// Without Branch, nodes retain the saved-order and Run Queue schedule. In a project with Branch,
/// each network starts at its terminal nodes. A terminal with no conditional dependency still runs;
/// to make it conditional, connect it to the relevant arm. Connected suppliers are evaluated only
/// as needed, once per network instance, including suppliers needed to resolve a Branch condition.
/// Subnets with only inactive inputs are skipped. For a connected subnet, a live consumer
/// requests just its export; the subnet's independent terminals run on its first value request.
/// A conditional set join starts a new queue segment; prioritize it with a Run Queue after the join.
/// </remarks>
public static class WorkflowRunner
{
    public const string DefaultWatchPlaceholders = "NEWFILE.png, NEW_FILE.exe, NEW_FILE.mp4, NEW_FILE.txt, NEW_FILE.pdf";

    public static string DefaultFolder => Path.GetPathRoot(Environment.SystemDirectory) ?? Path.GetFullPath("/");

    public static IReadOnlyDictionary<int, NodeResult> Run(GraphData graph, string defaultFolder, string pathBase,
        CancellationToken cancellationToken = default, Action<WorkflowNotice>? reportNotice = null,
        DebugFileJournal? journal = null, OpenWithAuthorization? openWith = null)
    {
        if (WatchWorkflow.ContainsWatcher(graph))
            throw new InvalidOperationException("Start Watch Folder with WatchWorkflow.RunAsync.");
        return new WorkflowEvaluation(defaultFolder, pathBase, execute: true, cancellationToken, reportNotice,
            journal: journal, openWith: openWith).Evaluate(graph);
    }

    public static IReadOnlyDictionary<int, NodeResult> Preview(GraphData graph, string defaultFolder, string pathBase,
        CancellationToken cancellationToken = default, string watchPlaceholders = DefaultWatchPlaceholders) =>
        new WorkflowEvaluation(defaultFolder, pathBase, execute: false, cancellationToken, watchPlaceholders: watchPlaceholders).Evaluate(graph);
}
