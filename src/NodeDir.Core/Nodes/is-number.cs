namespace NodeDir.Core;

internal static class IsNumberNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.TypeCheck("is-number", "Is Number", PortType.Number);
}
