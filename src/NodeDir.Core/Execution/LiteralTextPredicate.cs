namespace NodeDir.Core;

internal static class LiteralTextPredicate
{
    public static NodeDefinition Create(string id, string name, string description, string label, Func<string, string, bool> test) =>
        new(id, name, description, null, PortType.Boolean,
            [ValueOperation.Operand("value", "TEXT", PortType.String), new("search", label, PortType.String, "")],
            context => ValueOperation.Apply(context, ["value"], (values, number, row) => test((string)values[0], context.Value("search", number, row))));
}
