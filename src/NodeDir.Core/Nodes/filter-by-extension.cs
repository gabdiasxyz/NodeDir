namespace NodeDir.Core;

internal static class FilterByExtensionNode
{
    public static NodeDefinition Definition { get; } = new("filter-by-extension", "Filter by Extension", "Keep files with the specified extension",
        PortType.Files, PortType.Files, [new("value", "EXTENSION", PortType.String, ".jpg")], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        var extension = context.Value("value").Trim();
        if (!IsExtension(extension))
            return new([], "Enter a file extension such as .jpg.");
        var files = context.ReadFiles();
        return context.Selection(files, FilterExtension(files, extension));
    }

    public static bool IsExtension(string value) => value.Length >= 2 && value[0] == '.' && value.LastIndexOf('.') == 0
        && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !value.Any(char.IsWhiteSpace);

    public static IReadOnlyList<string> FilterExtension(IEnumerable<string> paths, string extension)
        => paths.Where(path => string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase)).ToArray();
}