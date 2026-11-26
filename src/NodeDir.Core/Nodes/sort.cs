namespace NodeDir.Core;

internal static class SortNode
{
    public static NodeDefinition Definition { get; } = new("sort", "Sort", "Sort", "\uE8CB", "Order by file property",
        PortType.Files, PortType.Files, [new("value", "WINDOWS PROPERTY", PortType.String, "System.FileName", SuggestionSourceId: "windows-property"),
            new("descending", "Descending", PortType.Boolean, "false")], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        var files = context.ReadFiles();
        if (context.Input?.PlannedFiles is { } planned && files.Any(planned.Contains))
            throw new PreviewDeferredException("Sort needs the planned files to exist. Use Run to see the sorted output.");
        var (output, missing, empty) = Sort(files, context.Value("value").Trim(), context.Value("descending") == "true");
        return context.Selection(files, output, Warning(missing, "Some files do not provide this property"), Warning(empty, "Some files are empty"));
    }

    private static string? Warning(IReadOnlyList<string> files, string prefix) => files.Count == 0 ? null :
        $"{prefix}: {string.Join(", ", files.Select(Path.GetExtension).Select(ext => ext is "" ? "[no extension]" : ext)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))}";

    public static (IReadOnlyList<string> Paths, IReadOnlyList<string> MissingPaths, IReadOnlyList<string> EmptyPaths) Sort(
        IReadOnlyList<string> files, string property, bool descending)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Sorting by Windows properties requires Windows.");

        var result = WindowsPropertySort.Sort(files, property, descending);
        var missing = new List<string>();
        var empty = new List<string>();
        foreach (var path in result.MissingPaths)
            (IsEmptyFile(path) ? empty : missing).Add(path);

        return (result.Paths, missing, empty);
    }

    private static bool IsEmptyFile(string path)
    {
        try
        {
            return new FileInfo(path).Length == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
