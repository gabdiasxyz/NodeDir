namespace NodeDir.Core;

internal static class InputNode
{
    public static NodeDefinition Definition { get; } = new("input", "Input", "Input", "Receive a value from the containing graph",
        null, PortType.Files, [], _ => throw new InvalidOperationException("Input requires a subnet."));
}
