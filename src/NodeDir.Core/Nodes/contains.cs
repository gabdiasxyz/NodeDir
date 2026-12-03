namespace NodeDir.Core;

internal static class ContainsNode
{
    public static NodeDefinition Definition { get; } = LiteralTextPredicate.Create("contains", "Contains",
        "Check whether text contains a literal substring (ignores case)", "SEARCH TEXT", (text, query) =>
            text.Contains(query, StringComparison.OrdinalIgnoreCase));
}
