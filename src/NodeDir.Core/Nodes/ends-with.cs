namespace NodeDir.Core;

internal static class EndsWithNode
{
    public static NodeDefinition Definition { get; } = LiteralTextPredicate.Create("ends-with", "Ends With",
        "Check whether text ends with a literal suffix (ignores case)", "SUFFIX", (text, query) =>
            text.EndsWith(query, StringComparison.OrdinalIgnoreCase));
}
