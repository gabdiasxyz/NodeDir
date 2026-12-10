namespace NodeDir.Core;

internal static class SelectFilesNode
{
    internal const string Id = "select-files";
    private const string Name = "Select Files";

    public static NodeDefinition Definition { get; } = new(Id, Name,
        "Select ordinary local files in line order, preserving duplicates. Relative paths use the project folder; any invalid line blocks downstream nodes.",
        null, PortType.Files, [new("value", "PATHS (ONE PER LINE)", PortType.String, "", Multiline: true, Optional: true)], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.ReadSeries("value") is not null)
            return new([], "Paths requires a single String containing one path per line, not a per-file series.");
        var files = new List<string>();
        var roots = new List<string?>();
        var errors = new List<string>();
        var deferred = false;
        using var reader = new StringReader(context.Value("value"));
        for (var line = 1; reader.ReadLine() is { } value; line++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(value))
                continue;
            try
            {
                var name = Path.GetFileName(value);
                if (name.Length is 0 or > 255 || !FileSafety.IsValidFilename(name) || name.IndexOfAny(['/', '\\', ':']) >= 0 ||
                    Path.IsPathRooted(value) && !Path.IsPathFullyQualified(value))
                    throw new IOException("Expected an ordinary local file path.");
                var folder = Path.GetDirectoryName(value);
                var (display, physical) = FileEntryKeys.GetLocalDestination(string.IsNullOrEmpty(folder) ? "." : folder,
                    context.PathBase, context.Preview is not null, Name, requireOrdinaryFolders: true, allowMissingFolders: true);
                var path = Path.Combine(physical, name);
                if (DebugFileJournal.IsInsideCache(physical))
                    throw new IOException("Files inside the Debug cache are not selectable.");
                if (context.Preview?.ContainsResolvedFile(path) == true)
                    throw new PreviewDeferredException("An earlier node plans to produce this file. Use Run to select it.");
                using var parent = new ArchiveFiles.DirectoryScope(physical, create: false);
                if (context.Preview?.IsResolvedVacated(path) == true || !FileEntryKeys.HasLiteralTildeEntry(path) ||
                    FileSafety.ReadAttributes(path) is not { } attributes)
                    throw new IOException("File not found.");
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    throw new IOException("Expected an ordinary file, not a directory or link.");
                var selected = Path.Combine(display, name);
                files.Add(selected);
                roots.Add(FileSelectionPaths.TryRelativePath(context.PathBase, selected, out _) ? context.PathBase : null);
            }
            catch (Exception error) when (FileSafety.IsFileError(error))
            {
                deferred |= error is PreviewDeferredException;
                errors.Add($"Line {line} ({value}): {error.Message}");
            }
        }
        return new NodeResult(files, errors.Count == 0 ? null : string.Join("\n", errors)) { FileRoots = roots, PreviewDeferred = deferred };
    }
}