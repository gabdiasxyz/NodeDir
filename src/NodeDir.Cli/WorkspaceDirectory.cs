using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NodeDir.Core;

// An operation walks single components relative to retained, non-reparse directory handles.
// Only the volume root is opened by absolute name, using its fixed volume GUID rather than a drive mapping.
internal sealed class WorkspaceDirectory : IDisposable
{
    private const uint ReadData = 1, ReadAttributes = 0x80, Synchronize = 0x00100000;
    private const uint Delete = 0x10000, ReadControl = 0x20000, WriteDac = 0x40000, GenericWrite = 0x40000000;
    private const uint OpenExisting = 1, CreateNew = 2;
    private const uint DirectoryFile = 1, SynchronousIo = 0x20, NonDirectoryFile = 0x40, OpenReparsePoint = 0x00200000;
    private const FileAttributes Special = FileAttributes.ReparsePoint | FileAttributes.Device;
    private readonly List<SafeFileHandle> _directories = [];
    private SafeFileHandle Current => _directories[^1];
    internal FileId Identity => Information(Current).Id;

    internal static string FixedVolume(string drive)
    {
        var volume = new StringBuilder(64);
        if (GetDriveType(drive) != 3 || !GetVolumeName(drive, volume, (uint)volume.Capacity))
            throw new IOException("Use a workspace on a fixed local Windows NTFS volume.");
        return volume.ToString();
    }

