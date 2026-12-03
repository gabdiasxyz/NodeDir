namespace NodeDir.Core;

internal static class PlaceholderVisibilityNode
{
    public static NodeDefinition Definition { get; } = new("placeholder-visibility", "Placeholder Visibility",
        "Show or hide Watch Folder placeholders in Preview without filtering them", PortType.Files, PortType.Files,
        [new("value", "Visible", PortType.Boolean, "true")], Evaluate) { PreviewOnlyParameters = true, ForwardsInput = true };

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is null)
            return new([], "Connect a file list to Placeholder Visibility.");
        var rows = context.ReadFileRows();
        var result = context.SelectionRows(rows, rows);
        if (context.Preview is null || result.Placeholders is null)
            return result;
        var visible = context.Value("value") == "true";
        return result with { Placeholders = result.Placeholders.Select(file => file is null ? null : file with { Visible = visible }).ToArray() };
    }
}
