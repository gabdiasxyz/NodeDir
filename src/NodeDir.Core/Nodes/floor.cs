namespace NodeDir.Core;

internal static class FloorNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.Unary("floor", "Floor", "Round down to a whole number",
        PortType.Number, value => decimal.Floor((decimal)value));
}
