using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NodeDir.Core;

/// <summary>A Windows local-file checkpoint. Only successful, journal-aware writer operations enter it.</summary>
public sealed class DebugFileJournal(long maximumBytes)
{
    private const string CachePrefix = ".nodedir-debug-";
    private readonly List<Entry> _entries = [];
    private long _used;
    private bool _reverting;

    private sealed record Entry(string Path, long Cost, Action Undo);
    private sealed class Tracked(Stamp stamp) { public Stamp? Expected = stamp; }
    private readonly Dictionary<FileIdentity.DirectoryId, Tracked> _tracked = [];

    public bool HasChanges => _entries.Count != 0;
    public string? Failure { get; private set; }

    internal IOException Refuse(string message)
    {
        Failure ??= message;
        return new IOException(message);
    }

    internal static bool SupportsEffect(string node) => node is "copy" or "remove" or "rename" or "create-folder" or "replace-text";

    internal void ValidateTextWriter(GraphData graph)
    {
        if (ContainsTextWriter(graph))
            throw Refuse(TextWriterRefusal);
    }

    internal const string TextWriterRefusal = "Write Text File cannot run in Debug Mode because its effects are not reversible.";

    internal static bool ContainsTextWriter(GraphData graph) => graph.Nodes.Any(node =>
        node.Kind == WriteTextFileNode.Id || node.Network is { } child && ContainsTextWriter(child));

    // The CLI rejects unsupported effects before arming Watch or publishing any temporary results.
    internal static string? FindUnsupportedEffect(GraphData graph)
    {
        foreach (var node in graph.Nodes)
        {
            if (node.Network is { } child && FindUnsupportedEffect(child) is { } nested)
                return nested;
            if (NodeRegistry.TryGet(node.Kind, out var definition) && definition.HasEffects && !SupportsEffect(definition.Id))
                return definition.Name;
        }
        return null;
    }

    // Run/Watch owns the journal until it has drained; the caller must not revert concurrently.
    public void Revert() => Revert(" Resolve the conflict and choose Revert again.");

    internal void Revert(string retryInstruction)
    {
        _reverting = true;
        try
        {
            while (_entries.Count != 0)
            {
                var entry = _entries[^1];
                try { entry.Undo(); }
                catch (Exception error) when (FileSafety.IsFileError(error))
                {
                    throw new IOException($"Debug restore stopped at {entry.Path}: {error.Message}{retryInstruction}", error);
                }
                _entries.RemoveAt(_entries.Count - 1);
                _used -= entry.Cost;
            }
            _tracked.Clear();
            Failure = null;
        }
        finally { _reverting = false; }
    }

