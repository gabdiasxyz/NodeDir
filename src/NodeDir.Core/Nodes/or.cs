namespace NodeDir.Core;

internal static class OrNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.Binary("or", "Or", "Test whether either value is true",
        PortType.Boolean, (left, right) => (bool)left || (bool)right);
}
