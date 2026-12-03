namespace NodeDir.Core;

internal static class StartsWithNode
{
    public static NodeDefinition Definition { get; } = LiteralTextPredicate.Create("starts-with", "Starts With",
        "Check whether text starts with a literal prefix (ignores case)", "PREFIX", (text, query) =>
            text.StartsWith(query, StringComparison.OrdinalIgnoreCase));
}
