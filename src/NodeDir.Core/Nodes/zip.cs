using System.IO.Compression;

namespace NodeDir.Core;

internal static class ZipNode
{
    private const string Name = "Zip";
    private static readonly NodeParameter RemoveSources = new("remove-source-files", "Remove Source Files", PortType.Boolean, "false", Optional: true);
    public static NodeDefinition Definition { get; } = new("zip", Name, "Archive selected files by filename in a ZIP; optionally remove them after publication",
        PortType.Files, PortType.Files, [new("value", "ZIP PATH", PortType.String, "", IsZipPath: true), RemoveSources], Evaluate, HasEffects: true);

    private static NodeResult Evaluate(NodeContext context) => ArchiveFiles.Process(context, Name, "created", (input, rows, outputs, remove) =>
    {
        if (rows.Length == 0)
            return;
        var token = context.CancellationToken;
        var removeSources = ArchiveFiles.ReadRemovalOption(context, RemoveSources);
        var operand = FileEntryKeys.TrimFolderOperand(context.Value("value"));
        var file = Path.GetFileName(operand);
        if (!ArchiveFiles.IsSafeName(file) || !ArchiveFiles.IsZip(file))
            throw new IOException("Enter an ordinary file path ending in .zip.");
        var parent = ArchiveFiles.Destination(context, Path.GetDirectoryName(operand) is { Length: > 0 } folder ? folder : ".", Name);
        var path = Path.Combine(parent, file);
        var ancestor = ArchiveFiles.CheckFolder(parent, context.Preview);
        context.CheckWatchDestination?.Invoke(parent);
        ArchiveFiles.RequireVacantFile(path, context.Preview);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var name = Path.GetFileName(input.Files[row]);
            if (!ArchiveFiles.IsSafeName(name) || !names.Add(name))
                throw new IOException($"ZIP entry filenames must be ordinary and unique: {name}");
        }

        var removals = new List<ArchiveFiles.Removal>();
        if (context.Preview is { } preview)
        {
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                using var source = ArchiveFiles.OpenSource(context, input, row, Name);
                if (removeSources)
                    removals.Add(ArchiveFiles.CaptureSource(context, row, source));
            }
            token.ThrowIfCancellationRequested();
            ArchiveFiles.ReserveFile(preview, path);
            outputs.Add(new(path, parent));
            removals.ForEach(remove);
        }
        else
        {
            token.ThrowIfCancellationRequested();
            using var stage = new ArchiveFiles.Staging(ancestor);
            string staged;
            using (var fileStream = stage.Create(out staged))
            {
                using var archive = new ZipArchive(fileStream, ZipArchiveMode.Create);
                foreach (var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    using var source = ArchiveFiles.OpenSource(context, input, row, Name);
                    using var entry = archive.CreateEntry(Path.GetFileName(input.Files[row])).Open();
                    source.CopyToAsync(entry, token).GetAwaiter().GetResult();
                    if (removeSources)
                        removals.Add(ArchiveFiles.CaptureSource(context, row, source));
                }
            }
            using var published = stage.Publish(staged, path, parent, outputs, removeSources, token);
            removals.ForEach(remove);
        }
    });
}
