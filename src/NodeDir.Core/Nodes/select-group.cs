namespace NodeDir.Core;

internal static class SelectGroupNode
{
    public static NodeDefinition Definition { get; } = new("select-group", "Select Group", "Return the files in a named group",
        PortType.FileGroups, PortType.Files, [GroupNode.NameParameter], Evaluate, FileInputLabel: "File Groups");

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect File Groups to Select Group.");
        var name = context.Value(GroupNode.NameParameter.Id).Trim();
        var group = input.Groups.FirstOrDefault(group => FileGroup.NameComparer.Equals(group.Name, name));
        if (group is null)
            return new([], $"Unknown group: {name}.");

        var selection = context.FilterGroupMembers(group, out var stale);
        return selection with
        {
            SelectionEpoch = group.Epoch,
            Warning = stale ? "Some selected files were already renamed by an earlier node." : selection.Warning
        };
    }
}