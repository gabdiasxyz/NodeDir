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

        return Project(context, input.Groups);
    }

    internal static NodeResult Project(NodeContext context, IReadOnlyList<FileGroup> groups)
    {
        var stale = false;
        var selections = groups.Select(group =>
        {
            var selection = context.FilterGroupMembers(group, out var hasStaleMembers);
            stale |= hasStaleMembers || selection.HasDroppedStaleGroupMembers;
            return context.ObservesPreviewSelection ? selection with { SelectionEpoch = group.Epoch } : selection;
        });
        var result = FileSelectionCombiner.CombineRows(selections, context.CancellationToken, context.ObservesPreviewSelection);
        return result with
        {
            SelectionEpoch = context.CurrentEpoch,
            HasDroppedStaleGroupMembers = stale,
            Warning = stale ? "Some selected files were changed by an earlier node." : null
        };
    }
}