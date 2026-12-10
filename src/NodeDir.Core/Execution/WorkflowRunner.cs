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
    public const string DefaultWatchPlaceholders = "IMAGE.png, PROGRAM.exe, VIDEO.mp4, AUDIO.mp3, TEXT.txt, CODE.cpp, DOCS.pdf, ARCHIVE.zip";

    public static string DefaultFolder => Path.GetPathRoot(Environment.SystemDirectory) ?? Path.GetFullPath("/");

    public static IReadOnlyDictionary<int, NodeResult> Run(GraphData graph, string defaultFolder, string pathBase,
        CancellationToken cancellationToken = default, Action<WorkflowNotice>? reportNotice = null,
        DebugFileJournal? journal = null, OpenWithAuthorization? openWith = null, RunToolAuthorization? runTool = null)
    {
        if (WatchWorkflow.ContainsWatcher(graph))
            throw new InvalidOperationException("Start Watch Folder with WatchWorkflow.RunAsync.");
        if (journal is not null)
        {
            graph.Validate();
            journal.ValidateTextWriter(graph);
        }
        ValidateRunTools(graph, journal, runTool, "Run");
        return new WorkflowEvaluation(defaultFolder, pathBase, execute: true, cancellationToken, reportNotice,
            journal: journal, openWith: openWith, runTool: runTool).Evaluate(graph);
    }

    internal static void ValidateRunTools(GraphData graph, DebugFileJournal? journal, RunToolAuthorization? runTool, string operation)
    {
        if (RunToolAuthorization.ContainsRunTool(graph))
        {
            if (journal is not null)
                throw journal.Refuse("Run Tool cannot run in Debug Mode because its effects are not reversible.");
            if (runTool is null)
                throw new InvalidOperationException($"Run Tool requires explicit approval before {operation}.");
            graph.Validate();
            foreach (var executable in RunToolAuthorization.ConfiguredExecutables(graph))
                runTool.RequireApproval(executable);
            var scripts = RunToolAuthorization.ConfiguredPowerShellCommands(graph);
            foreach (var script in scripts)
                runTool.RequireShellApproval(script);
            if (scripts.Count > 0)
                _ = RunToolPowerShell.ResolveShell();
        }
    }

    public static IReadOnlyDictionary<int, NodeResult> Preview(GraphData graph, string defaultFolder, string pathBase,
        CancellationToken cancellationToken = default, string watchPlaceholders = DefaultWatchPlaceholders) =>
        new WorkflowEvaluation(defaultFolder, pathBase, execute: false, cancellationToken, watchPlaceholders: watchPlaceholders).Evaluate(graph);
}
