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
        var name = FileAttributeValues.ReadName(context);
        var values = context.Input.Attributes?.GetValueOrDefault(name);
        var type = context.SelectedType(FileAttributeValues.TypeId);
        var files = context.ReadFiles();
        return FileAttributeValues.WithSeries(context.Selection(files, files), context, name, (_, file) =>
            FileAttributeValues.ReadTyped(values?.GetValueOrDefault(file), type, name, file));
    }
}
