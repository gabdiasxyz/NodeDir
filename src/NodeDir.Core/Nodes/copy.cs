namespace NodeDir.Core;

public static class FileCopy
{
    public sealed record Notice(string Destination, string Reason, bool Skipped);
    public sealed record Batch(IReadOnlyList<string> Files, IReadOnlyList<Notice> Notices)
    {
        public IReadOnlyDictionary<string, string> CopiedSources { get; init; } = new Dictionary<string, string>();
        internal IReadOnlyList<Occurrence> Occurrences { get; init; } = [];
        internal bool CapturesWitnesses { get; init; }
        internal bool DroppedStaleSource { get; init; }
    }

    internal sealed record Occurrence(int SourceRow, string Source, string Destination, string DestinationRoot,
        PlaceholderFile? Sample = null, FileIdentity.CopyWitness? Witness = null, bool IsFirstRealCopy = false);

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
        bool renameOnCollision = false, DebugFileJournal? journal = null, Func<int, string>? rowFolder = null,
        bool requireWritableSource = false)
    {
        token.ThrowIfCancellationRequested();
        var syntheticOnly = reservations is not null && files.Count > 0 && placeholders?.All(sample => sample is not null) == true;
        var fixedDestination = rowFolder is null ? ResolveDestination(folder, syntheticOnly) : default;
        var occurrences = new List<Occurrence>();
        var seenRealSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Saved Move recipes already opt in through Require Writable Source; ordinary Copy keeps all occurrences.
        var moveSources = requireWritableSource ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        var capturesWitnesses = captureProvenance && reservations is null && OperatingSystem.IsWindows();
        var notices = new List<Notice>();
        var droppedStaleSource = false;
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
                // Claim the same verified entry that Remove would use, even if this row's copy later fails.
                string? sourceKey = null;
                if (!sample && moveSources is not null)
                {
                    sourceKey = VerifiedSource(source);
                    if (!moveSources.Add(sourceKey))
                        continue;
                }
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
                    occurrences.Add(new(row, source, destination, destinationFolder, Sample: placeholder));
                    continue;
                }
                var targetFolder = parts is null ? destinationFolder : Path.GetDirectoryName(destination)!;
                var targetKey = parts is null ? folderKey : VerifyNestedFolder(folderKey, parts, reservations);
                if (parts is not null)
                    checkWatchDestination?.Invoke(targetKey);
                var verifiedSource = preserveRelativePaths ? sourceKey ?? VerifiedSource(source) : null;
                if ((isCurrentRow?.Invoke(row, verifiedSource ?? source) ?? isCurrent?.Invoke(verifiedSource ?? source)) == false || reservations?.IsVacated(verifiedSource ?? source) == true)
                {
                    droppedStaleSource = true;
                    notices.Add(new(destination, "The selected file was already renamed by an earlier node.", Skipped: false));
                    continue;
                }
                FileIdentity.CopyWitness? witness = null;
                FileAttributes? attributes = null;
                sourceKey ??= verifiedSource;
                var plannedSource = reservations is not null && plannedSources?.Contains(source) == true;
                if ((reservations is not null && captureProvenance) || preserveRelativePaths || requireWritableSource)
                {
                    var key = sourceKey ??= VerifiedSource(source);
                    if (plannedSource)
                        attributes = reservations!.GetPlannedAttributes(key);
                    else
                    {
                        attributes = FileEntryKeys.ReadLiteralFileAttributes(key);
                        if (attributes is null || (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                            throw new IOException("The source is not an ordinary file.");
                    }
                }
                // Keep Move within Remove's source policy before claiming a collision name or publishing a copy.
                if (requireWritableSource)
                {
                    if (OperatingSystem.IsWindows() && name.Contains('~'))
                        throw new IOException("Move requires an ordinary file name that Remove can verify. The file was not copied.");
                    var sourceAttributes = attributes ?? throw new PreviewDeferredException(
                        "The planned file's attributes are unknown. Use Run to see whether it can be moved.");
                    if (sourceAttributes.HasFlag(FileAttributes.ReadOnly))
                        throw new IOException("Move cannot remove a read-only source. The file was not copied.");
                    // Point-in-time only: Remove still verifies the source and its published copy.
                    if (!plannedSource)
                        FileIdentity.CheckRemoveSharing(sourceKey!);
                }
                Action? checkSharing = reservations is not null && OperatingSystem.IsWindows() && !plannedSource
                    ? CheckSourceSharing : null;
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
                        ? reservations.TryReserveUnoccupied(destination, targetFolder, targetKey, attributes, allowLiteralTildes: true,
                            beforeReserve: checkSharing)
                        : (OperatingSystem.IsWindows() && candidate.Contains('~')
                            ? FileEntryKeys.ReadLiteralFileAttributes(Path.Combine(targetKey, candidate)) : FileSafety.ReadAttributes(target)) is null &&
                          TryCopyWithoutOverwrite(verifiedSource ?? source, target, physicalFolder, token, capturesWitnesses,
                              out witness, journal, requireWritableSource);
                    if (copied || !renameOnCollision)
                        break;
                    witness = null;
                }
                if (!copied)
                {
                    notices.Add(new(destination, "Destination already exists or is already planned.", Skipped: true));
                    continue;
                }
                // A single original can be copied under different roots. The removal port keeps its first successful copy.
                occurrences.Add(new(row, source, destination, destinationFolder, Witness: witness, IsFirstRealCopy: seenRealSources.Add(source)));

                void CheckSourceSharing()
                {
                    var key = sourceKey ?? VerifiedSource(source);
                    if (reservations!.ContainsResolvedFile(key))
                        return;
                    if (sourceKey is null && Path.GetFileName(key).Contains('~'))
                        _ = FileEntryKeys.ReadLiteralFileAttributes(key);
                    FileIdentity.CheckPreviewReadSharing(key);
                }
            }
            catch (Exception error) when ((error is not PreviewDeferredException || (preserveRelativePaths && reservations is null)) && FileSafety.IsFileError(error))
            {
                if (placeholders?[row]?.Visible != false)
                    notices.Add(new(destination, error.Message, Skipped: false));
            }
        }
        return new(occurrences.Select(copy => copy.Destination).ToArray(), notices)
        {
            Occurrences = occurrences, CapturesWitnesses = capturesWitnesses, DroppedStaleSource = droppedStaleSource,
            CopiedSources = occurrences.Where(copy => copy.IsFirstRealCopy)
                .ToDictionary(copy => copy.Source, copy => copy.Destination, StringComparer.OrdinalIgnoreCase)
        };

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
            (OperatingSystem.IsWindows() && part.Length > 255)) ||
            (OperatingSystem.IsWindows() && parts[..^1].Any(part => part.Contains('~'))))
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
        if (name.Length == 0 || !FileSafety.IsValidFilename(name))
            throw new IOException("Expected an ordinary file name.");
        var folder = Path.GetDirectoryName(path);
        return Path.Combine(FileEntryKeys.GetPreviewFolderKey(string.IsNullOrEmpty(folder) ? Environment.CurrentDirectory : folder), name);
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
        bool captureWitness, out FileIdentity.CopyWitness? witness, DebugFileJournal? journal, bool requireWritableSource)
    {
        witness = null;
        if (captureWitness)
            source = VerifiedSource(source);
        if (OperatingSystem.IsWindows() && Path.GetFileName(source).Contains('~'))
            _ = FileEntryKeys.ReadLiteralFileAttributes(captureWitness ? source : VerifiedSource(source));
        using var sourceParent = journal?.VerifyParent(source);
        journal?.VerifyCopySource(source);
        using var stable = captureWitness ? FileIdentity.OpenForRead(source) : null;
        var sourceWitness = stable is not null ? FileIdentity.Read(stable, allowReadOnly: !requireWritableSource) : default;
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
                witness = new(sourceWitness, FileIdentity.Read(copied), FileIdentity.ContentHash(stable, token));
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
    private static readonly NodeParameter RequireWritableSource = new("require-writable-source", "Require Writable Source",
        PortType.Boolean, "false", Connectable: false, Optional: true);
    public static NodeDefinition Definition { get; } = new("copy", "Copy", "Copy selected files on Run, optionally keeping paths relative to their source folders",
        PortType.Files, PortType.Files, [new("value", "DESTINATION FOLDER", PortType.String, "", IsFolder: true),
            PreserveRelativePaths, RenameOnCollision, RequireWritableSource], Evaluate, HasEffects: true,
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
            rowFolder: context.HasSequence("value") ? number => FileEntryKeys.TrimFolderOperand(context.Value("value", number)) : null,
            requireWritableSource: context.Value(RequireWritableSource) == "true");
        var preview = context.Preview is not null;
        var destinations = batch.Occurrences.Select(copy => (Copy: copy,
            Preview: preview ? new PreviewFileOccurrence() : null,
            Sample: copy.Sample is { } sample
                ? sample with { Planned = true, Entry = new(), Occurrence = new(), RelatedCopy = null, RelatedRoot = null, RelatedEntry = null, RelatedPreviewOccurrence = null }
                : null)).ToArray();
        var sources = destinations.Where(row => row.Copy.IsFirstRealCopy || row.Sample is not null).ToArray();
        var realSources = sources.Where(row => row.Copy.IsFirstRealCopy).ToArray();
        var sourceRows = sources.Select(row => row.Copy.SourceRow).ToArray();
        var planned = preview ? batch.Occurrences.Where(copy => copy.Sample is null).Select(copy => copy.Destination)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var result = new NodeResult(batch.Files)
        {
            HasDroppedStaleGroupMembers = input.HasDroppedStaleGroupMembers,
            FileRoots = batch.Occurrences.Select(copy => copy.DestinationRoot).ToArray(),
            Effect = new("Copy", "copied", batch.Occurrences.Count(copy => copy.Sample is null), batch.Notices.Select(n => new NodeDiagnostic(n.Destination, n.Reason, n.Skipped)).ToArray()),
            PlannedFiles = planned,
            Attributes = FileAttributesMap.Remap(input, batch.Occurrences.Select(copy => KeyValuePair.Create(copy.Source, copy.Destination))),
            RowAttributes = input.RowAttributes?.Select(batch.Occurrences.Select(copy => copy.SourceRow).ToArray()),
            PreviewOccurrences = preview ? destinations.Select(row => row.Preview).ToArray() : null,
            Placeholders = input.Placeholders is null ? null : destinations.Select(row => row.Sample).ToArray(),
            Ports = new Dictionary<string, NodeResult>
            {
                [CopiedSources] = new(sources.Select(row => row.Copy.Source).ToArray())
                {
                    HasDroppedStaleGroupMembers = input.HasDroppedStaleGroupMembers || batch.DroppedStaleSource,
                    RelatedFiles = batch.CopiedSources,
                    CopyWitnesses = batch.CapturesWitnesses ? realSources.Where(row => row.Copy.Witness is not null)
                        .ToDictionary(row => row.Copy.Source, row => row.Copy.Witness!, StringComparer.OrdinalIgnoreCase) : null,
                    RelatedPreviewOccurrences = preview ? realSources.ToDictionary(row => row.Copy.Source, row => row.Preview!, StringComparer.OrdinalIgnoreCase) : null,
                    RelatedFileRoots = realSources.ToDictionary(row => row.Copy.Source, row => row.Copy.DestinationRoot, StringComparer.OrdinalIgnoreCase),
                    PlannedRelatedSources = planned is null ? null : batch.CopiedSources.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
                    PlannedFiles = input.PlannedFiles, Attributes = input.Attributes,
                    RowAttributes = input.RowAttributes?.Select(sourceRows), FileRoots = input.SelectFileRoots(sourceRows),
                    FileOccurrences = input.SelectFileOccurrences(sourceRows), PreviewOccurrences = input.SelectPreviewOccurrences(sourceRows),
                    Placeholders = input.Placeholders is null ? null : sources.Select(row => row.Copy.Sample is { } sample
                        ? sample with { RelatedCopy = row.Copy.Destination, RelatedRoot = row.Copy.DestinationRoot,
                            RelatedEntry = row.Sample!.Entry, RelatedPreviewOccurrence = row.Preview } : null).ToArray()
                }
            }
        };
        return preview ? PreviewFileEffects.MarkDestinations(result) : result;
    }
}
