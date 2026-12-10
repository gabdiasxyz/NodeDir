namespace NodeDir.Core;

internal static class InputNode
{
    internal const string SetDefault = "set-default", DefaultValue = "default-value";

    public static NodeDefinition Definition { get; } = new("input", "Input", "Receive a project parameter or a value from the containing graph",
        null, PortType.Files, [], _ => throw new InvalidOperationException("Input requires a workflow context."));

    internal static NodeParameter[] Defaults(PortType type) =>
    [
        new(SetDefault, "Set Default", PortType.Boolean, "false", Optional: true),
        new(DefaultValue, "Default Value", type, "", Optional: true)
    ];
}
