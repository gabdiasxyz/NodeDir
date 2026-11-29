namespace NodeDir.Core;

internal static class AndNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.Binary("and", "And", "Test whether both values are true",
        PortType.Boolean, (left, right) => (bool)left && (bool)right);
}
