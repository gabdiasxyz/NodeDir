using System.IO.Compression;

namespace NodeDir.Core;

internal static class UnzipNode
{
    private const string Name = "Unzip";
    private static readonly NodeParameter RemoveArchive = new("remove-archive", "Remove Archive", PortType.Boolean, "false", Optional: true);
    private sealed record ArchiveBatch(List<(string Path, string? Staged)> Files, List<string> Folders, ArchiveFiles.Removal? Removal);

    public static NodeDefinition Definition { get; } = new("unzip", Name, "Extract selected ZIP archives to a folder; optionally remove each fully extracted archive",
        PortType.Files, PortType.Files, [new("value", "EXTRACTION FOLDER", PortType.String, "", IsFolder: true), RemoveArchive], Evaluate, HasEffects: true);

    private static NodeResult Evaluate(NodeContext context) => ArchiveFiles.Process(context, Name, "extracted", (input, rows, outputs, remove) =>
    {
        var archives = rows.Where(row => ArchiveFiles.IsZip(input.Files[row])).ToArray();
        if (archives.Length == 0)
            return;
        var token = context.CancellationToken;
        var removeArchive = ArchiveFiles.ReadRemovalOption(context, RemoveArchive);
        var operand = FileEntryKeys.TrimFolderOperand(context.Value("value"));
        if (operand.Length == 0)
            throw new IOException("Enter an extraction folder.");
        var root = ArchiveFiles.Destination(context, operand, Name);
        var preview = context.Preview?.Snapshot();
        var ancestor = ArchiveFiles.CheckFolder(root, preview);
        var members = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var batches = new List<ArchiveBatch>();
        ArchiveFiles.Staging? stage = null;
        try
        {
            foreach (var row in archives)
            {
                token.ThrowIfCancellationRequested();
                using var source = ArchiveFiles.OpenSource(context, input, row, Name);
                using var archive = new ZipArchive(source, ZipArchiveMode.Read);
                var batch = new ArchiveBatch([], [], removeArchive ? ArchiveFiles.CaptureSource(context, row, source) : null);
                batches.Add(batch);
                foreach (var entry in archive.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    var (parts, directory) = ReadName(entry);
                    if (preview is not null || directory)
                        Extract(entry, Stream.Null, token);
                    var parent = root;
                    foreach (var segment in parts.AsSpan(0, parts.Length - 1))
                    {
                        parent = Path.Combine(parent, segment);
                        AddFolder(parent, batch);
                    }
                    var target = Path.Combine(parent, parts[^1]);
                    if (directory)
                    {
                        AddFolder(target, batch);
                        continue;
                    }
                    if (!members.TryAdd(target, false))
                        throw new IOException($"ZIP entries have conflicting destinations: {target}");
                    context.CheckWatchDestination?.Invoke(parent);
                    ArchiveFiles.RequireVacantFile(target, preview);
                    string? staged = null;
                    if (preview is not null)
                        ArchiveFiles.ReserveFile(preview, target, allowLiteralTildes: true);
                    else
                    {
                        stage ??= new(ancestor);
                        using var output = stage.Create(out staged);
                        Extract(entry, output, token);
                        // Flush the payload before setting metadata on the staged file itself.
                        output.Flush();
                        File.SetLastWriteTimeUtc(output.SafeFileHandle, entry.LastWriteTime.UtcDateTime);
                    }
                    batch.Files.Add((target, staged));
                }
            }
            token.ThrowIfCancellationRequested();
            if (preview is not null)
            {
                context.Preview!.UseSnapshot(preview);
                foreach (var batch in batches)
                {
                    token.ThrowIfCancellationRequested();
                    outputs.AddRange(batch.Files.Select(file => new ArchiveFiles.Output(file.Path, root)));
                    if (batch.Removal is { } removal)
                        remove(removal);
                }
                return;
            }
            // No publication until every payload is completely written and checked. A late
            // competing writer can still claim a destination; only report successful moves.
            foreach (var batch in batches)
            {
                token.ThrowIfCancellationRequested();
                foreach (var folder in batch.Folders)
                {
                    token.ThrowIfCancellationRequested();
                    using var directory = new ArchiveFiles.DirectoryScope(folder, create: true);
                }
                var holds = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
                try
                {
                    foreach (var (path, staged) in batch.Files)
                        if (stage!.Publish(staged!, path, root, outputs, removeArchive, token) is { } hold)
                            holds.Add(hold);
                    if (batch.Removal is { } removal)
                        remove(removal);
                }
                finally
                {
                    foreach (var hold in holds)
                        hold.Dispose();
                }
            }
        }
        finally { stage?.Dispose(); }

        void AddFolder(string folder, ArchiveBatch batch)
        {
            if (members.TryGetValue(folder, out var directory))
            {
                if (!directory)
                    throw new IOException($"ZIP entries have conflicting destinations: {folder}");
                return;
            }
            ArchiveFiles.CheckFolder(folder, preview);
            preview?.PlanFolder(folder);
            members.Add(folder, true);
            batch.Folders.Add(folder);
        }
    });

    private static (string[] Parts, bool Directory) ReadName(ZipArchiveEntry entry)
    {
        var name = entry.FullName.Replace('\\', '/');
        var directory = name.EndsWith('/');
        var unixType = (entry.ExternalAttributes >> 16) & 0xf000;
        var dosAttributes = (FileAttributes)(entry.ExternalAttributes & 0xffff);
        if (unixType != 0 && unixType != (directory ? 0x4000 : 0x8000) ||
            (dosAttributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            !directory && dosAttributes.HasFlag(FileAttributes.Directory) || directory && entry.Length != 0)
            throw new IOException($"ZIP entry is not an ordinary file or folder: {entry.FullName}");
        var parts = (directory ? name[..^1] : name).Split('/');
        if (parts.Any(part => !ArchiveFiles.IsSafeMemberName(part)))
            throw new IOException($"ZIP entry has an unsafe path: {entry.FullName}");
        return (parts, directory);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(index =>
    {
        var crc = (uint)index;
        for (var bit = 0; bit < 8; bit++)
            crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0);
        return crc;
    }).ToArray();

    private static void Extract(ZipArchiveEntry entry, Stream output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = entry.Open();
        var buffer = new byte[64 * 1024];
        var remaining = entry.Length;
        var crc = uint.MaxValue;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = stream.Read(buffer);
            token.ThrowIfCancellationRequested();
            if (count == 0)
                break;
            remaining -= count;
            if (remaining < 0)
                throw new InvalidDataException($"ZIP entry exceeded its declared length: {entry.FullName}");
            foreach (var value in buffer.AsSpan(0, count))
                crc = (crc >> 8) ^ CrcTable[(crc ^ value) & 255];
            output.Write(buffer, 0, count);
        }
        if (remaining != 0 || ~crc != entry.Crc32)
            throw new InvalidDataException($"ZIP entry failed its length or CRC check: {entry.FullName}");
    }
}
