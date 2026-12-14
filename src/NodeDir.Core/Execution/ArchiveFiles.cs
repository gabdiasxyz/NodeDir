using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NodeDir.Core;

internal static class ArchiveFiles
{
    internal sealed record Output(string Path, string Root);
    internal sealed record Removal(int Row, FileIdentity.Witness? Witness);

    public static NodeResult Process(NodeContext context, string name, string verb,
        Action<NodeResult, int[], List<Output>, Action<Removal>> process)
    {
        if (context.Input is not { } input)
            return new([], $"Connect a file selection to {name}.");
        var rows = context.ReadFileRows();
        var realRows = rows.Where(row => !input.IsPlaceholderAt(row)).ToArray();
        var created = new List<Output>();
        var diagnostics = new List<NodeDiagnostic>();
        if (rows.Length != input.Files.Count)
            diagnostics.Add(new(name, "Some selected files were already changed by an earlier node.", Skipped: false));
        var removed = new List<int>();
        try { process(input, realRows, created, Remove); }
        catch (Exception error) when (error is not PreviewDeferredException && (FileSafety.IsFileError(error) || error is InvalidDataException))
        {
            diagnostics.Add(new(name, error.GetBaseException().Message, Skipped: false));
        }

        var preview = context.Preview is not null;
        var removedPaths = removed.Select(row => input.Files[row]).ToArray();
        if (removed.Count > 0)
        {
            var removedNames = removedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            rows = rows.Where(row => input.IsPlaceholderAt(row) || !removedNames.Contains(input.Files[row])).ToArray();
        }
        var sourceIndices = rows.Concat(Enumerable.Repeat(-1, created.Count)).ToArray();
        var result = new NodeResult([.. rows.Select(row => input.Files[row]), .. created.Select(file => file.Path)])
        {
            Effect = new(name, verb, created.Count, diagnostics),
            FileRoots = [.. input.SelectFileRoots(rows) ?? new string?[rows.Length], .. created.Select(file => file.Root)],
            FileEpochs = [.. rows.Select(row => input.FileEpochAt(row, context.FileSelectionEpoch)), .. Enumerable.Repeat(context.CurrentEpoch, created.Count)],
            Attributes = FileAttributesMap.Remap(input, rows.Select(row => KeyValuePair.Create(input.Files[row], input.Files[row]))),
            InvalidatedPaths = removedPaths,
            PlannedRemovals = preview ? removedPaths : [],
            PreviewRemovalOccurrences = preview ? input.SelectPreviewOccurrences(removed) : null,
            PlannedRemovalAttributes = preview ? removed.Select(row => (IReadOnlyList<KeyValuePair<string, string>>)input.AttributesAt(row).ToArray()).ToArray() : [],
            RowAttributes = input.RowAttributes?.Select(sourceIndices),
            FileOccurrences = input.SelectFileOccurrences(sourceIndices),
            PreviewOccurrences = input.SelectPreviewOccurrences(sourceIndices),
            Placeholders = input.SelectPlaceholders(sourceIndices),
            RelatedFiles = input.RelatedFiles, RelatedFileRoots = input.RelatedFileRoots, CopyWitnesses = input.CopyWitnesses,
            RelatedEpoch = input.RelatedEpoch, RelatedSourceEpochs = input.RelatedSourceEpochs,
            RelatedPreviewOccurrences = input.RelatedPreviewOccurrences, PlannedRelatedSources = input.PlannedRelatedSources,
            PlannedFiles = preview ? (input.PlannedFiles ?? Enumerable.Empty<string>()).Concat(created.Select(file => file.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase) : null
        };
        // Only newly created paths are marked. The original occurrences are still actionable.
        return preview ? PreviewFileEffects.Mark(result, [.. new PreviewFileEffect[rows.Length],
            .. Enumerable.Repeat(PreviewFileEffect.Destination, created.Count)]) : result;

        void Remove(Removal removal)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var file = input.Files[removal.Row];
            try
            {
                RemoveSource(context, input, removal, name);
                removed.Add(removal.Row);
            }
            catch (Exception error) when (FileSafety.IsFileError(error))
            {
                diagnostics.Add(new(file, error.GetBaseException().Message, Skipped: false));
            }
        }
    }

