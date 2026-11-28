namespace NodeDir.Core;

public static class WorkflowRunner
{
    public static string DefaultFolder => Path.GetPathRoot(Environment.SystemDirectory) ?? Path.GetFullPath("/");

    public static IReadOnlyDictionary<int, NodeResult> Run(GraphData graph, string defaultFolder, string pathBase,
        CancellationToken cancellationToken = default) => Evaluate(graph, defaultFolder, pathBase, execute: true, cancellationToken);

    public static IReadOnlyDictionary<int, NodeResult> Preview(GraphData graph, string defaultFolder, string pathBase,
        CancellationToken cancellationToken = default) => Evaluate(graph, defaultFolder, pathBase, execute: false, cancellationToken);

    private static IReadOnlyDictionary<int, NodeResult> Evaluate(GraphData graph, string defaultFolder,
        string pathBase, bool execute, CancellationToken cancellationToken) =>
        new WorkflowEvaluation(defaultFolder, pathBase, execute, cancellationToken).Evaluate(graph);
}
