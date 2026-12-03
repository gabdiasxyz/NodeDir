using System.Security.Cryptography;

namespace NodeDir.Core;

internal static class HashFilesNode
{
    private const string Hash = "Hash";
    public const string Id = "hash-files";

    public static NodeDefinition Definition { get; } = new(Id, "Hash Files", "Attach a SHA-256 content hash to readable files",
        PortType.Files, PortType.Files, [], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Hash Files.");

        var token = context.CancellationToken;
        var output = new List<int>();
        var hashes = new Dictionary<int, IComparable>();
        var failures = new List<NodeDiagnostic>();
        for (var row = 0; row < input.Files.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            var path = input.Files[row];
            if (input.IsPlaceholderAt(row))
            {
                output.Add(row);
                if (input.IsFileVisibleAt(row))
                    failures.Add(new(path, "A Watch Folder placeholder has no file contents to hash.", Skipped: true));
                continue;
            }
            try
            {
                var preview = context.Preview;
                var key = preview is null ? path : GetPreviewFileKey(path);
                if (context.IsCurrent?.Invoke(path) == false || preview?.IsResolvedVacated(key) == true)
                    throw new IOException("The selected file was changed by an earlier node.");
                if (preview is not null && (input.PlannedFiles?.Contains(path) == true || preview.ContainsResolvedFile(key)))
                    throw new PreviewDeferredException("Hash Files needs the planned files to exist. Use Run to hash their contents.");

                using var stream = OpenContent(key, preview is not null);
                var digest = SHA256.HashDataAsync(stream, token).GetAwaiter().GetResult();
                hashes.Add(output.Count, Convert.ToHexString(digest));
                output.Add(row);
            }
            catch (Exception error) when (error is not PreviewDeferredException && FileSafety.IsFileError(error))
            {
                failures.Add(new(path, error.Message, Skipped: false));
            }
        }

        var result = input.SelectRows(output).AsSelection();
        var attributes = FileAttributeValues.Copy(input);
        attributes.Remove(Hash);
        var rowAttributes = result.RowAttributes?.Without(Hash) ?? new();
        rowAttributes.Add(Hash, hashes);
        return result with
        {
            Error = null, Warning = null, Attributes = attributes, RowAttributes = rowAttributes,
            Effect = new("Hash Files", "hashed", hashes.Count, failures), SelectionEpoch = context.FileSelectionEpoch
        };
    }

    private static FileStream OpenContent(string path, bool preview)
    {
        RejectRedirectedFile(FileSafety.ReadAttributes(path), preview);
        if (!OperatingSystem.IsWindows())
            return new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);

        // Inspect the exact no-follow handle we hash, not just the path before opening it.
        var handle = FileIdentity.OpenForRead(path);
        try
        {
            RejectRedirectedFile(File.GetAttributes(handle), preview);
            return new(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void RejectRedirectedFile(FileAttributes? attributes, bool preview)
    {
        if (attributes?.HasFlag(FileAttributes.ReparsePoint) != true)
            return;
        if (preview)
            throw new PreviewDeferredException("Hash Files cannot verify a redirected file in Preview. Use Run to check it.");
        throw new IOException("Hash Files requires an ordinary file, not a link or other reparse point.");
    }

    private static string GetPreviewFileKey(string path)
    {
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name) || !FileSafety.IsValidFilename(name))
            throw new IOException("Expected an ordinary file name.");
        if (OperatingSystem.IsWindows() && name.Contains('~'))
            throw new PreviewDeferredException("Hash Files cannot verify a possible short file name in Preview. Use Run to hash its contents.");
        try { return Path.Combine(FileEntryKeys.GetPreviewFolderKey(Path.GetDirectoryName(path)!), name); }
        catch (PreviewDeferredException error)
        {
            throw new PreviewDeferredException("Hash Files cannot verify a local file path in Preview. Use Run to hash its contents.", error);
        }
    }
}