    internal WorkspaceDirectory(string volume)
    {
        var root = CreateFile(volume, ReadData | ReadAttributes, FileShare.ReadWrite, IntPtr.Zero, 3,
            OpenReparsePoint | 0x02000000, IntPtr.Zero); // FILE_FLAG_BACKUP_SEMANTICS for a directory.
        _directories.Add(root);
        try
        {
            if (root.IsInvalid) throw NativeError(Marshal.GetLastPInvokeError(), volume);
            var filesystem = new StringBuilder(32);
            if (!GetVolumeInformation(root, IntPtr.Zero, 0, out _, out _, out _, filesystem, (uint)filesystem.Capacity) ||
                !filesystem.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Use a workspace on a fixed local Windows NTFS volume.");
            CheckOrdinary(root, directory: true);
        }
        catch { Dispose(); throw; }
    }

    internal void Enter(string component)
    {
        var handle = OpenRelative(component, ReadData | ReadAttributes, FileShare.ReadWrite, OpenExisting, DirectoryFile);
        try { CheckOrdinary(handle, directory: true); }
        catch { handle.Dispose(); throw; }
        _directories.Add(handle);
    }

    internal FileStream ReadFile(string leaf, bool composingUpdate = false)
    {
        var sharing = composingUpdate ? FileShare.Read | FileShare.Delete : FileShare.Read;
        var access = ReadData | ReadAttributes | (composingUpdate ? ReadControl : 0);
        var handle = OpenRelative(leaf, access, sharing, OpenExisting, NonDirectoryFile);
        try
        {
            CheckOrdinary(handle, directory: false);
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    internal void Publish(string leaf, byte[] bytes, FileStream? current)
    {
        if (current is not null)
        {
            var openedName = Path.GetFileName(DosPath(current.SafeFileHandle));
            if (!openedName.Equals(leaf, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The project was renamed during the update. Read it before retrying.");
            leaf = openedName; // Preserve the filename's existing case.
        }
        // On replacement GetSecurityInfo needs ReadAttributes to resolve the stage's inheritance information.
        var access = GenericWrite | Delete | ReadControl | (current is null ? 0 : ReadAttributes);
        using var stage = OpenRelative($".nodedir-{Guid.NewGuid():N}.tmp", access,
            FileShare.None, CreateNew, NonDirectoryFile);
        var published = false;
        try
        {
            if (current is not null)
                PrepareStagePermissions(current.SafeFileHandle, stage);
            RandomAccess.Write(stage, bytes, 0);
            RandomAccess.FlushToDisk(stage);
            if (current is not null)
            {
                // The original handle denies in-place writers. It must allow delete sharing for
                // replacement, so check that the slot still holds that identity just before rename.
                using var latest = ReadFile(leaf, composingUpdate: true);
                if (Information(latest.SafeFileHandle).Id != Information(current.SafeFileHandle).Id)
                    throw new IOException("The project was replaced during the update. Read it before retrying.");
                CheckReplacementMetadata(latest.SafeFileHandle, stage);
            }
            Rename(stage, leaf, replace: current is not null);
            published = true;
        }
        finally
        {
            // Delete only the temporary file we created, by handle, never a reused pathname.
            if (!published && !SetDisposition(stage, 21, in DeleteFlags, sizeof(uint)))
                throw NativeError(Marshal.GetLastPInvokeError(), "temporary project document");
        }
    }

    private static readonly uint DeleteFlags = 3; // DELETE | POSIX_SEMANTICS
    private const uint FileObject = 1, DaclSecurityInformation = 4, OwnerGroupAndDacl = 7;
    private const ushort DaclAutoInherited = 0x0400, DaclProtected = 0x1000;
    private const string DifferentPermissions = "The project has different security permissions than a new file in this directory. Save a new project instead.";

    private static void PrepareStagePermissions(SafeFileHandle original, SafeFileHandle stage)
    {
        if (SameDescriptor(original, stage, OwnerGroupAndDacl)) return;
        var expected = ReadFilePermissions(original);
        using var stageDescriptor = FileSecurityDescriptor(stage, out var stageDacl);
        var fresh = DescriptorBytes(stageDescriptor);
        // File.Replace can set SE_DACL_AUTO_INHERITED on an ordinary file. GetSecurityInfo
        // reconstructs the inherited ACE flags that GetKernelObjectSecurity masks in the
        // old inheritance form. Set that bit on the empty stage only if nothing else
        // differs: in particular, keep the order, type, flags, mask and SID of every ACE.
        var control = BinaryPrimitives.ReadUInt16LittleEndian(fresh.AsSpan(2));
        if (stageDacl == IntPtr.Zero || (control & (DaclAutoInherited | DaclProtected)) != 0)
            return;
        BinaryPrimitives.WriteUInt16LittleEndian(fresh.AsSpan(2), (ushort)(control | DaclAutoInherited));
        if (!expected.AsSpan().SequenceEqual(fresh))
            return;

        // Obtain WRITE_DAC only for our newly created stage, by handle and without elevation.
        // Set the stage's own DACL, never a DACL supplied by the original or by the client.
        using var aclHandle = ReOpenFile(stage, ReadControl | WriteDac,
            FileShare.ReadWrite | FileShare.Delete, 0);
        if (aclHandle.IsInvalid ||
            SetSecurityInfo(aclHandle, FileObject, DaclSecurityInformation, IntPtr.Zero, IntPtr.Zero,
                stageDacl, IntPtr.Zero) != 0 ||
            !expected.AsSpan().SequenceEqual(ReadFilePermissions(stage)))
            throw new IOException(DifferentPermissions);
    }

    private static void CheckReplacementMetadata(SafeFileHandle original, SafeFileHandle stage)
    {
        // A staged rename neither copies the original's streams nor merges its descriptor.
        // Require the stream list to contain only the unnamed data stream. An unreadable
        // or oversized list is not proof that a replacement can keep the original metadata.
        const string unnamedStream = "::$DATA";
        var unnamedLength = unnamedStream.Length * sizeof(char);
        var streams = new byte[1024];
        if (!GetStreams(original, 7, streams, (uint)streams.Length) || // FileStreamInfo
            BitConverter.ToUInt32(streams, 0) != 0 || // NextEntryOffset
            BitConverter.ToUInt32(streams, 4) != unnamedLength || // StreamNameLength
            Encoding.Unicode.GetString(streams, 24, unnamedLength) != unnamedStream)
            throw new IOException("The project has named streams or its streams could not be verified. Save a new project instead.");

        // LABEL_SECURITY_INFORMATION is not an audit-SACL read. The latter needs
        // ACCESS_SYSTEM_SECURITY and SeSecurityPrivilege, which this writer does not request.
        const uint labelSecurityInformation = 0x10;
        if (!SameDescriptor(original, stage, labelSecurityInformation))
            throw new IOException("The project has a different mandatory integrity label than a new file in this directory. Save a new project instead.");

        // Require exact equality at publication; no control or ACE flags are ignored.
        if (!SameDescriptor(original, stage, OwnerGroupAndDacl))
            throw new IOException(DifferentPermissions);
    }

    private static bool SameDescriptor(SafeFileHandle first, SafeFileHandle second, uint requested) =>
        AccessDescriptor(first, requested).AsSpan().SequenceEqual(AccessDescriptor(second, requested));

    private static byte[] ReadFilePermissions(SafeFileHandle file)
    {
        using var descriptor = FileSecurityDescriptor(file, out _);
        return DescriptorBytes(descriptor);
    }

    private static LocalSecurityDescriptor FileSecurityDescriptor(SafeFileHandle file, out IntPtr dacl)
    {
        var error = GetSecurityInfo(file, FileObject, OwnerGroupAndDacl, IntPtr.Zero, IntPtr.Zero,
            out dacl, IntPtr.Zero, out var descriptor);
        if (error == 0 && !descriptor.IsInvalid) return descriptor;
        descriptor.Dispose();
        if (error != 0) throw NativeError((int)error, "project security descriptor");
        throw new IOException("Could not verify the project security descriptor.");
    }

    private static byte[] DescriptorBytes(LocalSecurityDescriptor descriptor)
    {
        var size = GetSecurityDescriptorLength(descriptor);
        if (size < 20) // SECURITY_DESCRIPTOR_RELATIVE header
            throw new IOException("Could not verify the project security descriptor.");
        var bytes = new byte[size];
        Marshal.Copy(descriptor.DangerousGetHandle(), bytes, 0, bytes.Length);
        return bytes;
    }

    private static byte[] AccessDescriptor(SafeFileHandle file, uint requested)
    {
        _ = GetKernelObjectSecurity(file, requested, null, 0, out var size);
        if (size == 0) throw NativeError(Marshal.GetLastPInvokeError(), "project security descriptor");
        var descriptor = new byte[size];
        if (!GetKernelObjectSecurity(file, requested, descriptor, size, out _))
            throw NativeError(Marshal.GetLastPInvokeError(), "project security descriptor");
        return descriptor;
    }

    private void Rename(SafeFileHandle file, string leaf, bool replace)
    {
        var name = Encoding.Unicode.GetBytes(leaf);
        var nameOffset = 2 * IntPtr.Size + sizeof(uint);
        var size = nameOffset + name.Length;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            // FILE_RENAME_INFORMATION_EX: REPLACE_IF_EXISTS | POSIX_SEMANTICS permits replacing
            // the destination while holding its verified read handle. Create-only never replaces.
            Marshal.WriteInt32(buffer, replace ? 3 : 0);
            Marshal.WriteIntPtr(buffer, IntPtr.Size, Current.DangerousGetHandle());
            Marshal.WriteInt32(buffer, 2 * IntPtr.Size, name.Length);
            Marshal.Copy(name, 0, buffer + nameOffset, name.Length);
            var status = NtSetInformationFile(file, out _, buffer, (uint)size, 65); // FileRenameInformationEx
            if (status < 0) throw NativeError((int)RtlNtStatusToDosError(status), leaf);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal void WithProjectWriteLock(string leaf, Action action) =>
        ProjectFile.WithProjectSlotWriteLock(Current, leaf, leaf, action);

    internal static string DosPath(SafeFileHandle handle)
    {
        var path = new StringBuilder(512);
        var size = GetFinalPath(handle, path, (uint)path.Capacity, 0);
        if (size >= (uint)path.Capacity)
        {
            path.EnsureCapacity(checked((int)size + 1));
            size = GetFinalPath(handle, path, (uint)path.Capacity, 0);
        }
        if (size == 0 || size >= (uint)path.Capacity)
            throw new IOException("Could not determine the workspace entry's canonical name.");
        var full = path.ToString();
        if (!full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.Length < 7 ||
            !char.IsAsciiLetter(full[4]) || full[5] != ':' || full[6] != '\\')
            throw new IOException("Could not determine the workspace entry's local drive name.");
        return full[4..];
    }

    private SafeFileHandle OpenRelative(string name, uint access, FileShare sharing, uint disposition, uint options)
    {
        var buffer = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            var length = checked((ushort)(name.Length * sizeof(char)));
            Marshal.StructureToPtr(new UnicodeString(length, length, buffer), unicode, false);
            var attributes = new ObjectAttributes((uint)Marshal.SizeOf<ObjectAttributes>(), Current.DangerousGetHandle(),
                unicode, 0x1040, IntPtr.Zero, IntPtr.Zero); // OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE
            var status = NtCreateFile(out var file, access | Synchronize, in attributes, out _, IntPtr.Zero, 0,
                sharing, disposition, options | OpenReparsePoint | SynchronousIo, IntPtr.Zero, 0);
            if (status < 0) throw NativeError((int)RtlNtStatusToDosError(status), name);
            return new SafeFileHandle(file, ownsHandle: true);
        }
        finally
        {
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void CheckOrdinary(SafeFileHandle handle, bool directory)
    {
        var info = Information(handle);
        var disallowed = directory ? Special : Special | FileAttributes.System;
        if ((info.Attributes & disallowed) != 0 || info.Attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new IOException("Use ordinary workspace paths; reparse points, devices, and system entries are not supported.");
        if (directory && (!GetCaseSensitivity(handle, 23, out var flags, sizeof(uint)) || flags != 0))
            throw new IOException("Workspace directories must support case-insensitive Windows filename matching.");
        if (!directory && info.Links != 1)
            throw new IOException("Hard-linked projects are not supported.");
    }

    private static WindowsFileInformation Information(SafeFileHandle handle) => GetFileInformation(handle, out var info)
        ? info : throw NativeError(Marshal.GetLastPInvokeError(), "workspace entry");

    private static IOException NativeError(int code, string name) => code == 2
        ? new FileNotFoundException("No entry exists at the requested workspace path.", name)
        : new IOException($"{name}: {new Win32Exception(code).Message}", unchecked((int)(0x80070000u | (uint)code)));

    public void Dispose()
    {
        for (var i = _directories.Count - 1; i >= 0; i--)
            _directories[i].Dispose();
    }

    internal readonly record struct FileId(uint Volume, uint High, uint Low);

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsFileInformation
    {
        [FieldOffset(0)] public FileAttributes Attributes;
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(40)] public uint Links;
        [FieldOffset(44)] public uint High;
        [FieldOffset(48)] public uint Low;
        public readonly FileId Id => new(Volume, High, Low);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct UnicodeString(ushort Length, ushort MaximumLength, IntPtr Buffer);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ObjectAttributes(uint Length, IntPtr RootDirectory, IntPtr Name, uint Attributes,
        IntPtr SecurityDescriptor, IntPtr SecurityQualityOfService);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public IntPtr Status; public UIntPtr Information; }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out IntPtr file, uint access, in ObjectAttributes attributes, out IoStatusBlock status,
        IntPtr allocationSize, uint fileAttributes, FileShare sharing, uint disposition, uint options, IntPtr eaBuffer, uint eaLength);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock status, IntPtr information, uint length, int kind);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(SafeFileHandle handle, uint requested, [Out] byte[]? descriptor,
        uint size, out uint requiredSize);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint requested, IntPtr owner,
        IntPtr group, out IntPtr dacl, IntPtr sacl, out LocalSecurityDescriptor descriptor);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityDescriptorLength(LocalSecurityDescriptor descriptor);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint SetSecurityInfo(SafeFileHandle handle, uint objectType, uint requested, IntPtr owner,
        IntPtr group, IntPtr dacl, IntPtr sacl);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle ReOpenFile(SafeFileHandle file, uint access, FileShare sharing, uint flags);

    private sealed class LocalSecurityDescriptor() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => LocalFree(handle) == IntPtr.Zero;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveType(string rootPath);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeName(string mount, StringBuilder volume, uint capacity);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformation(SafeFileHandle root, IntPtr label, uint labelCapacity,
        out uint serial, out uint maximumComponent, out uint flags, StringBuilder filesystem, uint filesystemCapacity);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformation(SafeFileHandle handle, out WindowsFileInformation information);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCaseSensitivity(SafeFileHandle handle, int kind, out uint flags, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStreams(SafeFileHandle handle, int kind, [Out] byte[] buffer, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPath(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDisposition(SafeFileHandle file, int kind, in uint flags, uint size);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare sharing, IntPtr attributes,
        uint disposition, uint options, IntPtr template);
}
