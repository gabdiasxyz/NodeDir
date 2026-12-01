namespace NodeDir.Core;

internal static class MaxNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.Binary("max", "Max", "Return the larger of two numbers",
        PortType.Number, (left, right) => decimal.Max((decimal)left, (decimal)right));
}