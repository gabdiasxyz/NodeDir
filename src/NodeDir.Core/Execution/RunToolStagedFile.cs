using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NodeDir.Core;

// The approved tool creates one file here. This is output staging, not process isolation.
internal sealed class RunToolStagedFile : IDisposable
{
    private readonly ArchiveFiles.DirectoryScope _parent;
    private readonly string _folder;
    private readonly SafeFileHandle? _directory;
    public string FilePath { get; }

    public RunToolStagedFile(string destination)
    {
        var parent = Path.GetDirectoryName(destination)!;
        _folder = Path.Combine(parent, $".nodedir-{Guid.NewGuid():N}.tmp");
        FilePath = Path.Combine(_folder, "output" + Path.GetExtension(destination));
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
        }
        catch
        {
            _directory?.Dispose();
            try { if (created) Directory.Delete(_folder); }
            catch (Exception error) when (FileSafety.IsFileError(error))
            {
                Trace.TraceWarning($"Could not clean up Run Tool staging at '{_folder}': {error.Message}");
            }
            finally { _parent.Dispose(); }
            throw;
        }
    }

    public void Dispose()
    {
        try
        {
            // The job is already closing on cancellation, but the process can still be releasing
            // its file handles. Bound the retry and never remove any unrelated entries recursively.
            RetryCleanup(() => File.Delete(FilePath));
            RetryCleanup(() =>
            {
                if (_directory is null) Directory.Delete(_folder);
                else FileIdentity.Delete(_directory);
            });
        }
        finally { _directory?.Dispose(); _parent.Dispose(); }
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

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int CreateUnixDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
}
