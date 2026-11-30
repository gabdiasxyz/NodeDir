namespace NodeDir.Core;

internal static class GroupNode
{
    internal static NodeParameter NameParameter { get; } = new("value", "GROUP NAME", PortType.String, "Group");

    public static NodeDefinition Definition { get; } = new("group", "Group", "Bundle a file selection under a name",
        PortType.Files, PortType.FileGroups, [NameParameter], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Group.");
        var name = context.Value(NameParameter.Id).Trim();
        if (name.Length == 0)
            return new([], "Enter a group name.");
        return new([]) { Groups = [Snapshot(context, name, input.Files)] };
    }

    internal static FileGroup Snapshot(NodeContext context, string name, IReadOnlyList<string> files) =>
        new(name, context.Selection(context.Input!.Files, files)) { Epoch = context.FileSelectionEpoch };
}