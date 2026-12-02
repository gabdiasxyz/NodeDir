namespace NodeDir.Core;

internal static class ForEachInNode
{
    public const string Id = "for-each-in", Items = "items", Item = "item", Previous = "previous", Files = "files";
    internal const string Type = "type";

    internal static NodeParameter Kind { get; } = new(Type, "TYPE", PortType.String, "Files", Connectable: false,
        Choices: Array.AsReadOnly(new[] { "Files", "File Groups" }), Optional: true);

    internal static PortType SelectionType(IReadOnlyDictionary<string, string> settings) =>
        settings.GetValueOrDefault(Type) == "File Groups" ? PortType.FileGroups : PortType.Files;

    public static NodeDefinition Definition { get; } = new(Id, "For Each In", "Provide the current item and the previous successful result",
        PortType.Files, PortType.Files, [Kind], RequiresScope,
        PrimaryInput: new(Items, "Items", PortType.Files, ResolveType: SelectionType),
        PrimaryOutput: new(Item, "Item", PortType.Files, ResolveType: SelectionType),
        ExtraOutputs: [new(Previous, "Previous", PortType.Files, ResolveType: SelectionType)]);

    internal static NodeResult RequiresScope(NodeContext _) => throw new InvalidOperationException("For Each requires a workflow scope.");
}
