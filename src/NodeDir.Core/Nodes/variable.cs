namespace NodeDir.Core;

internal static class VariableNode
{
    public static NodeDefinition Definition { get; } = new("variable", "Variable", "Provide a typed parameter",
        null, null, [new("value", "VALUE", PortType.String, "", Connectable: false)], Evaluate);

    private static NodeResult Evaluate(NodeContext context) =>
        new([], Scalar: TypedValue.Format(TypedValue.Parse(context.Value("value"), context.VariableType)));
}
