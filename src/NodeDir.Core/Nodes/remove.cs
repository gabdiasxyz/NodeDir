namespace NodeDir.Core;

internal static class RemoveNode
{
    private const string CopyChanged = "The source or related copy changed after Copy. The source was not removed.";

    public static NodeDefinition Definition { get; } = new("remove", "Remove", "Permanently delete selected files on Run",
        PortType.Files, PortType.Files, [], Evaluate, HasEffects: true,
        PrimaryOutput: new("related", "Related copies", PortType.Files));

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file selection to Remove.");
        var removed = new List<string>();
        var related = new List<string>();
        var plannedRelated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removedRows = new List<int>();
        var relatedRows = new List<int>();
        var relatedRoots = new List<string?>();
        var invalidated = new List<string>();
        var notices = new List<NodeDiagnostic>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var row = 0; row < input.Files.Count; row++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var file = input.Files[row];
            try
            {
                if (input.PlaceholderAt(row) is { } placeholder)
                {
                    if (context.Preview is null)
                        throw new InvalidOperationException("A Watch Folder placeholder cannot be removed on Run.");
                    if (placeholder.Entry.Invalidated)
                        throw new IOException("The placeholder was already changed by an earlier node.");
                    if (placeholder.RelatedCopy is not null && placeholder.RelatedEntry is not { Invalidated: false })
                        throw new IOException("The related copy is no longer available. The placeholder was not removed.");
                    placeholder.Entry.Invalidated = true;
                    removed.Add(file);
                    removedRows.Add(row);
                    if (placeholder.RelatedCopy is { } sample)
                    {
                        related.Add(sample);
                        relatedRows.Add(row);
                        relatedRoots.Add(placeholder.RelatedRoot);
                    }
                    continue;
                }
                var parent = Path.GetDirectoryName(file) ?? throw new IOException("Expected a file path.");
                var name = Path.GetFileName(file);
                if (!FileSafety.IsValidFilename(name) || name.Length == 0 || (OperatingSystem.IsWindows() && name.Contains('~')))
                    throw new IOException("Expected an ordinary file name.");
                var key = Path.Combine(FileEntryKeys.GetPreviewFolderKey(parent), name);
                if (seen.Contains(key))
                    continue;
                if (!context.IsCurrentFile(row) || context.Preview?.IsVacated(file) == true)
                    throw new IOException("The selected file was already changed by an earlier node.");
                seen.Add(key);
                var copy = input.RelatedFiles?.GetValueOrDefault(file);
                // A fresh selection from an in-place writer does not refresh Copy's witness.
                if (copy is not null && context.Preview is not null && OperatingSystem.IsWindows() &&
                    input.RelatedEpochFor(file) is { } copyEpoch && context.IsCurrentAtEpoch?.Invoke(file, copyEpoch) == false)
                    throw new IOException(CopyChanged);
                var copyKey = copy is null ? null : Path.Combine(FileEntryKeys.GetPreviewFolderKey(Path.GetDirectoryName(copy)!), Path.GetFileName(copy));
                var plannedCopy = input.PlannedRelatedSources?.Contains(file) == true;
                if (context.CheckWatchDestination is { } checkDestination)
                {
                    // A verified Move may consume watched originals, but direct Remove may not.
                    if (copyKey is null)
                        checkDestination(Path.GetDirectoryName(key)!);
                    else
                        checkDestination(Path.GetDirectoryName(copyKey)!);
                }
                if (copy is not null && (!context.IsRelatedCurrent(file, copy) || context.Preview?.IsVacated(copy) == true ||
                    (!plannedCopy && FileSafety.ReadAttributes(copyKey!) is null)))
                    throw new IOException("The related copy is no longer available. The source was not removed.");
                var attributes = context.Preview is { } planning && input.PlannedFiles?.Contains(file) == true
                    ? planning.GetPlannedAttributes(key) ?? throw new PreviewDeferredException("The planned file's attributes are unknown. Use Run to see whether it can be removed.")
                    : FileSafety.ReadAttributes(key) ?? throw new FileNotFoundException("The selected file no longer exists.");
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Remove requires a writable ordinary file, not a directory or link.");
                if (context.Preview is { } preview)
                {
                    if (OperatingSystem.IsWindows() && !input.IsFilePlannedAt(row))
                    {
                        using var probe = FileIdentity.OpenStable(key, delete: true, readContent: copy is not null);
                    }
                    preview.Vacate(key);
                }
                else if (OperatingSystem.IsWindows())
                    RemoveVerifiedFile(key, copyKey, input.CopyWitnesses?.GetValueOrDefault(file), context.Journal, context.CancellationToken);
                else
                    File.Delete(key);
                removed.Add(file);
                invalidated.Add(file);
                removedRows.Add(row);
                if (copy is not null)
                {
                    related.Add(copy);
                    if (plannedCopy)
                        plannedRelated.Add(copy);
                    relatedRows.Add(row);
                    relatedRoots.Add(input.RelatedFileRoots?.GetValueOrDefault(file));
                }
            }
            catch (Exception error) when (error is not PreviewDeferredException && FileSafety.IsFileError(error))
            {
                notices.Add(new(file, error.Message, Skipped: false));
            }
        }
        var result = new NodeResult(related)
        {
            InvalidatedPaths = invalidated, Effect = new("Remove", "removed", invalidated.Count, notices),
            PlannedRemovals = context.Preview is not null ? removed : [],
            PreviewRemovalOccurrences = context.Preview is null ? null : input.SelectPreviewOccurrences(removedRows),
            PlannedRemovalAttributes = context.Preview is null ? [] : removedRows
                .Select(row => (IReadOnlyList<KeyValuePair<string, string>>)input.AttributesAt(row).ToArray()).ToArray(),
            RowAttributes = input.RowAttributes?.Select(relatedRows),
            PreviewOccurrences = context.Preview is null ? null : relatedRows.Select(row => input.PlaceholderAt(row) is { } sample
                ? sample.RelatedPreviewOccurrence : input.RelatedPreviewOccurrences?.GetValueOrDefault(input.Files[row])).ToArray(),
            Placeholders = input.Placeholders is null ? null : relatedRows.Select(row => input.PlaceholderAt(row) is { } sample
                ? sample with { Planned = true, Entry = sample.RelatedEntry!, Occurrence = new(), RelatedCopy = null, RelatedRoot = null, RelatedEntry = null, RelatedPreviewOccurrence = null } : null).ToArray(),
            PlaceholderRemovals = context.Preview is null || input.Placeholders is null ? null : removedRows.Select(input.PlaceholderAt).ToArray(),
            FileRoots = input.RelatedFileRoots is not null || input.Placeholders is not null ? relatedRoots : null,
            PlannedFiles = input.PlannedRelatedSources is null ? null : plannedRelated,
            Attributes = FileAttributesMap.Remap(input, invalidated.Where(file => input.RelatedFiles?.ContainsKey(file) == true)
                .Select(file => KeyValuePair.Create(file, input.RelatedFiles![file])))
        };
        // Retain the copy occurrence for enclosing previews; only the Copy owns its tint.
        return result;
    }

    private static void RemoveVerifiedFile(string path, string? copy, FileIdentity.CopyWitness? witness,
        DebugFileJournal? journal, CancellationToken token)
    {
        using var parent = journal?.VerifyParent(path);
        using var source = FileIdentity.OpenStable(path, delete: true, readContent: copy is not null);
        var current = FileIdentity.Read(source, allowReadOnly: false);
        using var destination = copy is null ? null : FileIdentity.OpenForRead(copy);
        if (destination is not null && (witness is null || witness.Source != current || witness.Destination != FileIdentity.Read(destination) ||
            witness.ContentHash != FileIdentity.ContentHash(source, token) || witness.ContentHash != FileIdentity.ContentHash(destination, token)))
            throw new IOException(CopyChanged);
        token.ThrowIfCancellationRequested();
        if (journal is null) FileIdentity.Delete(source);
        else journal.Remove(path, source);
        // Close the source before releasing the hold on its verified copy.
        source.Dispose();
    }
}
