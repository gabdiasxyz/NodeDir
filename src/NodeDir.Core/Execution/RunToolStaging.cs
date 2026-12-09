using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NodeDir.Core;

// A private, same-filesystem location for one declared artifact. Not process isolation.
internal sealed class RunToolStaging : IDisposable
{
    private readonly ArchiveFiles.DirectoryScope _parent;
    private readonly string _folder;
    private readonly SafeFileHandle? _directory;
    public string OutputPath { get; }

    public RunToolStaging(string destination, bool folderOutput)
    {
        var parent = Path.GetDirectoryName(destination)!;
        _folder = Path.Combine(parent, $".nodedir-{Guid.NewGuid():N}.tmp");
        OutputPath = Path.Combine(_folder, folderOutput ? "output" : "output" + Path.GetExtension(destination));
        _parent = new(parent, create: false);
        var created = false;
        try
        {
            // Create exclusively; Directory.CreateDirectory can adopt an existing folder.
            if (OperatingSystem.IsWindows() ? !CreateWindowsDirectory(@"\\?\" + _folder, 0) : CreateUnixDirectory(_folder, 0x1c0) != 0)
                throw new IOException($"Could not create Run Tool staging folder: '{_folder}'.", new Win32Exception());
            created = true;
            if (OperatingSystem.IsWindows())
            {
                _directory = FileIdentity.OpenDebugDirectory(_folder, delete: true);
                _ = FileIdentity.ReadDirectory(_directory);
            }
            if (folderOutput)
                Directory.CreateDirectory(OutputPath);
        }
        catch
        {
            try
            {
                if (created)
                {
                    // Before acquiring a Windows owner handle we have not created any children.
                    if (OperatingSystem.IsWindows() && _directory is null) Directory.Delete(_folder);
                    else RetryCleanup(DeleteTree);
                }
            }
            catch (Exception error) when (FileSafety.IsFileError(error))
            {
                Trace.TraceWarning($"Could not clean up Run Tool staging at '{_folder}': {error.Message}");
            }
            finally { _directory?.Dispose(); _parent.Dispose(); }
            throw;
        }
    }

    public void Dispose()
    {
        try
        {
            // The job is already closing on cancellation, but the process can still be releasing handles.
            RetryCleanup(DeleteTree);
        }
        finally { _directory?.Dispose(); _parent.Dispose(); }
    }

    private void DeleteTree()
    {
        if (_directory is null)
        {
            // On Unix recursive deletion unlinks symlinks and does not need to change file modes.
            Directory.Delete(_folder, recursive: true);
            return;
        }

        _ = FileIdentity.ReadDirectory(_directory);
        DeleteWindowsEntry(@"\\?\" + _folder, _directory);
    }

    private static void DeleteWindowsEntry(string path, SafeFileHandle handle)
    {
        var attributes = File.GetAttributes(handle);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
        {
            Exception? failure = null;
            foreach (var child in Directory.GetFileSystemEntries(path))
            {
                try
                {
                    // Open the entry itself (including junctions), not its target. Keep directory
                    // handles pinned against rename until their contents have been removed.
                    using var entry = OpenCleanupEntry(child);
                    if (entry is not null) DeleteWindowsEntry(child, entry);
                }
                catch (Exception error) when (FileSafety.IsFileError(error)) { failure ??= error; }
            }
            if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        }

        if ((attributes & FileAttributes.ReadOnly) == 0)
            FileIdentity.Delete(handle);
        else
        {
            // Ignore read-only for this unlink, rather than changing shared hard-link attributes.
            const int fileDispositionInfoEx = 21;
            const uint delete = 0x1, posixSemantics = 0x2, ignoreReadOnly = 0x10;
            var flags = delete | posixSemantics | ignoreReadOnly;
            if (!SetFileInformationByHandle(handle, fileDispositionInfoEx, in flags, sizeof(uint)))
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error());
                throw new IOException($"Could not delete '{path}': {error.Message}", error);
            }
        }
    }

    private static SafeFileHandle? OpenCleanupEntry(string path)
    {
        try { return FileIdentity.OpenDebugDirectory(path, delete: true); }
        catch (IOException error) when (error.InnerException is Win32Exception { NativeErrorCode: 2 or 3 }) { return null; }
    }

    public void PublishFolder(string destination)
    {
        // A managed Directory.Move has no replace-existing option on Windows. On Unix,
        // use an exclusive rename: ordinary rename could overwrite a racing empty folder.
        try
        {
            if (OperatingSystem.IsWindows())
                Directory.Move(OutputPath, destination);
            else
            {
                var result = OperatingSystem.IsLinux() ? RenameLinux(-100, OutputPath, -100, destination, 1)
                    : OperatingSystem.IsMacOS() ? RenameMac(OutputPath, destination, 4)
                    : throw new IOException("Run Tool staged folder publication is not supported on this platform.");
                if (result != 0)
                    throw new IOException($"Could not publish Run Tool output folder: '{destination}'.", new Win32Exception());
            }
        }
        catch (EntryPointNotFoundException error)
        {
            throw new IOException("Run Tool staged folder publication requires an exclusive filesystem rename.", error);
        }
        catch (IOException error) when (FileSafety.ReadAttributes(destination) is not null)
        {
            throw new IOException($"Run Tool Output Path already exists: '{destination}'.", error);
        }
    }

    private static void RetryCleanup(Action action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { action(); return; }
            catch (Exception error) when (OperatingSystem.IsWindows() && attempt < 10 &&
                (error.InnerException is Win32Exception native ? native.NativeErrorCode : error.HResult & 0xffff) is 5 or 32 or 33 or 145)
            {
                // Access denied, sharing/lock violation, or a directory with a delete-pending child.
                Thread.Sleep(25);
            }
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateWindowsDirectory(string path, nint security);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, in uint information, uint size);

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int CreateUnixDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameLinux(int oldDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        int newDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);

    [DllImport("libc", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int RenameMac([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);
}
