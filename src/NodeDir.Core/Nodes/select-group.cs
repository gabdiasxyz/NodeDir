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

        var current = group.Selection.Files.Where(path =>
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            return context.IsCurrentAtEpoch?.Invoke(path, group.Epoch) != false;
        }).ToArray();
        return group.Selection with
        {
            Files = current,
            SelectionEpoch = group.Epoch,
            Warning = current.Length == group.Selection.Files.Count ? group.Selection.Warning
                : "Some selected files were already renamed by an earlier node."
        };
    }
}