namespace NodeDir.Core;

public static class FileCopy
{
    public sealed record Notice(string Destination, string Reason, bool Skipped);
    public sealed record Batch(IReadOnlyList<string> Files, IReadOnlyList<Notice> Notices)
    {
        internal List<int> SourceRows { get; init; } = [];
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
        Predicate<string>? isCurrent, string pathBase, bool captureProvenance = false, IReadOnlySet<string>? plannedSources = null)
    {
        token.ThrowIfCancellationRequested();
        var (destinationFolder, folderKey) = FileEntryKeys.GetCopyFolder(folder, pathBase, reservations is not null);
        var outputs = new List<string>();
        var sourceRows = new List<int>();
        var copiedSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var witnesses = captureProvenance && reservations is null && OperatingSystem.IsWindows()
            ? new Dictionary<string, FileIdentity.CopyWitness>(StringComparer.OrdinalIgnoreCase) : null;
        var notices = new List<Notice>();
        string? folderError = null;
        if (reservations is not null && files.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            try { ValidatePlannedFolder(folderKey, reservations); }
            catch (Exception error) when (error is not PreviewDeferredException && FileSafety.IsFileError(error)) { folderError = error.Message; }
        }
        for (var row = 0; row < files.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            var source = files[row];
            var destination = Path.Combine(destinationFolder, Path.GetFileName(source));
            try
            {
                if (folderError is not null)
                {
                    notices.Add(new(destination, folderError, Skipped: false));
                    continue;
                }
                if (isCurrent?.Invoke(source) == false || reservations?.IsVacated(source) == true)
                {
                    notices.Add(new(destination, "The selected file was already renamed by an earlier node.", Skipped: false));
                    continue;
                }
                FileIdentity.CopyWitness? witness = null;
                FileAttributes? attributes = null;
                if (reservations is not null && captureProvenance)
                {
                    var key = VerifiedSource(source);
                    if (plannedSources?.Contains(source) == true)
                        attributes = reservations.GetPlannedAttributes(key);
                    else
                    {
                        attributes = FileSafety.ReadAttributes(key);
                        if (attributes is null || (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                            throw new IOException("The source is not an ordinary file.");
                    }
                }
                if (reservations is not null ? !reservations.TryReserveUnoccupied(destination, destinationFolder, folderKey, attributes)
                    : FileSafety.ReadAttributes(destination) is not null ||
                      !TryCopyWithoutOverwrite(source, destination, destinationFolder, token, witnesses is not null, out witness))
                {
                    notices.Add(new(destination, "Destination already exists or is already planned.", Skipped: true));
                    continue;
                }
                outputs.Add(destination);
                sourceRows.Add(row);
                copiedSources[source] = destination;
                if (witness is not null)
                    witnesses![source] = witness;
            }
            catch (Exception error) when (error is not PreviewDeferredException && FileSafety.IsFileError(error))
            {
                notices.Add(new(destination, error.Message, Skipped: false));
            }
        }
        return new(outputs, notices) { CopiedSources = copiedSources, Witnesses = witnesses, SourceRows = sourceRows };
    }

    private static string VerifiedSource(string path)
    {
        var name = Path.GetFileName(path);
        if (name.Length == 0 || !FileSafety.IsValidFilename(name) || (OperatingSystem.IsWindows() && name.Contains('~')))
            throw new IOException("Expected an ordinary file name.");
        return Path.Combine(FileEntryKeys.GetPreviewFolderKey(Path.GetDirectoryName(path)!), name);
    }

    private static void ValidatePlannedFolder(string folderKey, PathReservations reservations)
    {
        for (var current = folderKey; current is not null; current = Path.GetDirectoryName(current))
        {
            var attributes = reservations.IsResolvedVacated(current) ? null : FileSafety.ReadAttributes(current);
            if (reservations.ContainsResolvedFile(current) || (attributes is { } present && !present.HasFlag(FileAttributes.Directory)))
                throw new IOException($"A file occupies the destination folder path: {current}");
            if (attributes is not null)
                return;
        }
    }

    private static bool TryCopyWithoutOverwrite(string source, string destination, string folder, CancellationToken token,
        bool captureWitness, out FileIdentity.CopyWitness? witness)
    {
        witness = null;
        if (captureWitness)
            source = VerifiedSource(source);
        using var stable = captureWitness ? FileIdentity.OpenStable(source) : null;
        var sourceWitness = stable is not null ? FileIdentity.Read(stable) : default;
        Directory.CreateDirectory(folder);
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
            return FileSafety.TryMoveWithoutOverwrite(temporary, destination);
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
    public static NodeDefinition Definition { get; } = new("copy", "Copy", "Copy selected files on Run",
        PortType.Files, PortType.Files, [new("value", "DESTINATION FOLDER", PortType.String, "", IsFolder: true)], Evaluate, HasEffects: true,
        ExtraOutputs: [new(CopiedSources, "Copied sources", PortType.Files)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file selection to Copy.");
        var value = FileEntryKeys.TrimFolderOperand(context.Value("value"));
        if (value.Length == 0)
            return new([], "Enter a destination folder.");
        var batch = FileCopy.Process(input.Files, value, context.Preview, context.CancellationToken, context.IsCurrent, context.PathBase,
            captureProvenance: true, plannedSources: input.PlannedFiles);
        var planned = context.Preview is null ? null : batch.Files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new(batch.Files)
        {
            Effect = new("Copy", "copied", batch.Files.Count, batch.Notices.Select(n => new NodeDiagnostic(n.Destination, n.Reason, n.Skipped)).ToArray()),
            PlannedFiles = planned,
            Attributes = FileAttributesMap.Remap(input, batch.CopiedSources),
            RowAttributes = input.RowAttributes?.Select(batch.SourceRows),
            Ports = new Dictionary<string, NodeResult>
            {
                [CopiedSources] = new(batch.CopiedSources.Keys.ToArray())
                {
                    RelatedFiles = batch.CopiedSources, CopyWitnesses = batch.Witnesses,
                    PlannedRelatedSources = planned is null ? null : batch.CopiedSources.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
                    PlannedFiles = input.PlannedFiles, Attributes = input.Attributes, RowAttributes = input.RowAttributes?.Select(batch.SourceRows)
                }
            }
        };
    }
}
