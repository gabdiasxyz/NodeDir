namespace NodeDir.Core;

internal static class MultiplyNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.Binary("multiply", "Multiply", "Multiply two numbers",
        PortType.Number, (left, right) => (decimal)left * (decimal)right);
}
