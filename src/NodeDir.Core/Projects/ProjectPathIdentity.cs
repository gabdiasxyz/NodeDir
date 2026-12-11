using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NodeDir.Core;

public static partial class ProjectFile
{
    // Normalizes the project document's spelling, never a graph operand. In particular,
    // extended DOS/UNC spellings and existing 8.3 names must share the same write lock.
    internal static string NormalizeProjectPath(string path)
    {
        if (!OperatingSystem.IsWindows())
            return Path.GetFullPath(path);
        const string extended = @"\\?\", extendedUnc = @"\\?\UNC\";
        if (path.StartsWith(extended, StringComparison.Ordinal) &&
            path[extended.Length..].Split('\\').All(part => !part.EndsWith(' ') && !part.EndsWith('.')))
        {
            if (path.StartsWith(extendedUnc, StringComparison.OrdinalIgnoreCase))
                path = @"\\" + path[extendedUnc.Length..];
            else if (path.Length >= 7 && char.IsAsciiLetter(path[4]) && path[5] == ':' && path[6] == '\\')
                path = path[extended.Length..];
        }
        path = Path.GetFullPath(path);
        if (!path.Contains('~') || path.StartsWith(extended, StringComparison.Ordinal))
            return path;

        // A new leaf has no long name, but its existing parent may have a short alias.
        var tail = new Stack<string>();
        var candidate = path;
        while (true)
        {
            var buffer = new StringBuilder(512);
            var length = GetLongPathName(candidate, buffer, (uint)buffer.Capacity);
            if (length >= (uint)buffer.Capacity)
            {
                buffer.EnsureCapacity(checked((int)length + 1));
                length = GetLongPathName(candidate, buffer, (uint)buffer.Capacity);
            }
            if (length != 0 && length < (uint)buffer.Capacity)
                return tail.Aggregate(buffer.ToString(), Path.Combine);
            if (Path.GetDirectoryName(candidate) is not { } parent)
                return path;
            tail.Push(Path.GetFileName(candidate));
            candidate = parent;
        }
    }

    internal static void WithNormalizedWriteLock(string path, Action action)
    {
        if (!OperatingSystem.IsWindows())
        {
            WithPathWriteLock(path, action);
            return;
        }

        // Desktop/CLI paths can traverse directory aliases. Open the directory they
        // actually address, not the reparse entry, and retain it across the save.
        using var parent = OpenProjectParent(path);
        if (parent.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is 2 or 3) throw new DirectoryNotFoundException($"The project directory does not exist: '{path}'.");
            throw new IOException($"Could not identify the project directory for '{path}'.", new Win32Exception(error));
        }
        WithProjectSlotWriteLock(parent, Path.GetFileName(path), path, action);
    }

    internal static bool IsSameNormalizedProjectSlot(string path, string otherPath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var leaf = Path.GetFileName(path);
        var otherLeaf = Path.GetFileName(otherPath);
        if (leaf.ToUpperInvariant() != otherLeaf.ToUpperInvariant()) return false;

        using var parent = OpenProjectParent(path);
        using var otherParent = OpenProjectParent(otherPath);
        // A distinct Save As must still work when the original parent is unavailable.
        return !parent.IsInvalid && !otherParent.IsInvalid &&
            GetProjectSlotKey(parent, leaf) is { } key && key == GetProjectSlotKey(otherParent, otherLeaf);
    }

    private static SafeFileHandle OpenProjectParent(string path) => OpenProjectDirectory(Path.GetDirectoryName(path)!, 0,
        FileShare.ReadWrite, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero); // OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS

    // The slot belongs to the directory and name, not the file ID of any one
    // revision. Keep this identical for confined and path-based project writers.
    internal static void WithProjectSlotWriteLock(SafeFileHandle parent, string leaf, string description, Action action)
    {
        var key = GetProjectSlotKey(parent, leaf) ??
            throw new IOException("Could not identify the project directory.", new Win32Exception(Marshal.GetLastPInvokeError()));
        WithWriteLockKey(key, description, action, machineWide: true);
    }

    private static string? GetProjectSlotKey(SafeFileHandle parent, string leaf) =>
        GetProjectDirectoryInformation(parent, out var identity)
            ? $"slot:{identity.Volume:X8}:{identity.High:X8}{identity.Low:X8}:{leaf.ToUpperInvariant()}"
            : null;

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct ProjectDirectoryInformation
    {
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(44)] public uint High;
        [FieldOffset(48)] public uint Low;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle OpenProjectDirectory(string path, uint access, FileShare sharing, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProjectDirectoryInformation(SafeFileHandle handle, out ProjectDirectoryInformation info);

    [DllImport("kernel32.dll", EntryPoint = "GetLongPathNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetLongPathName(string path, StringBuilder output, uint capacity);
}
