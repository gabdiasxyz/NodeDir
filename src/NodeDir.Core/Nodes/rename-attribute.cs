namespace NodeDir.Core;

internal static class RenameAttributeNode
{
    public static NodeDefinition Definition { get; } = new("rename-attribute", "Rename Attribute",
        "Rename a value or per-file attribute series without changing the selected files",
        null, PortType.String, [FileAttributeValues.NameParameter with { Label = "NEW NAME" }], Evaluate,
        PrimaryInput: new("input", "Value", PortType.String, AcceptsAnyValueType: true),
        PrimaryOutput: new(FileAttributeValues.OutputId, "Attribute", PortType.String)) { ForwardsInput = true };

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input || (input.Scalar is null && input.Series is null))
            return new([], "Connect a String, Number, or Boolean value to Rename Attribute.");
        var name = FileAttributeValues.ReadName(context);
        return input.AsSelection() with
        {
            ScalarName = input.Series is null ? name : null,
            Series = input.Series is { } series ? series with { Name = name } : null,
            SelectionEpoch = context.FileSelectionEpoch
        };
    }
}
