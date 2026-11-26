using System.Globalization;

namespace NodeDir.Core;

internal static class VariableNode
{
    public static NodeDefinition Definition { get; } = new("variable", "Variable", "Variable", "\uE8D2", "Provide a typed parameter",
        null, null, [new("value", "VALUE", PortType.String, "", Connectable: false)], Evaluate);

    private static NodeResult Evaluate(NodeContext context) => context.VariableType switch
    {
        PortType.String => new([], Scalar: context.Value("value")),
        PortType.Integer when int.TryParse(context.Value("value"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) =>
            new([], Scalar: number.ToString(CultureInfo.InvariantCulture)),
        PortType.Boolean when bool.TryParse(context.Value("value"), out var value) => new([], Scalar: value ? "true" : "false"),
        _ => new([], $"Enter a valid {context.VariableType.ToString().ToLowerInvariant()} value.")
    };
}
