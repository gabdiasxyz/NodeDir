namespace NodeDir.Core;

internal static class ConcatNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.Binary("concat", "Concat", "Join two strings",
        PortType.String, (left, right) => (string)left + (string)right);
}
