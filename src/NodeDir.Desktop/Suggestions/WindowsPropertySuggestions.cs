namespace NodeDir.Desktop;

internal static class WindowsPropertySuggestions
{
    private static readonly Lazy<Task<WindowsFileProperty[]>> Catalog = new(() => Task.Run(() =>
        WindowsPropertySort.GetPropertyCatalog().Where(property => property.SortType is not null &&
            FilePropertyGuide.IsFileProperty(property.CanonicalName)).ToArray()));

    public static async Task<IReadOnlyList<string>> FindReadableAsync(string text)
    {
        var properties = await FindAsync(text).ConfigureAwait(false);
        var query = text.Trim();
        return query.Length > 0 && ReadPropertyNode.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase)
            ? [ReadPropertyNode.RelativePath, .. properties.Take(11)] : properties;
    }

    public static async Task<IReadOnlyList<string>> FindAsync(string text)
    {
        var catalog = await Catalog.Value.ConfigureAwait(false);
        var query = text.Trim();
        var terms = query.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return catalog.Where(property => terms.All(term => property.CanonicalName.Contains(term, comparison) ||
                property.DisplayName.Contains(term, comparison)))
            .OrderBy(property => string.Equals(property.CanonicalName, query, comparison) ? 0
                : property.CanonicalName.StartsWith(query, comparison) || property.DisplayName.StartsWith(query, comparison) ? 1 : 2)
            .ThenBy(property => property.CanonicalName, StringComparer.OrdinalIgnoreCase)
            .Take(12).Select(property => property.CanonicalName).ToArray();
    }
}
