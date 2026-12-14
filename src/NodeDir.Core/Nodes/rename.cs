using System.Text.RegularExpressions;

namespace NodeDir.Core;

public static class FileRename
{

    public sealed record Notice(string Path, string Reason, bool Skipped);
    public sealed record Batch(IReadOnlyList<string> Files, IReadOnlySet<string> ChangedPaths, IReadOnlyList<Notice> Notices,
        IReadOnlyList<string> MovedSources)
    {
        internal List<int> SourceRows { get; init; } = [];
        internal List<KeyValuePair<string, string>> OutputsBySource { get; init; } = [];
    }

    public static Batch Plan(IReadOnlyList<string> files, string pattern, string replacement,
        PathReservations reservations, CancellationToken token, Predicate<string>? isCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(reservations);
        return Process(files, pattern, replacement, reservations, token, isCurrent);
    }

    public static Batch Execute(IReadOnlyList<string> files, string pattern, string replacement, CancellationToken token,
        Predicate<string>? isCurrent = null) => Process(files, pattern, replacement, reservations: null, token, isCurrent);

    internal static Batch Process(IReadOnlyList<string> files, string pattern, string replacement,
        PathReservations? reservations, CancellationToken token, Predicate<string>? isCurrent,
        Predicate<string>? hasRelatedCopy = null, Action<string>? checkWatchDestination = null,
        IReadOnlyList<PlaceholderFile?>? placeholders = null, Func<int, string, bool>? isCurrentRow = null, DebugFileJournal? journal = null,
        ParameterReferences.Part[]? replacementParts = null, Func<int, int, string>? rowPattern = null, Predicate<int>? isPlanned = null,
        NodeResult? selection = null)
    {
        var regex = rowPattern is null ? Compile(pattern) : null;
        var parts = replacementParts ?? ParameterReferences.Scan(replacement, ParameterReferences.Grammar.RenameReplacement);
        // Compute names before moving anything. A malformed native regex still aborts
        // the batch, while an expression error can leave just that row without a name.
        var names = new (string Stem, string Extension)?[files.Count];
        var nameErrors = new string?[files.Count];
        var sequence = new ParameterReferences.Ordinals();
        for (var i = 0; i < files.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var number = sequence.Next(placeholders?[i] is not null);
            var leaf = Path.GetFileName(files[i]);
            var dotfile = leaf.LastIndexOf('.') == 0;
            var stem = dotfile ? leaf : Path.GetFileNameWithoutExtension(leaf);
            try
            {
                var effective = regex ?? Compile(rowPattern!(i, number));
                names[i] = (ParameterReferences.Replace(effective, stem, parts, number, token,
                    selection is null ? null : new(selection, i)), dotfile ? "" : Path.GetExtension(leaf));
            }
            catch (FormatException error) { nameErrors[i] = error.Message; }
        }

        static Regex Compile(string value) => value.Length == 0
            ? throw new ArgumentException("Enter a regular expression such as ^.+$.")
            : new(value, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

        var output = new List<string>();
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var moved = new List<string>();
        var sourceRows = new List<int>();
        var outputsBySource = new List<KeyValuePair<string, string>>();
        var notices = new List<Notice>();
        var entryKeys = new FileEntryKeys();
        // Batch inputs are a snapshot; neither a vacated name nor a newly claimed one is current.
        var changedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < files.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = files[i];
            if (names[i] is not { } name)
            {
                if (placeholders?[i]?.Visible != false)
                    notices.Add(new(source, nameErrors[i]!, Skipped: false));
                continue;
            }
            var (stem, extension) = name;
            var filename = stem + extension;
            try
            {
                if (placeholders?[i] is { } placeholder)
                {
                    if (reservations is null)
                        throw new InvalidOperationException("A Watch Folder placeholder cannot be renamed on Run.");
                    if (placeholder.Entry.Invalidated)
                        throw new IOException("The placeholder was already changed by an earlier node.");
                    if (stem.Length == 0 || !FileSafety.IsValidFilename(filename))
                        throw new ArgumentException("The replacement must produce a valid file name without a directory.");
                    if (placeholder.RelatedCopy is not null && filename != Path.GetFileName(source))
                        throw new IOException("Rename cannot change this source name without losing copy verification.");
                    var sample = Path.Combine(Path.GetDirectoryName(source)!, filename);
                    if (filename != Path.GetFileName(source))
                        placeholder.Entry.Invalidated = true;
                    output.Add(sample);
                    sourceRows.Add(i);
                    outputsBySource.Add(new(source, sample));
                    continue;
                }
                var sourceKey = entryKeys.GetKey(source);
                if (changedEntries.Contains(sourceKey))
                {
                    notices.Add(new(source, "The selected file was already changed in this rename batch.", Skipped: true));
                    continue;
                }
                if ((isCurrentRow?.Invoke(i, source) ?? isCurrent?.Invoke(source)) == false || reservations?.IsVacated(source) == true)
                    throw new IOException("The selected file was already renamed by an earlier node.");
                var sourceName = Path.GetFileName(source);
                var folder = Path.GetDirectoryName(source)!;
                var planned = reservations is not null && isPlanned?.Invoke(i) == true;
                string? verifiedFolder = null;
                if (NeedsLiteralCheck(sourceName))
                {
                    verifiedFolder = reservations is null ? VerifyRunFolder(folder) : FileEntryKeys.GetPreviewFolderKey(folder);
                    var literalSource = Path.Combine(verifiedFolder, sourceName);
                    if (reservations is null || (!planned && !reservations.ContainsResolvedFile(literalSource)))
                        RequireSourceFile(source, FileEntryKeys.ReadLiteralFileAttributes(literalSource));
                }
                else if (reservations is null)
                    RequireSourceFile(source, FileSafety.ReadAttributes(source));
                if (filename == sourceName)
                {
                    output.Add(source);
                    sourceRows.Add(i);
                    outputsBySource.Add(new(source, source));
                    continue;
                }
                if (stem.Length == 0 || !FileSafety.IsValidFilename(filename))
                    throw new ArgumentException("The replacement must produce a valid file name without a directory.");
                if (hasRelatedCopy?.Invoke(source) == true)
                    throw new IOException("Rename cannot change this source name without losing copy verification.");
                var destination = Path.Combine(folder, filename);
                var physicalFolder = verifiedFolder ?? folder;
                if (checkWatchDestination is not null)
                {
                    physicalFolder = FileEntryKeys.GetLocalDestination(folder, folder, reservations is not null, "Rename").FolderKey;
                    checkWatchDestination(physicalFolder);
                }
                else if (reservations is null && verifiedFolder is null && NeedsLiteralCheck(filename))
                    physicalFolder = VerifyRunFolder(folder);
                var destinationKey = entryKeys.GetKey(destination);
                var caseOnly = OperatingSystem.IsWindows() && string.Equals(source, destination, StringComparison.OrdinalIgnoreCase);
                var success = reservations is null
                    ? TryRunRename(physicalFolder, sourceName, filename, caseOnly, journal)
                    : TryPlanRename(reservations, sourceName, destination, folder, verifiedFolder ?? FileEntryKeys.GetPreviewFolderKey(folder), caseOnly, planned);
                if (!success)
                {
                    notices.Add(new(source, $"Destination already exists or is already planned: {filename}", Skipped: true));
                    continue;
                }
                output.Add(destination);
                sourceRows.Add(i);
                outputsBySource.Add(new(source, destination));
                changed.Add(destination);
                moved.Add(source);
                changedEntries.Add(sourceKey);
                changedEntries.Add(destinationKey);
            }
            catch (Exception error) when (error is not PreviewDeferredException && FileSafety.IsFileError(error))
            {
                if (placeholders?[i]?.Visible != false)
                    notices.Add(new(source, error.Message, Skipped: false));
            }
        }
        return new(output, changed, notices, moved) { OutputsBySource = outputsBySource, SourceRows = sourceRows };
    }


