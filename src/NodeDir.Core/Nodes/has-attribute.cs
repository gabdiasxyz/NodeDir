namespace NodeDir.Core;

internal static class HasAttributeNode
{
    private const string Present = "present";

    public static NodeDefinition Definition { get; } = new("has-attribute", "Has Attribute",
        "Check whether each selected file has a named attribute", PortType.Files, PortType.Files,
        [FileAttributeValues.NameParameter], Evaluate, ExtraOutputs: [new(Present, "Present", PortType.Boolean)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is null)
            return new([], "Connect a file list to Has Attribute.");
        var name = context.HasAttributeReferences(FileAttributeValues.NameId) ? "Attribute" : FileAttributeValues.ReadName(context);
        var rows = context.ReadFileRows();
        var result = context.SelectionRows(rows, rows);
        var numbers = context.HasSequence(FileAttributeValues.NameId) ? context.SequenceNumbers(result) : null;
        return FileAttributeValues.WithSeries(result, context, name,
            (row, _) => result.AttributeAt(numbers is null ? name : FileAttributeValues.ReadName(context, number: numbers[row], row: new(result, row)), row) is not null, Present);
    }
}
