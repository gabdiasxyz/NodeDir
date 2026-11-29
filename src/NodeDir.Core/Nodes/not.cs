namespace NodeDir.Core;

internal static class NotNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.Unary("not", "Not", "Negate a Boolean value",
        PortType.Boolean, value => !(bool)value);
}