    private static bool NeedsLiteralCheck(string name) => OperatingSystem.IsWindows() && name.Contains('~');

    private static string VerifyRunFolder(string folder) =>
        FileEntryKeys.GetLocalDestination(folder, Environment.CurrentDirectory, preview: false, "Rename").FolderKey;

    private static void RequireSourceFile(string path, FileAttributes? attributes)
    {
        if (attributes is null || attributes.Value.HasFlag(FileAttributes.Directory))
            throw new FileNotFoundException("The selected file no longer exists as a file.", path);
    }

    private static bool TryRunRename(string folder, string sourceName, string filename, bool caseOnly, DebugFileJournal? journal)
    {
        var source = Path.Combine(folder, sourceName);
        var destination = Path.Combine(folder, filename);
        if (!caseOnly && (NeedsLiteralCheck(filename) ? FileEntryKeys.ReadLiteralFileAttributes(destination) : FileSafety.ReadAttributes(destination)) is not null)
            return false;
        return journal?.Rename(source, destination) ?? FileSafety.TryMoveWithoutOverwrite(source, destination);
    }

    private static bool TryPlanRename(PathReservations reservations, string sourceName, string destination, string folder, string folderKey,
        bool caseOnly, bool planned)
    {
        var sourceKey = Path.Combine(folderKey, sourceName);
        var simulated = planned || reservations.ContainsResolvedFile(sourceKey);
        var attributes = simulated ? reservations.GetPlannedAttributes(sourceKey) : FileSafety.ReadAttributes(sourceKey);
        Action? checkSharing = OperatingSystem.IsWindows() && !simulated
            ? () => FileIdentity.CheckPreviewDeleteSharing(sourceKey) : null;
        if (caseOnly)
        {
            checkSharing?.Invoke();
            reservations.RecordCaseOnlyRename(sourceKey, attributes);
        }
        else
        {
            if (!reservations.TryReserveUnoccupied(destination, folder, folderKey, attributes, allowLiteralTildes: true, beforeReserve: checkSharing))
                return false;
            reservations.VacateResolvedFile(sourceKey);
        }
        return true;
    }
}

