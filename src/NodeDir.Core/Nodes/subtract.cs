namespace NodeDir.Core;

internal static class SubtractNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.Binary("subtract", "Subtract", "Subtract the right number from the left",
        PortType.Number, (left, right) => (decimal)left - (decimal)right);
}
