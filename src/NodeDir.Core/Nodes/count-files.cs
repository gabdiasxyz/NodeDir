namespace NodeDir.Core;

internal static class CountFilesNode
{
    public static NodeDefinition Definition { get; } = new("count-files", "Count Files", "Count entries in a file selection",
        PortType.Files, PortType.Number, [], context => context.Input is null
            ? new([], "Connect a file selection to Count Files.")
            : new([], Scalar: TypedValue.Format(context.ReadFileRows().Length)));
}
