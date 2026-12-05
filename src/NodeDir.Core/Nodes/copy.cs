namespace NodeDir.Core;

public static class FileCopy
{
    public sealed record Notice(string Destination, string Reason, bool Skipped);
    public sealed record Batch(IReadOnlyList<string> Files, IReadOnlyList<Notice> Notices)
    {
        internal List<int> SourceRows { get; init; } = [];
        internal List<int> CopiedSourceRows { get; init; } = [];
        internal Dictionary<int, string> PlaceholderCopies { get; init; } = [];
        internal IReadOnlyList<string> DestinationRoots { get; init; } = [];
        public IReadOnlyDictionary<string, string> CopiedSources { get; init; } = new Dictionary<string, string>();
        internal IReadOnlyDictionary<string, FileIdentity.CopyWitness>? Witnesses { get; init; }
    }

    public static Batch Plan(IReadOnlyList<string> files, string folder, PathReservations reservations, CancellationToken token,
        Predicate<string>? isCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(reservations);
        return Process(files, folder, reservations, token, isCurrent, Environment.CurrentDirectory);
    }

    public static Batch Execute(IReadOnlyList<string> files, string folder, CancellationToken token, Predicate<string>? isCurrent = null) =>
        Process(files, folder, reservations: null, token, isCurrent, Environment.CurrentDirectory);

