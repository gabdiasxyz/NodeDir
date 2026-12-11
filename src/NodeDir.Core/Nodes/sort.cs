namespace NodeDir.Core;

internal static class SortNode
{
    public static NodeDefinition Definition { get; } = new("sort", "Sort", "Order by a Windows property or an upstream named attribute",
        PortType.Files, PortType.Files, [new("value", "WINDOWS PROPERTY", PortType.String, "System.FileName", SuggestionSourceId: "windows-property"),
            new("descending", "DESCENDING", PortType.Boolean, "false")], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        var property = ReadProperty(context);
        var files = context.ReadFiles();
        var descending = context.Value("descending") == "true";
        if (OperatingSystem.IsWindows() && context.Input is { } input &&
            (input.HasRealAttribute(property) || input.HasAttribute(property) && context.ReadFileRows().All(input.IsPlaceholderAt)))
        {
            var rows = context.ReadFileRows();
            var keys = rows.Select(row => (Row: row, Key: input.AttributeAt(property, row))).ToArray();
            var present = keys.Where(item => item.Key is not null);
            var comparer = Comparer<IComparable>.Create(WindowsPropertySort.CompareKeys);
            var sorted = descending ? present.OrderByDescending(item => item.Key!, comparer) : present.OrderBy(item => item.Key!, comparer);
            var absent = keys.Where(item => item.Key is null).Select(item => item.Row).ToArray();
            return context.SelectionRows(rows, [.. sorted.Select(item => item.Row), .. absent],
                Warning(absent.Select(row => input.Files[row]).ToArray(), "Some files do not have this attribute"));
        }
        if (context.Input is { } selection && !PlaceholderFile.IsPathAlias(property) &&
            context.HasPlannedContentChanges(selection, context.ReadFileRows()))
            throw new PreviewDeferredException("Sort needs the overwritten files. Use Run to see the sorted output.");
        if (context.Input is { } samples && (samples.Placeholders is not null || PlaceholderFile.IsPathAlias(property)))
        {
            var rows = context.ReadFileRows();
            var keys = PlaceholderFile.ReadProperties(samples, rows, property);
            for (var index = 0; index < rows.Length; index++)
                if (samples.IsPlaceholderAt(rows[index]) && samples.AttributeAt(property, rows[index]) is { } key)
                    keys[index] = key;
            var comparer = OperatingSystem.IsWindows() ? Comparer<IComparable>.Create(WindowsPropertySort.CompareKeys)
                : Comparer<IComparable>.Default;
            var indices = Enumerable.Range(0, rows.Length).ToArray();
            var present = indices.Where(index => keys[index] is not null);
            var missingRows = indices.Where(index => keys[index] is null).Select(index => rows[index]).ToArray();
            var sorted = descending ? present.OrderByDescending(index => keys[index]!, comparer) : present.OrderBy(index => keys[index]!, comparer);
            return context.SelectionRows(rows, [.. sorted.Select(index => rows[index]), .. missingRows],
                Warning(missingRows.Select(row => samples.Files[row]).ToArray(), "Some files do not provide this property"));
        }
        if (context.Input?.PlannedFiles is { } planned && files.Any(planned.Contains))
            throw new PreviewDeferredException("Sort needs the planned files to exist. Use Run to see the sorted output.");
        var (output, missing, empty) = Sort(files, property, descending);
        return context.Selection(files, output, Warning(missing, "Some files do not provide this property"), Warning(empty, "Some files are empty"));
    }

    private static string ReadProperty(NodeContext context)
    {
        if (!context.HasAttributeReferences("value") || context.Input is not { } input)
            return context.Value("value").Trim();

        var rows = context.ReadFileRows();
        var numbers = context.SequenceNumbers(input, rows);
        string? property = null;
        for (var i = 0; i < rows.Length; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var key = context.Value("value", numbers[i], new(input, rows[i], context.FileSelectionEpoch)).Trim();
            if (property is not null && !StringComparer.OrdinalIgnoreCase.Equals(property, key))
                throw new FormatException("The attribute expression must select the same sort key for every file row.");
            property = key;
        }
        return property ?? context.Value("value").Trim();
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
