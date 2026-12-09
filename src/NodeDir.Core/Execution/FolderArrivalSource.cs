using System.ComponentModel;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace NodeDir.Core;

// Optional initial batch per folder; after that only notifications schedule work.
internal sealed class FolderArrivalSource : IDisposable
{
    internal sealed record Folder(int Node, string Display, string Key, bool NewFilesOnly, bool ProcessExistingFiles, bool WatchFileChanges);
    private enum ChangeKind { Created, Modified, Renamed, Deleted }
    private readonly record struct Change(PendingFolder State, ChangeKind Kind, string Path, string? OldPath = null);
    private readonly record struct FileStamp(long Size, DateTime Modified, FileIdentity.Witness? Identity = null, long ChangeTime = 0);
    private readonly record struct SelectionEntry(string Path, FileStamp? Stamp);

    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(250);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Channel<Change> _changes = Channel.CreateBounded<Change>(new BoundedChannelOptions(8192) { SingleReader = true });
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly List<PendingFolder> _folders = [];
    private IOException? _failure;
    private int _disposed;

    private sealed class PendingFolder(Folder folder, FileIdentity.DirectoryId? identity)
    {
        public Folder Folder { get; } = folder;
        public FileIdentity.DirectoryId? Identity { get; } = identity;
        public bool InitialPending { get; set; } = !folder.NewFilesOnly || folder.ProcessExistingFiles;
        public HashSet<string> Arrivals { get; } = new(PathComparer);
        public HashSet<string> Modifications { get; } = new(PathComparer);
        public Dictionary<string, FileStamp> Delivered { get; } = new(PathComparer);
        public Dictionary<string, FileStamp> Publications { get; } = new(PathComparer);
        public bool HasPendingWork => InitialPending || Arrivals.Count > 0 || Modifications.Count > 0;
        public long Version { get; set; }
        public SelectionEntry[]? Previous { get; set; }
    }

