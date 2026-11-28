namespace NodeDir.Core;

internal static class OutputNode
{
    public static NodeDefinition Definition { get; } = new("output", "Output", "Output", "Expose a value to the containing graph",
        null, PortType.Files, [], _ => throw new InvalidOperationException("Output requires a subnet."));
}
