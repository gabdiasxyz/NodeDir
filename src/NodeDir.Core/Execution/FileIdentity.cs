using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NodeDir.Core;

// The selection epoch protects against other nodes. These witnesses also catch ordinary
// concurrent replacement or modification between Copy and Remove on Windows.
internal static class FileIdentity
{
    internal readonly record struct Witness(uint Volume, uint IndexHigh, uint IndexLow, uint SizeHigh, uint SizeLow,
        System.Runtime.InteropServices.ComTypes.FILETIME LastWrite);
    internal sealed record CopyWitness(Witness Source, Witness Destination);

    public static SafeFileHandle OpenStable(string path, bool delete = false)
    {
        const uint readAttributes = 0x80, deleteAccess = 0x10000;
        return OpenEntry(path, readAttributes | (delete ? deleteAccess : 0));
    }

    public static SafeFileHandle OpenForRead(string path)
    {
        const uint genericRead = 0x80000000, sequentialScan = 0x08000000;
        return OpenEntry(path, genericRead, sequentialScan);
    }

    private static SafeFileHandle OpenEntry(string path, uint access, uint flags = 0)
    {
        const uint shareRead = 1, openExisting = 3, openReparsePoint = 0x00200000;
        var handle = CreateFile(path, access, shareRead, IntPtr.Zero,
            openExisting, flags | openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var failure = NativeError();
            handle.Dispose();
            throw failure;
        }
        return handle;
    }

    public static Witness Read(SafeFileHandle handle, bool allowReadOnly = true)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw NativeError();
        var disallowed = FileAttributes.Directory | FileAttributes.ReparsePoint;
        if (!allowReadOnly)
            disallowed |= FileAttributes.ReadOnly;
        if (((FileAttributes)info.Attributes & disallowed) != 0)
            throw new IOException("Expected an ordinary file, not a directory or link. Remove also requires a writable file.");
        return new(info.Volume, info.IndexHigh, info.IndexLow, info.SizeHigh, info.SizeLow, info.LastWrite);
    }

    public static void Delete(SafeFileHandle handle)
    {
        const int fileDispositionInfo = 4;
        byte delete = 1;
        if (!SetFileInformationByHandle(handle, fileDispositionInfo, in delete, sizeof(byte)))
            throw NativeError();
    }

    private static IOException NativeError()
    {
        var error = new Win32Exception(Marshal.GetLastWin32Error());
        return new IOException(error.Message, error);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, LastAccess, LastWrite;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, in byte information, uint size);
}
