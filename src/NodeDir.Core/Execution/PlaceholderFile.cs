namespace NodeDir.Core;

// A simulated entry is not identified by its display path: another sample or a real file can share it.
internal sealed class PlaceholderEntry
{
    internal bool Invalidated { get; set; }
}

internal sealed record PlaceholderFile(bool Visible = true, bool Planned = false, string? RelatedCopy = null, string? RelatedRoot = null)
{
    internal PlaceholderEntry Entry { get; init; } = new();
    internal object Occurrence { get; init; } = new();
    internal PlaceholderEntry? RelatedEntry { get; init; }
    internal PreviewFileOccurrence? RelatedPreviewOccurrence { get; init; }

    internal static IComparable?[] ReadProperties(NodeResult input, IReadOnlyList<int> rows, string property)
    {
        var output = new IComparable?[rows.Count];
        var physical = new List<int>();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var path = input.Files[row];
            if (input.IsPlaceholderAt(row) || IsPathAlias(property))
                output[i] = PathProperty(path, property);
            else
                physical.Add(i);
        }
        if (physical.Any(i => input.PlannedFiles?.Contains(input.Files[rows[i]]) == true))
            throw new PreviewDeferredException("This property needs the planned files to exist. Use Run to read it.");
        if (physical.Count != 0)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Reading Windows properties requires Windows.");
            var values = WindowsPropertySort.ReadValues(physical.Select(i => input.Files[rows[i]]).ToArray(), property);
            for (var i = 0; i < physical.Count; i++)
                output[physical[i]] = values[i];
        }
        return output;
    }

    internal static bool SupportsPathProperty(string property) => PathAccessor(property) is not null;

    internal static bool IsPathAlias(string property) => !property.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
        && SupportsPathProperty(property);

    internal static string? PathProperty(string path, string property) => PathAccessor(property)?.Invoke(path);

    private static Func<string, string?>? PathAccessor(string property) => property.ToUpperInvariant() switch
    {
        "NAME" or "FILENAME" or "SYSTEM.FILENAME" or "SYSTEM.ITEMNAMEDISPLAY" => Path.GetFileName,
        "NAMEWITHOUTEXTENSION" or "STEM" => Path.GetFileNameWithoutExtension,
        "EXTENSION" or "SYSTEM.FILEEXTENSION" => Path.GetExtension,
        "PATH" or "SYSTEM.ITEMPATHDISPLAY" => path => path,
        "FOLDER" or "SYSTEM.ITEMFOLDERPATHDISPLAY" => Path.GetDirectoryName,
        _ => null
    };
}