internal static class RenameNode
{
    public static NodeDefinition Definition { get; } = new("rename", "Rename", "Rename file names with a regular expression",
        PortType.Files, PortType.Files, [new("value", "REGEX PATTERN", PortType.String, "^.+$"),
            new("replacement", "REPLACEMENT", PortType.String, "$0")], Evaluate, HasEffects: true)
    { RowSequenceExpressions = new HashSet<string> { "value", "replacement" } };

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file selection to Rename.");
        var rowPattern = context.HasSequence("value");
        var replacementParts = context.StringTemplates.GetValueOrDefault("replacement");
        var pattern = rowPattern ? "" : context.Value("value");
        var replacement = replacementParts is null ? context.Value("replacement") : "";
        try
        {
            var related = input.RelatedFiles;
            var batch = FileRename.Process(input.Files, pattern, replacement, context.Preview,
                context.CancellationToken, context.IsCurrent, related is { Count: > 0 } ? related.ContainsKey : null,
                context.CheckWatchDestination, input.Placeholders, (row, path) => context.IsCurrentFile(row, path), context.Journal,
                replacementParts, rowPattern ? (row, number) => context.Value("value", number, new(input, row)) : null,
                input.IsFilePlannedAt, input);
            var planned = context.Preview is null ? null : batch.Files.Where(file => batch.ChangedPaths.Contains(file) ||
                input.PlannedFiles?.Contains(file) == true).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unchanged = related is { Count: > 0 } ? batch.OutputsBySource
                .Where((pair, index) => !input.IsPlaceholderAt(batch.SourceRows[index]) && pair.Key == pair.Value && related.ContainsKey(pair.Key))
                .Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
            var result = new NodeResult(batch.Files)
            {
                Effect = new("Rename", "renamed", batch.ChangedPaths.Count, batch.Notices.Select(n => new NodeDiagnostic(n.Path, n.Reason, n.Skipped)).ToArray()),
                PlannedFiles = planned is { Count: > 0 } ? planned : null,
                RelatedFiles = KeepUnchanged(related),
                RelatedFileRoots = KeepUnchanged(input.RelatedFileRoots),
                    RelatedPreviewOccurrences = KeepUnchanged(input.RelatedPreviewOccurrences),
                CopyWitnesses = KeepUnchanged(input.CopyWitnesses),
                RelatedEpoch = unchanged is { Count: > 0 } ? input.RelatedEpoch : null,
                RelatedSourceEpochs = KeepUnchanged(input.RelatedSourceEpochs),
                PlannedRelatedSources = unchanged is { Count: > 0 } && input.PlannedRelatedSources is { } plannedSources
                    ? unchanged.Where(plannedSources.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase) : null,
                Attributes = FileAttributesMap.Remap(input, batch.OutputsBySource),
                RowAttributes = input.RowAttributes?.Select(batch.SourceRows),
                FileRoots = input.SelectFileRoots(batch.SourceRows),
                FileOccurrences = input.SelectFileOccurrences(batch.SourceRows),
                PreviewOccurrences = input.SelectPreviewOccurrences(batch.SourceRows),
                Placeholders = input.Placeholders is null ? null : batch.SourceRows.Select((row, index) =>
                    input.PlaceholderAt(row) is { } sample && input.Files[row] != batch.Files[index]
                        ? sample with { Planned = true, Entry = new(), Occurrence = new() } : input.PlaceholderAt(row)).ToArray(),
                InvalidatedPaths = batch.MovedSources.Concat(batch.ChangedPaths).ToArray()
            };

            if (context.Preview is null)
                return result;
            result = PreviewFileEffects.Mark(result, batch.OutputsBySource
                .Select(pair => pair.Key == pair.Value ? PreviewFileEffect.None : PreviewFileEffect.Changed).ToArray());
            if (batch.SourceRows.Count == input.Files.Count)
                return result;

            var nextOutput = 0;
            var display = new PreviewFileRow[input.Files.Count];
            for (var row = 0; row < display.Length; row++)
                display[row] = nextOutput < batch.SourceRows.Count && batch.SourceRows[nextOutput] == row
                    ? PreviewFileRow.From(result, nextOutput++) : PreviewFileRow.From(input, row) with { Effect = PreviewFileEffect.None };
            return result with { PreviewDisplayRows = display };

            IReadOnlyDictionary<string, T>? KeepUnchanged<T>(IReadOnlyDictionary<string, T>? values) =>
                unchanged is { Count: > 0 } && values is not null ? values.Where(pair => unchanged.Contains(pair.Key))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase) : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return new([], "The rename regular expression took too long. Try a simpler pattern.");
        }
    }
}
