using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace NodeDir.Core;

// The selection epoch protects against other nodes. These witnesses also catch ordinary
// concurrent replacement or modification between Copy and Remove on Windows.
internal static class FileIdentity
{
    internal readonly record struct Witness(uint Volume, uint IndexHigh, uint IndexLow, uint SizeHigh, uint SizeLow,
        System.Runtime.InteropServices.ComTypes.FILETIME LastWrite);
    internal sealed record CopyWitness(Witness Source, Witness Destination, string ContentHash);

    // Read through the pinned handle without taking ownership or moving its file pointer.
    internal static string ContentHash(SafeFileHandle handle, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[16 * 1024];
        long offset = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = RandomAccess.Read(handle, buffer, offset);
            if (count == 0) return Convert.ToHexString(hash.GetHashAndReset());
            hash.AppendData(buffer[..count]);
            offset += count;
        }
    }

    public static SafeFileHandle OpenStable(string path, bool delete = false, bool readContent = false)
    {
        const uint readAttributes = 0x80, genericRead = 0x80000000, deleteAccess = 0x10000;
        return OpenEntry(path, (readContent ? genericRead : readAttributes) | (delete ? deleteAccess : 0));
    }

    public static SafeFileHandle OpenForRead(string path, bool shareDelete = false)
    {
        const uint genericRead = 0x80000000, sequentialScan = 0x08000000;
        return OpenEntry(path, genericRead, sequentialScan, shareDelete ? FileShare.Read | FileShare.Delete : FileShare.Read);
    }

    internal static SafeFileHandle OpenForMetadata(string path)
    {
        const uint readAttributes = 0x80;
        return OpenEntry(path, readAttributes, share: FileShare.ReadWrite | FileShare.Delete);
    }

    internal static void CheckPreviewReadSharing(string path) => CheckSharing(path, 0x80000000, "reading");
    internal static void CheckPreviewDeleteSharing(string path) => CheckSharing(path, 0x10000, "renaming or replacing");
    internal static void CheckRemoveSharing(string path) => CheckSharing(path, 0x10000, "removing");

    private static void CheckSharing(string path, uint access, string operation)
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            // Ask only for the relevant access, without changing the entry or denying sharing to others.
            using var handle = OpenEntry(path, access, share: FileShare.ReadWrite | FileShare.Delete);
        }
        catch (IOException error) when (error.InnerException is Win32Exception native)
        {
            // This is only a point-in-time sharing check; other native errors are not diagnosed here.
            if (native.NativeErrorCode == 32) // ERROR_SHARING_VIOLATION
                throw new IOException($"Current Windows file sharing prevents {operation} this file.", error);
        }
    }

    internal static long ReadChangeTime(SafeFileHandle handle)
    {
        const int fileBasicInfo = 0;
        if (!GetFileInformationByHandleEx(handle, fileBasicInfo, out var info, Marshal.SizeOf<BasicInformation>()))
            throw NativeError();
        return info.ChangeTime;
    }

    internal readonly record struct DirectoryId(uint Volume, uint IndexHigh, uint IndexLow);

    public static DirectoryId ReadDirectory(string path)
    {
        using var handle = OpenDebugDirectory(path, shareDelete: true);
        return ReadDirectory(handle);
    }

    internal static SafeFileHandle OpenDebugDirectory(string path, bool delete = false, bool shareDelete = false)
    {
        const uint readAttributes = 0x80, shareAll = 7, shareReadWrite = 3, openExisting = 3, deleteAccess = 0x10000;
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        var handle = CreateFile(path, readAttributes | (delete ? deleteAccess : 0), shareDelete ? shareAll : shareReadWrite,
            IntPtr.Zero, openExisting, backupSemantics | openReparsePoint, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = NativeError();
        handle.Dispose();
        throw error;
    }

    internal static DirectoryId ReadDirectory(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw NativeError();
        if (((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("Expected an ordinary directory.");
        return new(info.Volume, info.IndexHigh, info.IndexLow);
    }

    private static SafeFileHandle OpenEntry(string path, uint access, uint flags = 0, FileShare share = FileShare.Read)
    {
        const uint openExisting = 3, openReparsePoint = 0x00200000;
        var handle = CreateFile(path, access, (uint)share, IntPtr.Zero,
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

    internal static void RequireSingleLink(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw NativeError();
        if (info.Links != 1) throw new IOException("Debug Mode does not mutate files with multiple hard links.");
    }

    internal static void RequireOnlyDefaultStream(SafeFileHandle handle)
    {
        // FILE_STREAM_INFO: require exactly one entry named ::$DATA. Fail closed if the
        // stream list cannot be read or does not fit; ZIP cannot preserve named streams.
        const int fileStreamInfo = 7, nameOffset = 24;
        const string unnamed = "::$DATA";
        var streams = new byte[1024];
        if (!GetStreams(handle, fileStreamInfo, streams, streams.Length) ||
            BitConverter.ToUInt32(streams, 0) != 0 || BitConverter.ToUInt32(streams, 4) != unnamed.Length * sizeof(char) ||
            System.Text.Encoding.Unicode.GetString(streams, nameOffset, unnamed.Length * sizeof(char)) != unnamed)
            throw new IOException("The file has alternate data streams or its streams could not be verified. It was not removed.");
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStreams(SafeFileHandle file, int infoClass, [Out] byte[] information, int size);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out BasicInformation information, int size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, in byte information, uint size);
}
