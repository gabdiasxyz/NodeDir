namespace NodeDir.Core;

internal static class RenameGroupNode
{
    private const string NewName = "new-name";

    public static NodeDefinition Definition { get; } = new("rename-group", "Rename Group", "Change a group name without changing its files",
        PortType.FileGroups, PortType.FileGroups, [GroupNode.NameParameter, new(NewName, "NEW NAME", PortType.String, "")],
        Evaluate, FileInputLabel: "File Groups");

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect File Groups to Rename Group.");
        var name = context.Value(GroupNode.NameParameter.Id).Trim();
        var replacement = context.Value(NewName).Trim();
        if (name.Length == 0)
            return new([], "Enter a group name.");
        if (replacement.Length == 0)
            return new([], "Enter a new group name.");
        if (!input.Groups.Any(group => FileGroup.NameComparer.Equals(group.Name, name)))
            return new([], $"Unknown group: {name}.");
        if (!FileGroup.NameComparer.Equals(name, replacement) && input.Groups.Any(group => FileGroup.NameComparer.Equals(group.Name, replacement)))
            return new([], $"Group '{replacement}' already exists. Use Append in Group Set Operations to combine groups.");

        return new([]) { Groups = input.Groups.Select(group => FileGroup.NameComparer.Equals(group.Name, name)
            ? group with { Name = replacement } : group).ToArray() };
    }
}