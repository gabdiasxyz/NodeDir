namespace NodeDir.Core;

internal static class IsStringNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.TypeCheck("is-string", "Is String", PortType.String);
}
