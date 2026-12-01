namespace NodeDir.Core;

internal static class IsBoolNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.TypeCheck("is-bool", "Is Bool", PortType.Boolean);
}
