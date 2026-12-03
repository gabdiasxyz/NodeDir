namespace NodeDir.Core;

internal static class FlattenGroupsNode
{
    public const string Id = "flatten-groups";

    public static NodeDefinition Definition { get; } = new(Id, "Flatten Groups", "Return all group members as one file selection in group order",
        PortType.FileGroups, PortType.Files, [], Evaluate, FileInputLabel: "File Groups");

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect File Groups to Flatten Groups.");

        var stale = false;
        var selections = input.Groups.Select(group =>
        {
            var files = group.Selection.Files;
            var current = Enumerable.Range(0, files.Count).Where(row =>
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                return group.Selection.IsPlaceholderAt(row) || context.IsCurrentAtEpoch?.Invoke(files[row], group.Epoch) != false;
            }).ToArray();
            stale |= current.Length != files.Count;
            return group.Selection.SelectRows(current);
        });
        var result = FileSelectionCombiner.CombineRows(selections, context.CancellationToken);
        return result with
        {
            SelectionEpoch = context.CurrentEpoch,
            Warning = stale ? "Some selected files were changed by an earlier node." : null
        };
    }
}