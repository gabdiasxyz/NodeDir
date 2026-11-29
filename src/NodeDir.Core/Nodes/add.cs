namespace NodeDir.Core;

internal static class AddNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.Binary("add", "Add", "Add two numbers",
        PortType.Number, (left, right) => (decimal)left + (decimal)right);
}
