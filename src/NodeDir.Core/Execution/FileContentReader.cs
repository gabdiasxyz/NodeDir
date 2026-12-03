namespace NodeDir.Core;

internal static class FileContentReader
{
    // Callers must skip synthetic occurrences before resolving or opening the path.
    public static FileStream Open(NodeContext context, NodeResult input, int row, string action, string operation,
        bool verifyLocalTextPath = false)
    {
        var path = input.Files[row];
        var preview = context.Preview;
        var key = verifyLocalTextPath && OperatingSystem.IsWindows()
            ? GetLocalTextFileKey(path, context.PathBase, preview is not null, action)
            : preview is null ? path : GetPreviewFileKey(path, action, operation);
        // Wired observations use the selected occurrence, not another branch's reservations.
        var useSharedOccupancy = !context.ObservesPreviewSelection;
        if (!context.IsCurrentFile(row) || (useSharedOccupancy && preview?.IsResolvedVacated(key) == true))
            throw new IOException("The selected file was changed by an earlier node.");
        if (context.HasPlannedContentChange(path, key))
            throw new PreviewDeferredException($"{action} needs the overwritten contents. Use Run to {operation} them.");
        if (preview is not null && (input.IsFilePlannedAt(row) || (useSharedOccupancy && preview.ContainsResolvedFile(key))))
            throw new PreviewDeferredException($"{action} needs the planned files to exist. Use Run to {operation} their contents.");

        RejectRedirectedFile(FileSafety.ReadAttributes(key), preview is not null, action);
        if (!OperatingSystem.IsWindows())
            return new(key, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);

        // Inspect the exact no-follow handle we read, not just the path before opening it.
        var handle = FileIdentity.OpenForRead(key);
        try
        {
            RejectRedirectedFile(File.GetAttributes(handle), preview is not null, action);
            return new(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void RejectRedirectedFile(FileAttributes? attributes, bool preview, string action)
    {
        if (attributes?.HasFlag(FileAttributes.ReparsePoint) != true)
            return;
        if (preview)
            throw new PreviewDeferredException($"{action} cannot verify a redirected file in Preview. Use Run to check it.");
        throw new IOException($"{action} requires an ordinary file, not a link or other reparse point.");
    }

    private static string GetLocalTextFileKey(string path, string pathBase, bool preview, string action)
    {
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name) || !FileSafety.IsValidFilename(name))
            throw new IOException("Expected an ordinary file name.");
        var (_, folder) = FileEntryKeys.GetLocalDestination(Path.GetDirectoryName(path)!, pathBase, preview, action,
            requireOrdinaryFolders: true);
        var key = Path.Combine(folder, name);
        if (FileEntryKeys.HasLiteralTildeEntry(key))
            return key;
        if (preview)
            throw new PreviewDeferredException($"{action} cannot verify a possible short file name in Preview. Use Run to check it.");
        throw new IOException("Expected an existing file by its ordinary name, not a short-name alias.");
    }

    private static string GetPreviewFileKey(string path, string action, string operation)
    {
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name) || !FileSafety.IsValidFilename(name))
            throw new IOException("Expected an ordinary file name.");
        if (OperatingSystem.IsWindows() && name.Contains('~'))
            throw new PreviewDeferredException($"{action} cannot verify a possible short file name in Preview. Use Run to {operation} its contents.");
        try { return Path.Combine(FileEntryKeys.GetPreviewFolderKey(Path.GetDirectoryName(path)!), name); }
        catch (PreviewDeferredException error)
        {
            throw new PreviewDeferredException($"{action} cannot verify a local file path in Preview. Use Run to {operation} its contents.", error);
        }
    }
}