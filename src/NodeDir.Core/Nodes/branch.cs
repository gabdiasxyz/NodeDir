namespace NodeDir.Core;

internal static class BranchNode
{
    public const string Id = "branch", Condition = "condition", True = "true", False = "false";
    private const string Type = "type";

    public static NodeDefinition Definition { get; } = new(Id, "Branch", "Send a file selection or file groups to only the chosen arm",
        PortType.Files, PortType.Files,
        [new(Type, "TYPE", PortType.String, "Files", Connectable: false,
            Choices: Array.AsReadOnly(new[] { "Files", "File Groups" }), Optional: true),
         new(Condition, "CONDITION", PortType.Boolean, "false")], Evaluate,
        PrimaryInput: new(NodeDefinition.FilesPort, "Selection", PortType.Files, ResolveType: ResolveType),
        PrimaryOutput: new(True, "True", PortType.Files, ResolveType: ResolveType),
        ExtraOutputs: [new(False, "False", PortType.Files, ResolveType: ResolveType)]);

    private static PortType ResolveType(IReadOnlyDictionary<string, string> parameters) =>
        parameters.GetValueOrDefault(Type) == "File Groups" ? PortType.FileGroups : PortType.Files;

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a selection to Branch.");
        var selection = input.AsSelection() with { SelectionEpoch = context.FileSelectionEpoch };
        var chosen = (bool)TypedValue.Parse(context.Value(Condition), PortType.Boolean);
        return (chosen ? selection : NodeResult.Inactive) with
        {
            Ports = new Dictionary<string, NodeResult> { [False] = chosen ? NodeResult.Inactive : selection }
        };
    }
}
