using System.IO.Compression;
using System.Text.Json;

namespace NodeDir.Core;

internal static class ZipNode
{
    private const string Name = "Zip";
    private static readonly NodeParameter RemoveSources = new("remove-source-files", "Remove Source Files", PortType.Boolean, "false", Optional: true);
    private static readonly NodeParameter PreservePaths = new("preserve-relative-paths", "Preserve Relative Paths", PortType.Boolean, "false", Optional: true);
    private static readonly NodeParameter Manifest = new("manifest", "MANIFEST FILENAME", PortType.String, "", Optional: true);
    private static readonly NodeParameter Workspace = new("working", "WORKING FOLDER", PortType.String, "", IsFolder: true, Optional: true);
    private const string ArchivePort = "archive";
    public static NodeDefinition Definition { get; } = new("zip", Name, "Archive files by basename or relative path. An optional JSON manifest requires an existing working folder outside the source roots.",
        PortType.Files, PortType.Files, [new("value", "ZIP PATH", PortType.String, "", IsZipPath: true), RemoveSources, PreservePaths, Manifest, Workspace],
        Evaluate, HasEffects: true, ExtraOutputs: [new(ArchivePort, "Archive", PortType.Files)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        var result = ArchiveFiles.Process(context, Name, "created", (input, rows, outputs, remove) => Pack(context, input, rows, outputs, remove));
        var count = result.Effect?.Succeeded ?? 0;
        var rows = Enumerable.Range(result.Files.Count - count, count).ToArray();
        var files = rows.Select(row => result.Files[row]).ToArray();
        var archive = new NodeResult(files, result.Error, result.Warning)
        {
            FileRoots = result.SelectFileRoots(rows), FileEpochs = result.SelectFileEpochs(rows),
            PreviewOccurrences = result.SelectPreviewOccurrences(rows),
            PlannedFiles = context.Preview is null ? null : files.ToHashSet(StringComparer.OrdinalIgnoreCase)
        };
        return result with { Ports = new Dictionary<string, NodeResult>
        {
            [ArchivePort] = context.Preview is null ? archive : PreviewFileEffects.MarkDestinations(archive)
        } };
    }

    private static void Pack(NodeContext context, NodeResult input, int[] rows, List<ArchiveFiles.Output> outputs,
        Action<ArchiveFiles.Removal> remove)
    {
        var manifest = context.Value(Manifest);
        var preserve = context.Value(PreservePaths) == "true";
        if (manifest.Length > 0 && (!ArchiveFiles.IsSafeName(manifest) || input.HasDroppedStaleGroupMembers ||
            rows.Length != input.Files.Count - Enumerable.Range(0, input.Files.Count).Count(input.IsPlaceholderAt) ||
            input.Effect?.Diagnostics.Any(diagnostic => !diagnostic.Skipped) == true))
            throw new IOException("A manifest requires an ordinary filename and a complete, current file selection.");
        if (rows.Length == 0)
            return;
        var token = context.CancellationToken;
        var removeSources = ArchiveFiles.ReadRemovalOption(context, RemoveSources);
        var (path, parent) = ArchiveFiles.FileDestination(context, context.Value("value"), Name, zip: true);
        var ancestor = ArchiveFiles.CheckFolder(parent, context.Preview);
        context.CheckWatchDestination?.Invoke(parent);
        ArchiveFiles.RequireVacantFile(path, context.Preview);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<string>(rows.Length);
        if (manifest.Length > 0)
            AddName(manifest);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var file = input.Files[row];
            var name = Path.GetFileName(file);
            if (preserve)
            {
                if (!FileSelectionPaths.TryRelativePath(input.FileRootAt(row), file, out var relative))
                    throw new IOException($"Preserve Relative Paths needs a source root containing this file: {file}");
                var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
                if (!parts.All(ArchiveFiles.IsSafeEntryComponent))
                    throw new IOException($"ZIP entry path contains an unsafe component: {relative}");
                name = string.Join('/', parts);
            }
            else if (!ArchiveFiles.IsSafeName(name))
                throw new IOException($"ZIP entry filenames must be ordinary and unique: {name}");
            AddName(name);
            entries.Add(name);
        }

        var working = FileEntryKeys.TrimFolderOperand(context.Value(Workspace));
        if (manifest.Length > 0 && working.Length == 0)
            throw new IOException("Choose an existing working folder outside the source roots to create a manifest.");
        if (working.Length > 0)
        {
            ancestor = ArchiveFiles.Destination(context, working, Name);
            if (ArchiveFiles.CheckFolder(ancestor, context.Preview) != ancestor || DebugFileJournal.IsInsideCache(ancestor))
                throw new IOException("The working folder must already exist and cannot be in the Debug cache.");
            if (OperatingSystem.IsWindows() ? !string.Equals(Path.GetPathRoot(ancestor), Path.GetPathRoot(parent), StringComparison.OrdinalIgnoreCase)
                : ancestor != parent)
                throw new IOException("The working folder must be on the ZIP destination drive (or be the ZIP destination folder outside Windows).");
            var roots = rows.Select(row => input.FileRootAt(row) ?? Path.GetDirectoryName(input.Files[row])!).Distinct(StringComparer.Ordinal);
            foreach (var root in roots)
            {
                var key = ArchiveFiles.Destination(context, root, Name);
                if (FileSelectionPaths.IsSameOrWithin(key, ancestor) || FileSelectionPaths.IsSameOrWithin(key, parent))
                    throw new IOException($"The working folder and ZIP destination must be outside the source roots: {root}");
            }
            context.CheckWatchDestination?.Invoke(ancestor);
        }

        var removals = new List<ArchiveFiles.Removal>();
        if (context.Preview is { } preview)
        {
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                using var source = ArchiveFiles.OpenSource(context, input, row, Name, allowLiteralTildes: preserve);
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
                for (var index = 0; index < rows.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var row = rows[index];
                    using var source = ArchiveFiles.OpenSource(context, input, row, Name, allowLiteralTildes: preserve);
                    var entry = archive.CreateEntry(entries[index]);
                    entry.LastWriteTime = DosModificationTime(File.GetLastWriteTime(source.SafeFileHandle));
                    using var destination = entry.Open();
                    source.CopyToAsync(destination, token).GetAwaiter().GetResult();
                    if (removeSources)
                        removals.Add(ArchiveFiles.CaptureSource(context, row, source));
                }
                if (manifest.Length > 0)
                {
                    using var inventory = archive.CreateEntry(manifest).Open();
                    JsonSerializer.SerializeAsync(inventory, entries, cancellationToken: token).GetAwaiter().GetResult();
                }
            }
            using var published = stage.Publish(staged, path, parent, outputs, removeSources, token);
            removals.ForEach(remove);
        }

        void AddName(string name)
        {
            if (directories.Contains(name) || !names.Add(name))
                throw new IOException(!preserve && manifest.Length == 0 ? $"ZIP entry filenames must be ordinary and unique: {name}"
                    : $"ZIP entry paths and the manifest must be unique: {name}");
            for (var index = name.IndexOf('/'); index >= 0; index = name.IndexOf('/', index + 1))
            {
                var prefix = name[..index];
                if (names.Contains(prefix))
                    throw new IOException($"A ZIP file entry conflicts with a directory path: {prefix}");
                directories.Add(prefix);
            }
        }
    }

    private static DateTimeOffset DosModificationTime(DateTime localTime)
    {
        // ZIP's DOS fields store local wall time with no offset. Clamp to the encodable range
        // and round down to an even second (including any fractional seconds).
        var ticks = Math.Clamp(localTime.Ticks,
            new DateTime(1980, 1, 1).Ticks, new DateTime(2107, 12, 31, 23, 59, 58).Ticks);
        const long resolution = 2 * TimeSpan.TicksPerSecond;
        return new DateTime(ticks - ticks % resolution, DateTimeKind.Local);
    }
}
