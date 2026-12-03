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
        var isVisible = context.IsVisibleAtEpoch ?? context.IsCurrentAtEpoch;
        var selections = input.Groups.Select(group =>
        {
            context.CheckPreviewMembers(group.Selection);
            var files = group.Selection.Files;
            var current = Enumerable.Range(0, files.Count).Where(row =>
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                return group.Selection.IsPlaceholderAt(row) || isVisible?.Invoke(files[row], group.Selection.FileEpochAt(row, group.Epoch)) != false;
            }).ToArray();
            stale |= current.Length != files.Count;
            var selection = group.Selection.SelectRows(current);
            return context.ObservesPreviewSelection ? selection with { SelectionEpoch = group.Epoch } : selection;
        });
        var result = FileSelectionCombiner.CombineRows(selections, context.CancellationToken, context.ObservesPreviewSelection);
        return result with
        {
            SelectionEpoch = context.CurrentEpoch,
            Warning = stale ? "Some selected files were changed by an earlier node." : null
        };
    }
}