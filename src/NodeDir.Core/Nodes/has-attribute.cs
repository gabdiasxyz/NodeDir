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
        var name = FileAttributeValues.ReadName(context);
        var rows = context.ReadFileRows();
        var result = context.SelectionRows(rows, rows);
        return FileAttributeValues.WithSeries(result, context, name,
            (row, _) => result.AttributeAt(name, row) is not null, Present);
    }
}
