namespace NodeDir.Core;

public static class FileCopy
{
    public sealed record Notice(string Destination, string Reason, bool Skipped);
    public sealed record Batch(IReadOnlyList<string> Files, IReadOnlyList<Notice> Notices);

    public static Batch Plan(IReadOnlyList<string> files, string folder, PathReservations reservations, CancellationToken token,
        Predicate<string>? isCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(reservations);
        return Process(files, folder, reservations, token, isCurrent, Environment.CurrentDirectory);
    }

    public static Batch Execute(IReadOnlyList<string> files, string folder, CancellationToken token, Predicate<string>? isCurrent = null) =>
        Process(files, folder, reservations: null, token, isCurrent, Environment.CurrentDirectory);

    internal static Batch Process(IReadOnlyList<string> files, string folder, PathReservations? reservations, CancellationToken token,
        Predicate<string>? isCurrent, string pathBase)
    {
        token.ThrowIfCancellationRequested();
        var (destinationFolder, folderKey) = FileEntryKeys.GetCopyFolder(folder, pathBase, reservations is not null);
        var outputs = new List<string>();
        var notices = new List<Notice>();
        string? folderError = null;
        if (reservations is not null && files.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            try { ValidatePlannedFolder(folderKey, reservations); }
            catch (Exception error) when (error is not PreviewDeferredException && FileSafety.IsFileError(error)) { folderError = error.Message; }
        }
        foreach (var source in files)
        {
            token.ThrowIfCancellationRequested();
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
                if (reservations is not null ? !reservations.TryReserveUnoccupied(destination, destinationFolder, verifiedFolderKey: folderKey)
                    : FileSafety.ReadAttributes(destination) is not null || !TryCopyWithoutOverwrite(source, destination, destinationFolder, token))
                {
                    notices.Add(new(destination, "Destination already exists or is already planned.", Skipped: true));
                    continue;
                }
                outputs.Add(destination);
            }
            catch (Exception error) when (error is not PreviewDeferredException && FileSafety.IsFileError(error))
            {
                notices.Add(new(destination, error.Message, Skipped: false));
            }
        }
        return new(outputs, notices);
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

    private static bool TryCopyWithoutOverwrite(string source, string destination, string folder, CancellationToken token)
    {
        Directory.CreateDirectory(folder);
        var staging = Directory.CreateDirectory(Path.Combine(folder, $".nodedir-{Guid.NewGuid():N}.tmp"));
        var temporary = Path.Combine(staging.FullName, Path.GetFileName(destination));
        try
        {
            // Native copy preserves platform file metadata, including Windows alternate data streams.
            File.Copy(source, temporary, overwrite: false);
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
    public static NodeDefinition Definition { get; } = new("copy", "Copy", "Copy", "\uE8C8", "Copy selected files on Run",
        PortType.Files, PortType.Files, [new("value", "DESTINATION FOLDER", PortType.String, "", IsFolder: true)], Evaluate, HasEffects: true);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file selection to Copy.");
        var value = FileEntryKeys.TrimFolderOperand(context.Value("value"));
        if (value.Length == 0)
            return new([], "Enter a destination folder.");
        var batch = FileCopy.Process(input.Files, value, context.Preview, context.CancellationToken, context.IsCurrent, context.PathBase);
        return new(batch.Files)
        {
            Effect = new("Copy", "copied", batch.Files.Count, batch.Notices.Select(n => new NodeDiagnostic(n.Destination, n.Reason, n.Skipped)).ToArray()),
            PlannedFiles = context.Preview is null ? null : batch.Files.ToHashSet(StringComparer.OrdinalIgnoreCase)
        };
    }
}
