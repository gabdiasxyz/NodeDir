namespace NodeDir.Core;

internal static class ReplaceMatchNode
{
    public static NodeDefinition Definition { get; } = new("replace-match", "Replace Match",
        "Replace every exact, case-sensitive match. Leave Replacement empty to delete matches.",
        null, PortType.String, [ValueOperation.Operand("value", "TEXT", PortType.String) with { Multiline = true },
            new("find", "FIND", PortType.String, "", Multiline: true),
            new("replacement", "REPLACEMENT", PortType.String, "", Multiline: true)], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        var find = context.Value("find");
        if (find.Length == 0)
            return new([], "Enter nonempty text to find.");
        var replacement = context.Value("replacement");
        return ValueOperation.Apply(context, ["value"], values => ((string)values[0]).Replace(find, replacement, StringComparison.Ordinal));
    }
}
