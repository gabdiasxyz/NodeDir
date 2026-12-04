namespace NodeDir.Core;

internal static class ReadAttributeNode
{
    public static NodeDefinition Definition { get; } = new("read-attribute", "Read Attribute", "Read a named attribute from the incoming files",
        PortType.Files, PortType.Files, [FileAttributeValues.NameParameter, FileAttributeValues.TypeParameter], Evaluate,
        ExtraOutputs: [FileAttributeValues.Output(p => NodeTypes.Selected(p, FileAttributeValues.TypeId))]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is null)
            return new([], "Connect a file list to Read Attribute.");
        // Read system-provided attributes such as Validation Error by their literal names.
        var name = context.Value(FileAttributeValues.NameParameter).Trim();
        if (name.Length == 0)
            return new([], "Enter an attribute name.");
        var type = context.SelectedType(FileAttributeValues.TypeId);
        var rows = context.ReadFileRows();
        var result = context.SelectionRows(rows, rows);
        return FileAttributeValues.WithSeries(result, context, name, (row, file) =>
            FileAttributeValues.ReadTyped(result.AttributeAt(name, row), type, name, file));
    }
}
