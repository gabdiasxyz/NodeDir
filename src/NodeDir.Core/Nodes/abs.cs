namespace NodeDir.Core;

internal static class AbsNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.Unary("abs", "Abs", "Return the absolute value of a number",
        PortType.Number, value => decimal.Abs((decimal)value));
}