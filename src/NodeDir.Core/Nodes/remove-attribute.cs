namespace NodeDir.Core;

internal static class RemoveAttributeNode
{
    public static NodeDefinition Definition { get; } = new("remove-attribute", "Remove Attribute", "Remove a value from the selected files",
        PortType.Files, PortType.Files, [FileAttributeValues.NameParameter], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Remove Attribute.");
        var name = FileAttributeValues.ReadName(context);
        var files = context.ReadFiles();
        var attributes = FileAttributeValues.Copy(input);
        attributes.Remove(name);
        var result = context.Selection(files, files);
        return result with { Attributes = attributes, RowAttributes = result.RowAttributes?.Without(name) };
    }
}