    public static string Destination(NodeContext context, string folder, string operation) =>
        FileEntryKeys.GetLocalDestination(folder, context.PathBase, context.Preview is not null, operation,
            requireOrdinaryFolders: true, allowMissingFolders: true).FolderKey;

    public static (string Path, string Parent) FileDestination(NodeContext context, string operand, string operation, bool zip = false)
    {
        operand = FileEntryKeys.TrimFolderOperand(operand);
        var name = Path.GetFileName(operand);
        if (!IsSafeName(name) || zip && !IsZip(name) || Path.IsPathRooted(operand) && !Path.IsPathFullyQualified(operand))
            throw new IOException(zip ? "Enter an ordinary file path ending in .zip." : "Enter an ordinary destination file path.");
        var parent = Destination(context, Path.GetDirectoryName(operand) is { Length: > 0 } folder ? folder : ".", operation);
        return (Path.Combine(parent, name), parent);
    }

    public static bool IsZip(string path) => Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase);

    // Member syntax is lexical; filesystem checks verify the stored spelling of existing tilde entries.
    internal static bool IsSafeMemberName(string name) => name.Length is > 0 and <= 255 && FileSafety.IsValidFilename(name) &&
        name.IndexOfAny(['/', '\\', ':']) < 0;

    public static bool IsSafeName(string name) => IsSafeMemberName(name) && (!OperatingSystem.IsWindows() || !name.Contains('~'));

    public static void RequireVacantFile(string path, PathReservations? preview)
    {
        if (preview?.ContainsResolvedFile(path) == true || preview?.IsPlannedFolder(path) == true ||
            (preview?.IsResolvedVacated(path) != true && FileSafety.ReadAttributes(path) is not null))
            throw new IOException($"Destination already exists or is already planned: {path}");
    }

    public static void ReserveFile(PathReservations preview, string path, bool allowLiteralTildes = false)
    {
        var folder = Path.GetDirectoryName(path)!;
        if (!preview.TryReserveUnoccupied(path, folder, folder, FileAttributes.Normal, allowLiteralTildes))
            throw new IOException($"Destination already exists or is already planned: {path}");
    }

    public static bool ReadRemovalOption(NodeContext context, NodeParameter option)
    {
        if (context.Value(option) != "true")
            return false;
        if (!OperatingSystem.IsWindows())
            throw new IOException($"{option.Label} requires verified file identity, which is supported only on Windows. Turn off this option to preserve the originals.");
        return true;
    }

    public static Removal CaptureSource(NodeContext context, int row, FileStream source) =>
        new(row, context.Preview is null ? FileIdentity.Read(source.SafeFileHandle) : null);

    private static void RemoveSource(NodeContext context, NodeResult input, Removal removal, string action)
    {
        var path = input.Files[removal.Row];
        var folder = Path.GetDirectoryName(path)!;
        var (_, key) = FileEntryKeys.GetLocalDestination(folder, context.PathBase, context.Preview is not null,
            action, requireOrdinaryFolders: true);
        // Archive transforms are not Move: protect watched input folders as for direct Remove.
        context.CheckWatchDestination?.Invoke(key);
        using var parent = new DirectoryScope(key, create: false);
        var physical = Path.Combine(key, Path.GetFileName(path));
        var attributes = FileEntryKeys.ReadLiteralFileAttributes(physical) ?? throw new FileNotFoundException("The selected file no longer exists.");
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReadOnly | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("Remove requires a writable ordinary file, not a directory or link.");
        using var source = FileIdentity.OpenStable(physical, delete: true);
        FileIdentity.RequireOnlyDefaultStream(source);
        if (context.Preview is { } preview)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            preview.VacateResolvedFile(physical);
            return;
        }
        const string changed = "The selected file changed after reading; it was not removed.";
        if (!OperatingSystem.IsWindows() || removal.Witness is not { } witness)
            throw new IOException("The selected file has no verified identity; it was not removed.");
        if (FileIdentity.Read(source, allowReadOnly: false) != witness)
            throw new IOException(changed);
        context.CancellationToken.ThrowIfCancellationRequested();
        FileIdentity.Delete(source);
    }

    public static string CheckFolder(string folder, PathReservations? preview)
    {
        var existing = Path.GetPathRoot(folder)!;
        foreach (var path in DirectoryChain(folder))
        {
            var attributes = preview?.IsResolvedVacated(path) == true ? null : FileEntryKeys.ReadLiteralFileAttributes(path);
            if (preview?.ContainsResolvedFile(path) == true ||
                (attributes is { } present && (present & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory))
                throw new IOException($"Expected an ordinary destination folder: {path}");
            if (attributes is not null)
                existing = path;
        }
        return existing;
    }

    private static Stack<string> DirectoryChain(string folder)
    {
        var chain = new Stack<string>();
        for (var path = folder; path is not null; path = Path.GetDirectoryName(path))
            chain.Push(path);
        return chain;
    }

    // Pin the path on Windows during foreign-file reads and publication. Check each immediate
    // child only after its parent is verified, so nested links are never traversed intentionally.
    internal sealed class DirectoryScope : IDisposable
    {
        private readonly List<Microsoft.Win32.SafeHandles.SafeFileHandle> _handles = [];

        public DirectoryScope(string folder, bool create)
        {
            try
            {
                foreach (var path in DirectoryChain(folder))
                {
                    // Recheck stored names during publication, including newly created folders.
                    var attributes = FileEntryKeys.ReadLiteralFileAttributes(path);
                    if (attributes is null && create)
                    {
                        Directory.CreateDirectory(path);
                        attributes = FileEntryKeys.ReadLiteralFileAttributes(path);
                    }
                    if (attributes is not { } present ||
                        (present & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                        throw new IOException($"Expected an ordinary folder: {path}");
                    if (OperatingSystem.IsWindows())
                    {
                        var handle = FileIdentity.OpenDebugDirectory(path);
                        _handles.Add(handle);
                        _ = FileIdentity.ReadDirectory(handle);
                    }
                }
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            for (var i = _handles.Count - 1; i >= 0; i--)
                _handles[i].Dispose();
        }
    }

    internal sealed class Staging : IDisposable
    {
        private readonly string _folder;
        private readonly DirectoryScope _parent;
        private readonly SafeFileHandle? _directory;
        private readonly Dictionary<string, FileIdentity.Witness?> _files = new(StringComparer.Ordinal);
        private int _nextFile;

        public Staging(string existingParent)
        {
            _parent = new(existingParent, create: false);
            _folder = Path.Combine(existingParent, $".nodedir-{Guid.NewGuid():N}.tmp");
            try
            {
                // Create exclusively; Directory.CreateDirectory can adopt an existing folder.
                if (OperatingSystem.IsWindows())
                {
                    if (!CreateWindowsDirectory(@"\\?\" + _folder, IntPtr.Zero))
                        throw new IOException($"Could not create ZIP staging folder: {_folder}", new Win32Exception());
                    _directory = FileIdentity.OpenDebugDirectory(_folder, delete: true);
                    _ = FileIdentity.ReadDirectory(_directory);
                }
                else if (CreateUnixDirectory(_folder, 0x1c0) != 0) // 0700: owner only.
                    throw new IOException($"Could not create ZIP staging folder: {_folder}", new Win32Exception());
            }
            catch { _directory?.Dispose(); _parent.Dispose(); throw; }
        }

        public FileStream Create(out string path)
        {
            path = Path.Combine(_folder, $"{_nextFile++}.tmp");
            var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                _files.Add(path, OperatingSystem.IsWindows() ? FileIdentity.Read(file.SafeFileHandle) : null);
                return file;
            }
            catch { file.Dispose(); throw; }
        }

        public SafeFileHandle? Publish(string staged, string path, string root, List<Output> outputs, bool protect,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var created = _files[staged];
            FileIdentity.Witness? witness = null;
            if (created is { } expected)
            {
                using var pending = FileIdentity.OpenStable(staged);
                var current = FileIdentity.Read(pending);
                if (!SameEntry(expected, current))
                    throw new IOException($"The staged file changed before publication: {staged}");
                if (protect)
                    witness = current;
            }
            using var parent = new DirectoryScope(Path.GetDirectoryName(path)!, create: true);
            token.ThrowIfCancellationRequested();
            if (!FileSafety.TryMoveWithoutOverwrite(staged, path))
                throw new IOException($"Destination already exists: {path}");
            // Ownership of the old staging name ends at the move, even if verification fails.
            _files.Remove(staged);
            outputs.Add(new(path, root));
            if (witness is null)
                return null;
            var published = FileIdentity.OpenStable(path);
            try
            {
                if (FileIdentity.Read(published) != witness)
                    throw new IOException($"The published file changed; the source was not removed: {path}");
                return published;
            }
            catch { published.Dispose(); throw; }
        }

        public void Dispose()
        {
            try
            {
                foreach (var (path, created) in _files)
                    Clean(() => DeletePending(path, created));
                if (_directory is not null)
                    Clean(() => FileIdentity.Delete(_directory));
                else
                    Clean(() => Directory.Delete(_folder)); // Never delete untracked entries recursively.
            }
            finally { _directory?.Dispose(); _parent.Dispose(); }
        }

        private static void DeletePending(string path, FileIdentity.Witness? created)
        {
            if (created is not { } expected)
            {
                File.Delete(path);
                return;
            }
            if (FileSafety.ReadAttributes(path) is null)
                return;
            using var file = FileIdentity.OpenStable(path, delete: true);
            if (!SameEntry(expected, FileIdentity.Read(file)))
                throw new IOException($"The staged file was replaced: {path}");
            FileIdentity.Delete(file);
        }

        private static bool SameEntry(FileIdentity.Witness a, FileIdentity.Witness b) =>
            a.Volume == b.Volume && a.IndexHigh == b.IndexHigh && a.IndexLow == b.IndexLow;

        private void Clean(Action action)
        {
            try { action(); }
            catch (Exception error) when (FileSafety.IsFileError(error))
            {
                System.Diagnostics.Trace.TraceWarning("NodeDir could not clean up {0}: {1}", _folder, error.Message);
            }
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateWindowsDirectory(string path, IntPtr security);

        [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
        private static extern int CreateUnixDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
    }

    public static FileStream OpenSource(NodeContext context, NodeResult input, int row, string name, bool relativeMember = false)
    {
        var path = input.Files[row];
        // Planned files may have a parent directory that does not exist yet.
        if (context.Preview is not null && input.IsFilePlannedAt(row))
            throw new PreviewDeferredException($"{name} needs the planned files to exist. Use Run to read their contents.");
        var leaf = Path.GetFileName(path);
        if (!context.IsCurrentFile(row) || !(relativeMember ? IsSafeMemberName(leaf) : IsSafeName(leaf)))
            throw new IOException($"Expected an ordinary current file: {path}");
        var (_, key) = FileEntryKeys.GetLocalDestination(Path.GetDirectoryName(path)!, context.PathBase,
            context.Preview is not null, name, requireOrdinaryFolders: true);
        using var parent = new DirectoryScope(key, create: false);
        var physical = Path.Combine(key, leaf);
        if (FileEntryKeys.ReadLiteralFileAttributes(physical) is not { } attributes ||
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException($"Expected an ordinary file: {path}");
        return FileContentReader.Open(context, input, row, name, "read", verifyLocalTextPath: true);
    }
}
