namespace NodeDir.Core;

internal static class SelectGroupNode
{
    public static NodeDefinition Definition { get; } = new("select-group", "Select Group", "Return the files in all groups with the selected name",
        PortType.FileGroups, PortType.Files, [GroupNode.NameParameter], Evaluate, FileInputLabel: "File Groups");

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect File Groups to Select Group.");
        var name = context.Value(GroupNode.NameParameter.Id).Trim();
        var matches = input.Groups.Where(group => FileGroup.NameComparer.Equals(group.Name, name)).ToArray();
        if (matches.Length == 0)
            return new([], $"Unknown group: {name}.");

        if (matches.Length == 1)
        {
            var group = matches[0];
            var selection = context.FilterGroupMembers(group, out var stale);
            return selection with
            {
                SelectionEpoch = group.Epoch,
                HasDroppedStaleGroupMembers = stale || selection.HasDroppedStaleGroupMembers,
                Warning = stale ? "Some selected files were already renamed by an earlier node." : selection.Warning
            };
        }
        return FlattenGroupsNode.Project(context, matches);
    }
}