    public FolderArrivalSource(IEnumerable<Folder> folders, Action? onFolderChanged)
    {
        try
        {
            foreach (var folder in folders)
            {
                var state = new PendingFolder(folder, OperatingSystem.IsWindows() ? FileIdentity.ReadDirectory(folder.Key) : null);
                _folders.Add(state);
                WatchParent(folder);
                // Keep execution notifications separate from richer Preview invalidation.
                var filters = NotifyFilters.FileName | NotifyFilters.DirectoryName;
                if (folder.WatchFileChanges) filters |= NotifyFilters.LastWrite | NotifyFilters.Size;
                var watcher = CreateWatcher(folder.Key, folder, filters);
                if (folder.WatchFileChanges)
                    watcher.Changed += (_, e) => Record(new(state, ChangeKind.Modified, e.FullPath));
                watcher.Created += (_, e) => Record(new(state, ChangeKind.Created, e.FullPath));
                watcher.Deleted += (_, e) => Record(new(state, ChangeKind.Deleted, e.FullPath));
                watcher.Renamed += (_, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Name))
                        Record(new(state, ChangeKind.Renamed, e.FullPath, string.IsNullOrEmpty(e.OldName) ? null : e.OldFullPath));
                    else if (!string.IsNullOrEmpty(e.OldName))
                        Record(new(state, ChangeKind.Deleted, e.OldFullPath));
                };
                // Preview invalidation is independent of whether a notification can trigger effects.
                if (onFolderChanged is not null)
                {
                    var previewWatcher = folder.WatchFileChanges ? CreateWatcher(folder.Key, folder, filters) : watcher;
                    previewWatcher.NotifyFilter |= NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes | NotifyFilters.CreationTime;
                    previewWatcher.Created += (_, _) => onFolderChanged();
                    previewWatcher.Renamed += (_, _) => onFolderChanged();
                    previewWatcher.Deleted += (_, _) => onFolderChanged();
                    previewWatcher.Changed += (_, _) => onFolderChanged();
                    if (!ReferenceEquals(previewWatcher, watcher)) previewWatcher.EnableRaisingEvents = true;
                }
                watcher.EnableRaisingEvents = true;
                CheckLocation(state);
                ThrowIfStopped(CancellationToken.None);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal bool PublishStagedFile(string source, string destination)
    {
        var parent = Path.GetDirectoryName(destination);
        var state = _folders.Find(state => PathComparer.Equals(state.Folder.Key, parent));
        if (state is null)
            return FileSafety.TryMoveWithoutOverwrite(source, destination);

        CheckLocation(state);
        // Stamp the same open file after the rename changes its metadata. Keep writers
        // out until then, and never adopt an independent replacement at the destination.
        if (OperatingSystem.IsWindows())
        {
            using var handle = FileIdentity.OpenForRead(source, shareDelete: true);
            if (!IsOrdinary(File.GetAttributes(handle)))
                throw new IOException("Run Tool staged output is not ready for publication.");
            if (!FileSafety.TryMoveWithoutOverwrite(source, destination))
                return false;
            state.Publications[destination] = Stamp(handle);
            return true;
        }

        var stamp = Probe(source) ?? throw new IOException("Run Tool staged output is not ready for publication.");
        if (!FileSafety.TryMoveWithoutOverwrite(source, destination))
            return false;
        state.Publications[destination] = stamp;
        return true;
    }

    private FileSystemWatcher CreateWatcher(string path, Folder folder, NotifyFilters filters)
    {
        var watcher = new FileSystemWatcher(path) { NotifyFilter = filters };
        _watchers.Add(watcher);
        watcher.Error += (_, e) => Stop(new IOException(
            $"Watch Folder lost notifications for {folder.Display}. Restart the watcher.", e.GetException()));
        return watcher;
    }

    private void WatchParent(Folder folder)
    {
        // A filesystem root has no replaceable name in a parent; keep its content watcher.
        if (Path.GetDirectoryName(folder.Key) is not { } parent)
            return;
        var watcher = CreateWatcher(parent, folder, NotifyFilters.DirectoryName);
        var name = Path.GetFileName(folder.Key);
        watcher.Created += (_, e) => CheckName(e.Name);
        watcher.Deleted += (_, e) => CheckName(e.Name);
        watcher.Renamed += (_, e) => { CheckName(e.OldName); CheckName(e.Name); };
        watcher.EnableRaisingEvents = true;

        void CheckName(string? changed)
        {
            if (PathComparer.Equals(name, changed))
                Stop(LocationChanged(folder));
        }
    }

    private static IOException LocationChanged(Folder folder, Exception? inner = null) =>
        new($"Watch Folder location changed: {folder.Display}. Restart the watcher.", inner);

    private static void CheckLocation(PendingFolder state)
    {
        var folder = state.Folder;
        bool unchanged;
        try
        {
            // Display is absolute; re-resolve it in case a configured alias changed.
            var (_, key) = WatchFolderNode.ResolveFolder(folder.Display, folder.Key, preview: false);
            unchanged = PathComparer.Equals(key, folder.Key) &&
                (state.Identity is null || FileIdentity.ReadDirectory(folder.Key) == state.Identity);
        }
        catch (Exception error) when (FileSafety.IsFileError(error))
        {
            throw LocationChanged(folder, error);
        }
        if (!unchanged)
            throw LocationChanged(folder);
    }

    private void Record(Change change)
    {
        if (!_changes.Writer.TryWrite(change))
            Stop(new IOException($"Watch Folder received too many notifications for {change.State.Folder.Display}. Restart the watcher."));
    }

    private void Stop(IOException error)
    {
        Interlocked.CompareExchange(ref _failure, error, null);
        _changes.Writer.TryComplete();
    }

    private void ThrowIfStopped(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _failure) is { } failure)
            throw failure;
    }

    public async Task<(Folder Folder, string[] Files)> NextAsync(CancellationToken token)
    {
        while (true)
        {
            Drain(token);
            if (!_folders.Any(state => state.HasPendingWork))
            {
                if (await _changes.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                    continue;
                ThrowIfStopped(token);
                throw new IOException("Watch Folder stopped receiving notifications.");
            }

            await Task.Delay(Quiet, token).ConfigureAwait(false);
            Drain(token);
            // Return one selection at a time so it does not sit through another graph run.
            foreach (var state in _folders)
            {
                if (!state.HasPendingWork)
                    continue;
                var version = state.Version;
                var snapshot = Capture(state, token);
                var stable = snapshot is not null && state.Previous is { } previous && snapshot.SequenceEqual(previous);
                var run = stable && (state.InitialPending || snapshot is { Length: > 0 });
                if (run)
                    CheckLocation(state);
                Drain(token);
                if (version != state.Version)
                    continue; // This folder changed during capture; discard this sample.
                state.Previous = snapshot;
                if (!stable)
                    continue;
                // Arrivals observed while the initial selection settles are already in that
                // selection. Consume them here; later notifications schedule a fresh batch.
                state.InitialPending = false;
                state.Arrivals.Clear();
                state.Modifications.Clear();
                state.Previous = null;
                if (run)
                {
                    if (state.Folder.WatchFileChanges)
                        foreach (var entry in snapshot!)
                            if (entry.Stamp is { } stamp) state.Delivered[entry.Path] = stamp;
                    return (state.Folder, snapshot!.Select(entry => entry.Path).ToArray());
                }
            }
        }
    }

    private void Drain(CancellationToken token)
    {
        ThrowIfStopped(token);
        while (_changes.Reader.TryRead(out var change))
        {
            ThrowIfStopped(token);
            var state = change.State;
            switch (change.Kind)
            {
                case ChangeKind.Created:
                    state.Arrivals.Add(change.Path);
                    break;
                case ChangeKind.Modified:
                    state.Modifications.Add(change.Path);
                    break;
                case ChangeKind.Renamed:
                    // A rename within the folder only carries forward an existing trigger.
                    // Move-in is normally Created, or a rename with no old name.
                    if (change.OldPath is null || state.Arrivals.Remove(change.OldPath))
                        state.Arrivals.Add(change.Path);
                    if (change.OldPath is not null)
                    {
                        if (state.Modifications.Remove(change.OldPath)) state.Modifications.Add(change.Path);
                        if (state.Delivered.Remove(change.OldPath, out var previous)) state.Delivered[change.Path] = previous;
                        ForgetMissingPublication(state, change.OldPath);
                    }
                    break;
                case ChangeKind.Deleted:
                    state.Arrivals.Remove(change.Path);
                    state.Modifications.Remove(change.Path);
                    state.Delivered.Remove(change.Path);
                    ForgetMissingPublication(state, change.Path);
                    break;
            }
            state.Version++;
            state.Previous = null;
        }
        ThrowIfStopped(token);
    }

    private static void ForgetMissingPublication(PendingFolder state, string path)
    {
        if (state.Publications.ContainsKey(path) && ReadAttributes(path) is null)
            state.Publications.Remove(path);
    }

    private static bool ShouldExcludePublication(PendingFolder state, string path)
    {
        if (!state.Publications.TryGetValue(path, out var published) || Probe(path, metadataOnly: true) is not { } stamp)
            return false;
        var matches = published.Identity is { } prior && stamp.Identity is { } current
            ? (prior.Volume, prior.IndexHigh, prior.IndexLow) == (current.Volume, current.IndexHigh, current.IndexLow)
            : published == stamp;
        if (!matches)
            state.Publications.Remove(path);
        return matches && (!state.Folder.WatchFileChanges || published == stamp);
    }

    private static SelectionEntry[]? Capture(PendingFolder state, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckLocation(state);
        var arrivals = new HashSet<string>(PathComparer);
        foreach (var path in state.Arrivals.Concat(state.Modifications).Distinct(PathComparer))
        {
            token.ThrowIfCancellationRequested();
            if (ReadAttributes(path) is not { } attributes || !IsOrdinary(attributes))
                continue;
            if (ShouldExcludePublication(state, path))
                continue;
            if (!state.Arrivals.Contains(path))
            {
                var stamp = Probe(path);
                if (stamp is null)
                    return null;
                if (state.Delivered.TryGetValue(path, out var previous) && previous == stamp.Value)
                    continue;
            }
            arrivals.Add(path);
        }
        if (!state.InitialPending && arrivals.Count == 0)
            return []; // A directory, link, or vanished file must not activate the workflow.

        // Sample the same top-level selection that will be given to the graph. Two matching
        // samples catch ordinary changes during capture without locking files across runs.
        var selection = new List<SelectionEntry>();
        try
        {
            IEnumerable<string> paths = state.Folder.NewFilesOnly && !state.InitialPending
                ? arrivals.Order(StringComparer.Ordinal).ToArray() : GoToNode.ListFolder(state.Folder.Key);
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (ReadAttributes(path) is not { } attributes || (attributes & FileAttributes.Directory) != 0)
                    return null; // Enumeration raced a removal or replacement.
                FileStamp? stamp = null;
                if (IsOrdinary(attributes))
                {
                    if (ShouldExcludePublication(state, path))
                        continue;
                    stamp = Probe(path);
                    if (stamp is null)
                        return null;
                    arrivals.Remove(path);
                }
                selection.Add(new(path, stamp));
            }
        }
        catch (DirectoryNotFoundException error)
        {
            throw LocationChanged(state.Folder, error);
        }
        return arrivals.Count == 0 ? selection.ToArray() : null;
    }

    private static bool IsOrdinary(FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    private static FileAttributes? ReadAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception error) when (IsMissing(error)) { return null; }
    }

    private static FileStamp Stamp(SafeFileHandle handle) =>
        new(0, default, FileIdentity.Read(handle), FileIdentity.ReadChangeTime(handle));

    private static FileStamp? Probe(string path, bool metadataOnly = false)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var handle = metadataOnly ? FileIdentity.OpenForMetadata(path) : FileIdentity.OpenForRead(path);
                return IsOrdinary(File.GetAttributes(handle)) ? Stamp(handle) : null;
            }
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return new(stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle));
        }
        catch (IOException error) when (IsMissing(error) ||
            error.InnerException is Win32Exception { NativeErrorCode: 32 or 33 } || (error.HResult & 0xffff) is 11 or 32 or 33)
        {
            return null; // File moved or a writer may still have it open.
        }
    }

    private static bool IsMissing(Exception error) => error is FileNotFoundException or DirectoryNotFoundException ||
        error.InnerException is Win32Exception { NativeErrorCode: 2 or 3 };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        foreach (var watcher in _watchers)
            watcher.Dispose();
        _changes.Writer.TryComplete();
    }
}
