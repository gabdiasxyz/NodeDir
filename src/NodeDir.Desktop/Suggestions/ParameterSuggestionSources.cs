namespace NodeDir.Desktop;

internal static class ParameterSuggestionSources
{
    private static readonly IReadOnlyDictionary<string, Func<string, Task<IReadOnlyList<string>>>> Sources =
        new Dictionary<string, Func<string, Task<IReadOnlyList<string>>>>(StringComparer.Ordinal)
        {
            ["windows-property"] = WindowsPropertySuggestions.FindAsync,
            ["read-property"] = WindowsPropertySuggestions.FindReadableAsync
        };

    public static Func<string, Task<IReadOnlyList<string>>>? Resolve(string? id) =>
        id is null ? null : Sources.GetValueOrDefault(id);
}
