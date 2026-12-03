namespace NodeDir.Core;

internal static class LiteralTextPredicate
{
    public static NodeDefinition Create(string id, string name, string description, string label, Func<string, string, bool> test) =>
        new(id, name, description, null, PortType.Boolean,
            [ValueOperation.Operand("value", "TEXT", PortType.String), new("search", label, PortType.String, "")], context =>
            {
                var query = context.Value("search");
                return ValueOperation.Apply(context, ["value"], values => test((string)values[0], query));
            });
}
