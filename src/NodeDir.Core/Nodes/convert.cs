namespace NodeDir.Core;

internal static class ConvertNode
{
    private const string InputType = "input-type", OutputType = "output-type";

    public static NodeDefinition Definition { get; } = new("convert", "Convert", "Convert between String, Number and Boolean",
        null, PortType.String, [NodeTypes.Selector(InputType, "INPUT TYPE"), NodeTypes.Selector(OutputType, "OUTPUT TYPE"),
            ValueOperation.Operand("value", "VALUE", PortType.String) with { TypeSelector = InputType }], Evaluate,
        PrimaryOutput: new("value", "Value", PortType.String, ResolveType: p => NodeTypes.Selected(p, OutputType)));

    private static NodeResult Evaluate(NodeContext context)
    {
        var type = context.SelectedType(OutputType);
        return ValueOperation.Apply(context, ["value"], values => (values[0], type) switch
        {
            (var value, PortType.String) => TypedValue.Format(value),
            (decimal number, PortType.Number) => number,
            (bool flag, PortType.Boolean) => flag,
            (bool flag, PortType.Number) => flag ? 1m : 0m,
            (0m, PortType.Boolean) => false,
            (1m, PortType.Boolean) => true,
            (decimal, PortType.Boolean) => throw new FormatException("Only 0 and 1 can be converted from Number to Boolean."),
            (string text, _) => TypedValue.Parse(text, type),
            _ => throw new InvalidOperationException("Unsupported conversion.")
        });
    }
}
