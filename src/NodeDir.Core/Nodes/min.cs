namespace NodeDir.Core;

internal static class MinNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.Binary("min", "Min", "Return the smaller of two numbers",
        PortType.Number, (left, right) => decimal.Min((decimal)left, (decimal)right));
}