    internal static Batch Process(IReadOnlyList<string> files, string folder, PathReservations? reservations, CancellationToken token,
        Predicate<string>? isCurrent, string pathBase, bool captureProvenance = false, IReadOnlySet<string>? plannedSources = null,
        bool preserveRelativePaths = false, IReadOnlyList<string?>? sourceRoots = null,
        Action<string>? checkWatchDestination = null, IReadOnlyList<PlaceholderFile?>? placeholders = null, Func<int, string, bool>? isCurrentRow = null,
        bool renameOnCollision = false, DebugFileJournal? journal = null, Func<int, string>? rowFolder = null)
    {
        token.ThrowIfCancellationRequested();
        var syntheticOnly = reservations is not null && files.Count > 0 && placeholders?.All(sample => sample is not null) == true;
        var fixedDestination = rowFolder is null ? ResolveDestination(folder, syntheticOnly) : default;
        var outputs = new List<string>();
        var roots = new List<string>();
        var sourceRows = new List<int>();
        var copiedSourceRows = new List<int>();
        var placeholderCopies = new Dictionary<int, string>();
        var copiedSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var witnesses = captureProvenance && reservations is null && OperatingSystem.IsWindows()
            ? new Dictionary<string, FileIdentity.CopyWitness>(StringComparer.OrdinalIgnoreCase) : null;
        var notices = new List<Notice>();
        var sequence = new ParameterReferences.Ordinals();
        for (var row = 0; row < files.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            var source = files[row];
            var name = Path.GetFileName(source);
            var destination = source;
            try
            {
                var sample = placeholders?[row] is not null;
                var number = sequence.Next(sample);
                var (destinationFolder, folderKey, folderError) = rowFolder is null ? fixedDestination : ResolveDestination(rowFolder(number), sample);
                if (!preserveRelativePaths)
                    destination = Path.Combine(destinationFolder, name);
                var parts = preserveRelativePaths ? RelativeComponents(source, sourceRoots?[row]) : null;
                if (parts is not null)
                    destination = Path.Combine([destinationFolder, .. parts]);
                if (folderError is not null)
                    throw new IOException(folderError);
                if (placeholders?[row] is { } placeholder)
                {
                    if (reservations is null)
                        throw new InvalidOperationException("A Watch Folder placeholder cannot be copied on Run.");
                    if (placeholder.Entry.Invalidated)
                        throw new IOException("The placeholder was already changed by an earlier node.");
                    // Samples do not look up the source or compete with real destination reservations.
                    outputs.Add(destination);
                    roots.Add(destinationFolder);
                    sourceRows.Add(row);
                    placeholderCopies.Add(row, destination);
                    continue;
                }
                var targetFolder = parts is null ? destinationFolder : Path.GetDirectoryName(destination)!;
                var targetKey = parts is null ? folderKey : VerifyNestedFolder(folderKey, parts, reservations);
                if (parts is not null)
                    checkWatchDestination?.Invoke(targetKey);
                var verifiedSource = preserveRelativePaths ? VerifiedSource(source) : null;
                if ((isCurrentRow?.Invoke(row, verifiedSource ?? source) ?? isCurrent?.Invoke(verifiedSource ?? source)) == false || reservations?.IsVacated(verifiedSource ?? source) == true)
                {
                    notices.Add(new(destination, "The selected file was already renamed by an earlier node.", Skipped: false));
                    continue;
                }
                FileIdentity.CopyWitness? witness = null;
                FileAttributes? attributes = null;
                if ((reservations is not null && captureProvenance) || preserveRelativePaths)
                {
                    var key = verifiedSource ?? VerifiedSource(source);
                    if (reservations is not null && plannedSources?.Contains(source) == true)
                        attributes = reservations.GetPlannedAttributes(key);
                    else
                    {
                        attributes = FileSafety.ReadAttributes(key);
                        if (attributes is null || (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                            throw new IOException("The source is not an ordinary file.");
                    }
                }
                // With preserved paths, use the verified spelling for physical I/O but retain the user's root in outputs.
                var physicalFolder = preserveRelativePaths || checkWatchDestination is not null ? targetKey : targetFolder;
                bool copied;
                for (var suffix = 0L; ; suffix++)
                {
                    token.ThrowIfCancellationRequested();
                    var candidate = suffix == 0 ? name : CollisionName(name, suffix - 1);
                    destination = Path.Combine(targetFolder, candidate);
                    var target = Path.Combine(physicalFolder, candidate);
                    copied = reservations is not null
                        ? reservations.TryReserveUnoccupied(destination, targetFolder, targetKey, attributes)
                        : FileSafety.ReadAttributes(target) is null &&
                          TryCopyWithoutOverwrite(verifiedSource ?? source, target, physicalFolder, token, witnesses is not null, out witness, journal);
                    if (copied || !renameOnCollision)
                        break;
                    witness = null;
                }
                if (!copied)
                {
                    notices.Add(new(destination, "Destination already exists or is already planned.", Skipped: true));
                    continue;
                }
                outputs.Add(destination);
                roots.Add(destinationFolder);
                sourceRows.Add(row);
                // A single original can be copied under different roots. The removal port keeps its first successful copy.
                if (copiedSources.TryAdd(source, destination))
                {
                    copiedSourceRows.Add(row);
                    if (witness is not null)
                        witnesses![source] = witness;
                }
            }
            catch (Exception error) when ((error is not PreviewDeferredException || (preserveRelativePaths && reservations is null)) && FileSafety.IsFileError(error))
            {
                if (placeholders?[row]?.Visible != false)
                    notices.Add(new(destination, error.Message, Skipped: false));
            }
        }
        return new(outputs, notices) { CopiedSources = copiedSources, Witnesses = witnesses, SourceRows = sourceRows,
            CopiedSourceRows = copiedSourceRows, PlaceholderCopies = placeholderCopies, DestinationRoots = roots };

        (string Folder, string Key, string? Error) ResolveDestination(string operand, bool samplesOnly)
        {
            var (destination, key) = FileEntryKeys.GetCopyFolder(operand, pathBase, reservations is not null);
            // With relative paths, the base itself may receive no files. Check each verified target instead.
            if (!samplesOnly && !preserveRelativePaths)
                checkWatchDestination?.Invoke(key);
            string? error = null;
            if ((reservations is not null || preserveRelativePaths) && files.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                try { ValidateFolder(key, reservations); }
                catch (Exception failure) when (failure is not PreviewDeferredException && FileSafety.IsFileError(failure)) { error = failure.Message; }
            }
            return (destination, key, error);
        }
    }

    private static string CollisionName(string name, long index)
    {
        var extension = Path.GetExtension(name);
        if (extension.Length == name.Length)
            extension = "";
        var suffix = index == 0 ? " - Copy" : FormattableString.Invariant($" - Copy ({index})");
        return name[..(name.Length - extension.Length)] + suffix + extension;
    }

    private static string[] RelativeComponents(string source, string? root)
    {
        if (root is null || !Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(source))
            throw new IOException("Preserve Relative Paths needs a source folder for this file. Use Go To or Compare Folders.");
        var relative = ProjectPaths.LexicalPath(root, source, Path.GetRelativePath);
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (Path.IsPathRooted(relative) || parts.Any(part => part.Length == 0 || !FileSafety.IsValidFilename(part) ||
            (OperatingSystem.IsWindows() && (part.Length > 255 || part.Contains('~')))))
            throw new IOException("The file has no safe relative path under its source folder.");
        return parts;
    }

    private static string VerifyNestedFolder(string root, string[] parts, PathReservations? reservations)
    {
        var current = root;
        foreach (var part in parts.AsSpan(0, parts.Length - 1))
        {
            current = Path.Combine(current, part);
            var attributes = reservations?.IsResolvedVacated(current) == true ? null : FileSafety.ReadAttributes(current);
            if (attributes?.HasFlag(FileAttributes.ReparsePoint) == true)
                throw new IOException($"Copy will not follow a link inside the destination folder: {current}");
            if (reservations?.ContainsResolvedFile(current) == true || attributes?.HasFlag(FileAttributes.Directory) == false)
                throw new IOException($"A file occupies the destination folder path: {current}");
        }
        return current;
    }

    private static string VerifiedSource(string path)
    {
        var name = Path.GetFileName(path);
        if (name.Length == 0 || !FileSafety.IsValidFilename(name) || (OperatingSystem.IsWindows() && name.Contains('~')))
            throw new IOException("Expected an ordinary file name.");
        return Path.Combine(FileEntryKeys.GetPreviewFolderKey(Path.GetDirectoryName(path)!), name);
    }

    private static void ValidateFolder(string folderKey, PathReservations? reservations)
    {
        for (var current = folderKey; current is not null; current = Path.GetDirectoryName(current))
        {
            var attributes = reservations?.IsResolvedVacated(current) == true ? null : FileSafety.ReadAttributes(current);
            if (reservations?.ContainsResolvedFile(current) == true || (attributes is { } present && !present.HasFlag(FileAttributes.Directory)))
                throw new IOException($"A file occupies the destination folder path: {current}");
            if (attributes is not null)
                return;
        }
    }

    private static bool TryCopyWithoutOverwrite(string source, string destination, string folder, CancellationToken token,
        bool captureWitness, out FileIdentity.CopyWitness? witness, DebugFileJournal? journal)
    {
        witness = null;
        if (captureWitness)
            source = VerifiedSource(source);
        using var sourceParent = journal?.VerifyParent(source);
        journal?.VerifyCopySource(source);
        using var stable = captureWitness ? FileIdentity.OpenStable(source) : null;
        var sourceWitness = stable is not null ? FileIdentity.Read(stable) : default;
        if (journal is null) Directory.CreateDirectory(folder);
        else journal.CreateFolders(folder, journal.CopyCost(destination));
        using var targetParent = journal?.VerifyParent(destination);
        var staging = Directory.CreateDirectory(Path.Combine(folder, $".nodedir-{Guid.NewGuid():N}.tmp"));
        var temporary = Path.Combine(staging.FullName, Path.GetFileName(destination));
        try
        {
            // Native copy preserves platform file metadata, including Windows alternate data streams.
            File.Copy(source, temporary, overwrite: false);
            if (stable is not null)
            {
                using var copied = FileIdentity.OpenStable(temporary);
                witness = new(sourceWitness, FileIdentity.Read(copied));
            }
            token.ThrowIfCancellationRequested();
            return journal?.PublishCopy(temporary, destination) ?? FileSafety.TryMoveWithoutOverwrite(temporary, destination);
        }
        finally
        {
            try
            {
                if (FileSafety.ReadAttributes(temporary) is { } attributes)
                {
                    if (attributes.HasFlag(FileAttributes.ReadOnly))
                        File.SetAttributes(temporary, attributes & ~FileAttributes.ReadOnly);
                    File.Delete(temporary);
                }
                staging.Delete();
            }
            catch (Exception error) when (FileSafety.IsFileError(error))
            {
                // Cleanup must not mask the result of the copy or its original error.
                System.Diagnostics.Trace.TraceWarning("NodeDir could not clean up {0}: {1}", staging.FullName, error.Message);
            }
        }
    }

}

internal static class CopyNode
{
    private const string CopiedSources = "copied-sources";
    private static readonly NodeParameter PreserveRelativePaths = new("preserve-relative-paths", "Preserve Relative Paths", PortType.Boolean, "false", Optional: true);
    private static readonly NodeParameter RenameOnCollision = new("rename-on-collision", "Rename on Collision", PortType.Boolean, "false", Optional: true);
    public static NodeDefinition Definition { get; } = new("copy", "Copy", "Copy selected files on Run, optionally keeping paths relative to their source folders",
        PortType.Files, PortType.Files, [new("value", "DESTINATION FOLDER", PortType.String, "", IsFolder: true),
            PreserveRelativePaths, RenameOnCollision], Evaluate, HasEffects: true,
        ExtraOutputs: [new(CopiedSources, "Copied sources", PortType.Files)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file selection to Copy.");
        var value = FileEntryKeys.TrimFolderOperand(context.Value("value"));
        if (value.Length == 0)
            return new([], "Enter a destination folder.");
        var batch = FileCopy.Process(input.Files, value, context.Preview, context.CancellationToken, context.IsCurrent, context.PathBase,
            captureProvenance: true, plannedSources: input.PlannedFiles,
            preserveRelativePaths: context.Value(PreserveRelativePaths) == "true", sourceRoots: input.FileRoots,
            checkWatchDestination: context.CheckWatchDestination, placeholders: input.Placeholders, isCurrentRow: (row, path) => context.IsCurrentFile(row, path),
            renameOnCollision: context.Value(RenameOnCollision) == "true", journal: context.Journal,
            rowFolder: context.HasSequence("value") ? number => FileEntryKeys.TrimFolderOperand(context.Value("value", number)) : null);
        var planned = context.Preview is null ? null : batch.Files.Where((_, index) => !input.IsPlaceholderAt(batch.SourceRows[index]))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sourceRows = batch.CopiedSourceRows.Concat(batch.PlaceholderCopies.Keys).Order().ToArray();
        var sampleEntries = batch.PlaceholderCopies.Keys.ToDictionary(row => row, _ => new PlaceholderEntry());
        var destinations = context.Preview is null ? null : batch.SourceRows.ToDictionary(row => row, _ => new PreviewFileOccurrence());
        var relatedOccurrences = destinations is null ? null : new Dictionary<string, PreviewFileOccurrence>(StringComparer.OrdinalIgnoreCase);
        if (relatedOccurrences is not null)
            foreach (var row in batch.CopiedSourceRows)
                relatedOccurrences.TryAdd(input.Files[row], destinations![row]);
        var roots = batch.SourceRows.Select((row, index) => (row, root: batch.DestinationRoots[index])).ToDictionary(item => item.row, item => item.root);
        var result = new NodeResult(batch.Files)
        {
            FileRoots = batch.DestinationRoots,
            Effect = new("Copy", "copied", batch.Files.Count - batch.PlaceholderCopies.Count, batch.Notices.Select(n => new NodeDiagnostic(n.Destination, n.Reason, n.Skipped)).ToArray()),
            PlannedFiles = planned,
            Attributes = FileAttributesMap.Remap(input, batch.SourceRows.Select((row, index) => KeyValuePair.Create(input.Files[row], batch.Files[index]))),
            RowAttributes = input.RowAttributes?.Select(batch.SourceRows),
            PreviewOccurrences = destinations is null ? null : batch.SourceRows.Select(row => destinations[row]).ToArray(),
            Placeholders = input.Placeholders is null ? null : batch.SourceRows.Select(row => input.PlaceholderAt(row) is { } sample
                ? sample with { Planned = true, Entry = sampleEntries[row], Occurrence = new(), RelatedCopy = null, RelatedRoot = null, RelatedEntry = null, RelatedPreviewOccurrence = null } : null).ToArray(),
            Ports = new Dictionary<string, NodeResult>
            {
                [CopiedSources] = new(sourceRows.Select(row => input.Files[row]).ToArray())
                {
                    RelatedFiles = batch.CopiedSources, CopyWitnesses = batch.Witnesses, RelatedPreviewOccurrences = relatedOccurrences,
                    RelatedFileRoots = batch.CopiedSourceRows.ToDictionary(row => input.Files[row], row => roots[row], StringComparer.OrdinalIgnoreCase),
                    PlannedRelatedSources = planned is null ? null : batch.CopiedSources.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
                    PlannedFiles = input.PlannedFiles, Attributes = input.Attributes,
                    RowAttributes = input.RowAttributes?.Select(sourceRows), FileRoots = input.SelectFileRoots(sourceRows),
                   FileOccurrences = input.SelectFileOccurrences(sourceRows), PreviewOccurrences = input.SelectPreviewOccurrences(sourceRows),
                    Placeholders = input.Placeholders is null ? null : sourceRows.Select(row => batch.PlaceholderCopies.TryGetValue(row, out var copy)
                        ? input.PlaceholderAt(row)! with { RelatedCopy = copy, RelatedRoot = roots[row], RelatedEntry = sampleEntries[row], RelatedPreviewOccurrence = destinations?[row] } : null).ToArray()
                }
            }
        };
        return context.Preview is null ? result : PreviewFileEffects.MarkDestinations(result);
    }
}