    // Writers handle ordinary row I/O failures themselves. Remember failures
    // originating in the checkpoint so its owner can still trigger Revert.
    private T Guard<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (Exception error) when (FileSafety.IsFileError(error))
        {
            Failure ??= error.Message;
            throw;
        }
    }

    private void Guard(Action operation) => Guard(() => { operation(); return true; });

    internal void VerifyCopySource(string path) => Guard(() =>
    {
        ValidatePath(path);
        using var parents = HoldFolder(Path.GetDirectoryName(path)!);
        using var file = FileIdentity.OpenStable(path);
        var stamp = Read(file);
        ValidateTracked(stamp);
    });

    internal long CopyCost(string path) => Cost(path);

    internal Stamp StageReplacement(string path, string temporary, SafeFileHandle source) => Guard(() =>
    {
        var stamp = Read(source);
        ValidateTracked(stamp);
        var storage = CacheFolder(path);
        EnsureCapacity(checked(StreamBytes(source) + Cost(path, Path.Combine(storage, "original.undo")) + Cost(storage) + Cost(path)), 3);
        File.Copy(path, temporary, overwrite: false);
        return stamp;
    });

    internal bool CreateFolders(string path, long additionalCost = 0) => Guard(() =>
    {
        ValidatePath(path);
        if (IsInsideCache(path)) throw Refuse("Debug Mode cannot create folders inside its private cache.");
        var missing = new Stack<string>();
        var root = Path.GetPathRoot(path)!;
        // Walk from the verified drive toward the leaf, never through an unchecked link.
        using var parents = new FolderHold();
        parents.Add(root);
        var current = root;
        foreach (var name in Path.TrimEndingDirectorySeparator(path)[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, name);
            if (missing.Count > 0 || FileSafety.ReadAttributes(current) is null)
                missing.Push(current);
            else
                parents.Add(current);
        }
        var paths = missing.Reverse().ToArray();
        EnsureCapacity(paths.Sum(path => Cost(path)) + additionalCost, paths.Length + (additionalCost > 0 ? 1 : 0));
        if (paths.Length == 0) return false;
        foreach (var directory in paths)
        {
            var parent = parents.Id;
            // Pin the identity before the public name exists. A competing creator
            // cannot replace the entry between creation and taking its witness.
            var identity = PublishDirectory(directory, parent);
            parents.Add(directory);
            if (parents.Id != identity) throw Refuse("The new folder was replaced outside Debug Mode.");
        }
        return true;
    });

    private FileIdentity.DirectoryId PublishDirectory(string directory, FileIdentity.DirectoryId parent)
    {
        var staging = CacheFolder(directory);
        if (!CreateDirectory(staging, IntPtr.Zero)) throw NativeError();
        using var handle = FileIdentity.OpenDebugDirectory(staging, delete: true);
        var published = false;
        try
        {
            var identity = FileIdentity.ReadDirectory(handle);
            if (!Move(handle, directory)) throw new IOException($"The new folder path became occupied: {directory}");
            published = true;
            Record(directory, Cost(directory), () => RemoveDirectory(directory, parent, identity));
            return identity;
        }
        finally
        {
            if (!published) FileIdentity.Delete(handle);
        }
    }

    internal bool PublishCopy(string temporary, string destination) => Guard(() =>
    {
        ValidatePath(destination);
        using var parent = HoldFolder(Path.GetDirectoryName(destination)!);
        using var stage = HoldFolder(Path.GetDirectoryName(temporary)!);
        using var file = FileIdentity.OpenStable(temporary, delete: true);
        var stamp = Read(file);
        var tracked = Track(stamp);
        var cost = Cost(destination);
        EnsureCapacity(cost);
        var parentId = parent.Id;
        if (!Move(file, destination)) return false;
        Record(destination, cost, () => UndoCreatedFile(destination, parentId, tracked));
        Update(tracked, file);
        return true;
    });

    internal bool Rename(string source, string destination) => Guard(() =>
    {
        ValidatePath(source);
        ValidatePath(destination);
        using var parent = HoldFolder(Path.GetDirectoryName(source)!);
        using var file = FileIdentity.OpenStable(source, delete: true);
        var tracked = Track(Read(file));
        var cost = Cost(source, destination);
        EnsureCapacity(cost);
        var parentId = parent.Id;
        if (!Move(file, destination)) return false;
        Record(source, cost, () => UndoMove(destination, source, parentId, parentId, tracked));
        Update(tracked, file);
        return true;
    });

    internal void Remove(string path, SafeFileHandle file) => Guard(() =>
    {
        ValidatePath(path);
        using var parent = HoldFolder(Path.GetDirectoryName(path)!);
        RetainOriginal(path, file, parent, additionalCost: 0, additionalEntries: 0);
    });

    internal void Replace(string path, string temporary, Stamp original) => Guard(() =>
    {
        ValidatePath(path, allowLiteralTildes: true);
        using var parent = HoldFolder(Path.GetDirectoryName(path)!);
        using var file = FileIdentity.OpenStable(path, delete: true);
        RequireLiteralEntry(path);
        if (Read(file) != original)
            throw Refuse("The file changed before Debug Mode could retain its original.");
        using var staged = FileIdentity.OpenStable(temporary, delete: true);
        var stamp = Read(staged);
        var cost = Cost(path);
        // Reserve both entries before moving the original, in case publication fails.
        RetainOriginal(path, file, parent, cost, 1);
        var parentId = parent.Id;
        if (!Move(staged, path))
            throw Refuse("The replacement path became occupied. Its original was retained for Revert.");
        var tracked = new Tracked(stamp);
        Record(path, cost, () => UndoCreatedFile(path, parentId, tracked));
        Update(tracked, staged);
    });

    private void RetainOriginal(string path, SafeFileHandle file, FolderHold parent, long additionalCost, int additionalEntries)
    {
        var stamp = Read(file);
        var tracked = Track(stamp);
        var storage = CacheFolder(path);
        var backup = Path.Combine(storage, "original.undo");
        var stashCost = Cost(storage);
        var cost = checked(StreamBytes(file) + Cost(path, backup));
        EnsureCapacity(checked(cost + stashCost + additionalCost), 2 + additionalEntries);
        var parentId = parent.Id;
        if (!CreateDirectory(storage, IntPtr.Zero)) throw NativeError();
        FileIdentity.DirectoryId? identity = null;
        Record(storage, stashCost, () => RemoveDirectory(storage, parentId, identity));
        // Never recursively clean the private directory.
        using var stash = HoldFolder(storage);
        identity = stash.Id;
        if (!Move(file, backup)) throw Refuse("The Debug cache entry became occupied.");
        var stashId = stash.Id;
        Record(path, cost, () => UndoMove(backup, path, stashId, parentId, tracked));
        Update(tracked, file);
    }

    private static void UndoCreatedFile(string path, FileIdentity.DirectoryId parent, Tracked tracked)
    {
        // An externally removed output or ancestor already satisfies the undo.
        // If the parent still exists, it must be the original directory.
        using var hold = HoldFolder(Path.GetDirectoryName(path)!, allowMissing: true, expected: parent);
        if (hold is null || FileSafety.ReadAttributes(path) is null) return;
        using var file = FileIdentity.OpenStable(path, delete: true);
        RequireLiteralEntry(path);
        RequireExpected(file, tracked);
        uint flags = 0x01 | 0x02 | 0x10; // Delete, POSIX semantics, ignore read-only.
        if (!SetDisposition(file, 21, in flags, sizeof(uint))) throw NativeError();
    }

    private static void UndoMove(string from, string to, FileIdentity.DirectoryId fromParent,
        FileIdentity.DirectoryId toParent, Tracked tracked)
    {
        using var a = HoldFolder(Path.GetDirectoryName(from)!, fromParent);
        using var b = HoldFolder(Path.GetDirectoryName(to)!, toParent);
        using var file = FileIdentity.OpenStable(from, delete: true);
        RequireExpected(file, tracked);
        if (!Move(file, to)) throw new IOException($"The original path is occupied: {to}");
        tracked.Expected = null;
        tracked.Expected = Read(file);
    }

    private static void RemoveDirectory(string path, FileIdentity.DirectoryId parent, FileIdentity.DirectoryId? identity)
    {
        // A missing leaf or ancestor already satisfies this undo. Do not treat
        // an inaccessible path, link or occupied replacement as missing.
        using var hold = HoldFolder(Path.GetDirectoryName(path)!, allowMissing: true);
        if (hold is null) return;
        SafeFileHandle directory;
        try { directory = FileIdentity.OpenDebugDirectory(path, delete: true); }
        catch (IOException error) when (IsMissingEntry(error)) { return; }
        using (directory)
        {
            if (hold.Id != parent)
                throw new IOException("The parent folder identity changed.");
            if (identity is null || FileIdentity.ReadDirectory(directory) != identity)
                throw new IOException("The folder identity changed.");
            // The kernel rejects removing a directory with entries, including a racing arrival.
            FileIdentity.Delete(directory);
        }
    }

    private static bool IsMissingEntry(IOException error) => error.InnerException is Win32Exception { NativeErrorCode: 2 or 3 };

    private static void RequireExpected(SafeFileHandle file, Tracked tracked)
    {
        if (Read(file) != tracked.Expected)
            throw new IOException("The file was modified or replaced outside this Debug checkpoint.");
    }

    private void ValidateTracked(Stamp stamp)
    {
        if (_tracked.TryGetValue(stamp.Id, out var tracked) && stamp != tracked.Expected)
            throw Refuse("The file was modified or replaced outside this Debug checkpoint.");
    }

    private Tracked Track(Stamp stamp)
    {
        ValidateTracked(stamp);
        return _tracked.GetValueOrDefault(stamp.Id) ?? new(stamp);
    }

    private void Record(string path, long cost, Action undo)
    {
        _entries.Add(new(path, cost, undo));
        _used += cost;
    }

    private void EnsureCapacity(long cost, int entries = 1)
    {
        if (_reverting || cost < 0 || maximumBytes - _used < cost)
            throw Refuse("Max Debug Cache would be exceeded. No file was changed by this operation.");
        _entries.EnsureCapacity(_entries.Count + entries);
        _tracked.EnsureCapacity(_tracked.Count + entries);
    }

    private void Update(Tracked tracked, SafeFileHandle file)
    {
        var id = tracked.Expected!.Value.Id;
        tracked.Expected = null;
        _tracked[id] = tracked;
        tracked.Expected = Read(file);
    }

    private static string CacheFolder(string path) => Path.Combine(Path.GetDirectoryName(path)!, CachePrefix + Guid.NewGuid().ToString("N"));

    internal static bool IsCacheDirectoryName(string name) => name.Length == CachePrefix.Length + 32 &&
        name.StartsWith(CachePrefix, StringComparison.OrdinalIgnoreCase) &&
        !name.AsSpan(CachePrefix.Length).ContainsAnyExcept("0123456789abcdefABCDEF");

    internal static bool IsInsideCache(string folder)
    {
        for (string? current = Path.TrimEndingDirectorySeparator(folder); current is not null; current = Path.GetDirectoryName(current))
            if (IsCacheDirectoryName(Path.GetFileName(current))) return true;
        return false;
    }

    private static long Cost(params string[] paths) => 1024L + paths.Sum(path => path.Length * 2L);

    private void ValidatePath(string path, bool allowLiteralTildes = false)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path) || path.Length < 3 || path[1] != ':' ||
            path[2] != '\\' || (!allowLiteralTildes && path.Contains('~')) ||
            path[3..].Split('\\').Any(part => !FileSafety.IsValidFilename(part)) ||
            (Path.GetDirectoryName(path) is { } parent && IsInsideCache(parent)))
            throw Refuse("Debug Mode requires ordinary Windows local paths, outside its private cache.");
        _ = FileEntryKeys.GetLocalDestination(Path.GetPathRoot(path)!, path, false, "Debug Mode");
    }

    internal IDisposable VerifyParent(string path, bool allowLiteralTildes = false) => Guard<IDisposable>(() =>
    {
        ValidatePath(path, allowLiteralTildes);
        var hold = HoldFolder(Path.GetDirectoryName(path)!);
        try { RequireLiteralEntry(path); return hold; }
        catch { hold.Dispose(); throw; }
    });

    private static void RequireLiteralEntry(string path)
    {
        if (!FileEntryKeys.HasLiteralTildeEntry(path))
            throw new IOException("Debug Mode requires an existing entry by its ordinary name, not a short-name alias.");
    }

    private static FolderHold HoldFolder(string path, FileIdentity.DirectoryId? expected = null) =>
        HoldFolder(path, allowMissing: false, expected)!;

    private static FolderHold? HoldFolder(string path, bool allowMissing, FileIdentity.DirectoryId? expected = null)
    {
        var hold = new FolderHold();
        try
        {
            var root = Path.GetPathRoot(path)!;
            _ = FileEntryKeys.GetLocalDestination(root, root, false, "Debug Mode");
            hold.Add(root);
            foreach (var part in path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                path = Path.Combine(root, part);
                hold.Add(path);
                root = path;
            }
            if (expected is { } id && id != hold.Id) throw new IOException("The parent folder identity changed.");
            return hold;
        }
        catch (IOException error) when (allowMissing && IsMissingEntry(error)) { hold.Dispose(); return null; }
        catch { hold.Dispose(); throw; }
    }

    private sealed class FolderHold : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = [];
        public FileIdentity.DirectoryId Id { get; private set; }
        public void Add(string path)
        {
            var handle = FileIdentity.OpenDebugDirectory(path);
            _handles.Add(handle);
            Id = FileIdentity.ReadDirectory(handle);
            RequireLiteralEntry(path);
        }
        public void Dispose() { foreach (var handle in _handles.AsEnumerable().Reverse()) handle.Dispose(); }
    }

    internal readonly record struct Stamp(FileIdentity.DirectoryId Id, FileIdentity.Witness Witness, BasicInfo Basic);
    private static Stamp Read(SafeFileHandle handle)
    {
        var witness = FileIdentity.Read(handle);
        FileIdentity.RequireSingleLink(handle);
        if (!GetBasic(handle, 0, out var info, Marshal.SizeOf<BasicInfo>())) throw NativeError();
        // Last access may change just by reading the file; it is retained on the original, not used for conflicts.
        info = info with { LastAccess = 0 };
        return new(new(witness.Volume, witness.IndexHigh, witness.IndexLow), witness, info);
    }

    private long StreamBytes(SafeFileHandle file)
    {
        const int size = 64 * 1024;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetInfo(file, 7, buffer, size)) throw Refuse($"The Debug cache cannot size this file: {NativeError().Message}");
            long total = 0;
            for (var offset = 0; ;)
            {
                var next = Marshal.ReadInt32(buffer, offset);
                var length = Marshal.ReadInt64(buffer, offset + 8);
                if (length < 0 || long.MaxValue - total < length) throw Refuse("The Debug cache cannot size this file.");
                total += length;
                if (next == 0) return total;
                if (next < 24 || next > size - offset - 24) throw Refuse("The Debug cache cannot size this file.");
                offset += next;
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static bool Move(SafeFileHandle handle, string path)
    {
        var bytes = Encoding.Unicode.GetBytes(path);
        var offset = 2 * IntPtr.Size + sizeof(uint);
        var size = offset + bytes.Length + sizeof(char);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteIntPtr(buffer, 0, IntPtr.Zero);
            Marshal.WriteIntPtr(buffer, IntPtr.Size, IntPtr.Zero);
            Marshal.WriteInt32(buffer, 2 * IntPtr.Size, bytes.Length);
            Marshal.Copy(bytes, 0, buffer + offset, bytes.Length);
            Marshal.WriteInt16(buffer, offset + bytes.Length, 0);
            if (SetRename(handle, 3, buffer, (uint)size)) return true;
            var code = Marshal.GetLastWin32Error();
            if (code is 80 or 183) return false;
            throw NativeError(code);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static IOException NativeError(int? code = null)
    {
        var error = new Win32Exception(code ?? Marshal.GetLastWin32Error());
        return new(error.Message, error);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct BasicInfo(long Creation, long LastAccess, long LastWrite, long Change, uint Attributes);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasic(SafeFileHandle file, int kind, out BasicInfo info, int size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetInfo(SafeFileHandle file, int kind, IntPtr info, int size);
    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetRename(SafeFileHandle file, int kind, IntPtr info, uint size);
    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDisposition(SafeFileHandle file, int kind, in uint info, uint size);
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr security);
}
