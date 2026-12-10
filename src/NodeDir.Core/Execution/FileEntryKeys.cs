using System.Runtime.InteropServices;
using System.Text;

namespace NodeDir.Core;

// Keys identify directory entries, not the file contents: distinct hard links remain distinct.
public sealed class FileEntryKeys
{
    private readonly Dictionary<string, string?> _folders = new(StringComparer.OrdinalIgnoreCase);

    public string GetKey(string file)
    {
        file = Path.GetFullPath(NormalDriveSpelling(file));
        return Path.GetDirectoryName(file) is { } folder ? Path.Combine(GetFolderKey(folder), Path.GetFileName(file)) : file;
    }

    public string GetFolderKey(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(NormalDriveSpelling(folder)));
        return ResolveLocalFolder(folder) ?? folder;
    }

    internal const string UnverifiedDestination = "The destination is not a verified local path. Use Run to check it.";

    internal sealed record FolderProbe(Func<string, string?> DriveMapping, Func<string, FileAttributes?> Attributes,
        Func<string, string?> LinkTarget);
    private static readonly FolderProbe RealFolderProbe = new(ReadDriveMapping, FileSafety.ReadAttributes,
        folder => new DirectoryInfo(folder).LinkTarget);

    internal static (string Destination, string FolderKey) GetCopyFolder(string folder, string pathBase, bool preview, FolderProbe? probe = null) =>
        GetLocalDestination(folder, pathBase, preview, "Copy", probe);

    internal static (string Folder, string FolderKey) GetLocalSourceFolder(string folder, string pathBase, bool preview)
    {
        const string operation = "Compare Folders";
        try { return GetLocalDestination(folder, pathBase, preview, operation); }
        catch (PreviewDeferredException error) { throw new PreviewDeferredException("The source folder is not a verified local path. Use Run to check it.", error); }
    }

    internal static (string Destination, string FolderKey) GetLocalDestination(string folder, string pathBase, bool preview,
        string operation, FolderProbe? probe = null, bool requireOrdinaryFolders = false, bool allowMissingFolders = false)
    {
        probe ??= RealFolderProbe;
        try
        {
            var destination = NormalizeDestination(folder, pathBase, probe, operation, requireOrdinaryFolders);
            var ordinary = NormalDriveSpelling(destination);
            var key = ResolveLocalPath(ordinary, probe, operation: operation, requireOrdinaryFolders: requireOrdinaryFolders,
                allowMissingFolders: allowMissingFolders)
                ?? throw new PreviewDeferredException(UnverifiedDestination);
            if (preview && destination != ordinary)
                throw new PreviewDeferredException(UnverifiedDestination);
            // Preserve the extended spelling for Run and for reporting its outputs.
            return (destination, key);
        }
        catch (PreviewDeferredException) when (!preview)
        {
            throw new IOException(LocalDestination(operation));
        }
    }

    private static string LocalDestination(string operation) => $"{operation} requires a verified local {FolderRole(operation)}. Choose a local folder.";

    private static string FolderRole(string operation) => operation is "Input" or "Compare Folders" or "Watch Folder" or "Read Text" or
        "Edit JSON" or "Extract JSON Field" or "Validate JSON" ? "source folder" : "destination";

    private static IOException NetworkFolder(string operation) =>
        new($"{operation} does not support network {FolderRole(operation)}s. Choose a local folder.");

    private static string NormalizeDestination(string folder, string pathBase, FolderProbe probe, string operation,
        bool requireOrdinaryFolders = false)
    {
        var usesBase = !Path.IsPathFullyQualified(folder);
        if (OperatingSystem.IsWindows() && (IsUnc(folder) || (usesBase && IsUnc(pathBase))))
            throw NetworkFolder(operation);
        var ordinary = NormalDriveSpelling(folder);
        var ordinaryBase = usesBase ? NormalDriveSpelling(pathBase) : pathBase;
        if (!requireOrdinaryFolders && OperatingSystem.IsWindows() && (ordinary.Contains('~') || (usesBase && ordinaryBase.Contains('~'))))
        {
            // Check the mapping before normalization could expand a short name on that drive.
            var root = Path.GetPathRoot(ordinary);
            root = root is { Length: >= 2 } && root[1] == ':' ? root[..2] : Path.GetPathRoot(ordinaryBase);
            if (root is { Length: >= 2 } && root[1] == ':')
                _ = IsVerifiedLocalRoot(root[..2] + "\\", probe, operation: operation);
        }
        var normalized = NormalizePreviewFolder(ordinary, ordinaryBase, allowLiteralTildes: requireOrdinaryFolders);
        return ordinary == folder && ordinaryBase == pathBase ? normalized
            : requireOrdinaryFolders ? @"\\?\" + normalized
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder, pathBase));

        static bool IsUnc(string path)
        {
            path = path.Replace('/', '\\');
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                path.StartsWith(@"\??\", StringComparison.Ordinal))
                return path.AsSpan(4).StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase);
            return path.StartsWith(@"\\", StringComparison.Ordinal);
        }
    }

    internal static string GetPreviewFolderKey(string folder)
    {
        var path = NormalizePreviewFolder(NormalDriveSpelling(folder), Environment.CurrentDirectory);
        try { return ResolveLocalPath(path, RealFolderProbe) ?? throw new PreviewDeferredException(UnverifiedDestination); }
        catch (Exception error) when (error is not PreviewDeferredException && FileSafety.IsFileError(error))
        {
            throw new PreviewDeferredException(UnverifiedDestination, error);
        }
    }

    internal static string NormalizePreviewFolder(string folder, string pathBase, bool allowLiteralTildes = false)
    {
        // Do not reinterpret extended/device paths as normal drive paths. Full-path normalization
        // can also look up DOS short names through the filesystem.
        if (OperatingSystem.IsWindows() && (IsUnsupported(folder) || (!Path.IsPathFullyQualified(folder) && IsUnsupported(pathBase))))
            throw new PreviewDeferredException(UnverifiedDestination);
        return Path.TrimEndingDirectorySeparator(allowLiteralTildes
            ? ProjectPaths.LexicalPath(folder, pathBase, Path.GetFullPath) : Path.GetFullPath(folder, pathBase));

        bool IsUnsupported(string path) => (!allowLiteralTildes && path.Contains('~')) || path.StartsWith(@"\??\", StringComparison.Ordinal) ||
            (path.Length >= 2 && path[0] is '\\' or '/' && path[1] is '\\' or '/');
    }

    internal static string TrimFolderOperand(string value)
    {
        value = value.TrimStart();
        // Validate before trimming: the end of a verbatim path is part of the name.
        return NormalDriveSpelling(value) == value ? value.TrimEnd() : value;
    }

    private static string NormalDriveSpelling(string path)
    {
        if (!OperatingSystem.IsWindows() || path.Length < 6 || !char.IsAsciiLetter(path[4]) || path[5] != ':' ||
            !(path.StartsWith(@"\??\", StringComparison.Ordinal) ||
              (IsSeparator(path[0]) && IsSeparator(path[1]) && path[2] is '?' or '.' && IsSeparator(path[3]))))
            return path;

        var normal = path[4..];
        // Only remove the prefix for an absolute drive path with ordinary Win32 names.
        // Keep the caller's spelling for I/O; this spelling is for identity comparisons only.
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal) || normal.Length < 3 || normal[2] != '\\' ||
            (normal.Length > 3 && Path.TrimEndingDirectorySeparator(normal)[3..].Split('\\')
                .Any(name => name.Length == 0 || !FileSafety.IsValidFilename(name))))
            throw new ArgumentException("Unsupported verbatim drive path. Use an absolute drive path with ordinary file and folder names.");
        return normal;

        static bool IsSeparator(char c) => c is '\\' or '/';
    }

    private static string? ResolveLocalPath(string path, FolderProbe probe, int links = 0, string? operation = null,
        bool requireOrdinaryFolders = false, bool allowMissingFolders = false)
    {
        if (links >= 40)
            return null;
        var names = new Stack<string>();
        while (Path.GetDirectoryName(path) is { } parent)
        {
            names.Push(Path.GetFileName(path));
            path = parent;
        }
        if (!IsVerifiedLocalRoot(path, probe, operation))
            return operation is not null ? throw new IOException(LocalDestination(operation)) : null;
        foreach (var name in names)
        {
            if (operation == "Create Folder" && OperatingSystem.IsWindows() && name.Length > 255)
                throw new IOException("A folder name cannot exceed 255 characters.");
            if (!FileSafety.IsValidFilename(name))
            {
                if (operation == "Create Folder")
                    throw new IOException($"Invalid folder name: {name}");
                return null;
            }
            var folder = Path.Combine(path, name);
            if (requireOrdinaryFolders && !HasLiteralTildeEntry(folder))
                return null;
            // Check just this entry, never a descendant of an unresolved reparse point.
            // The verbatim form avoids Win32 short-name expansion during .NET path normalization.
            var attributes = probe.Attributes(requireOrdinaryFolders && OperatingSystem.IsWindows() ? @"\\?\" + folder : folder);
            if (attributes?.HasFlag(FileAttributes.ReparsePoint) == true)
            {
                if (requireOrdinaryFolders)
                    throw new IOException($"{operation} requires an ordinary folder, not a link or other reparse point.");
                // Use the raw target: constructing a DirectoryInfo for it can normalize an unsafe path.
                if (!attributes.Value.HasFlag(FileAttributes.Directory) || probe.LinkTarget(folder) is not { } target)
                    return null;
                var targetPath = operation is not null ? NormalDriveSpelling(NormalizeDestination(target, path, probe, operation)) : NormalizePreviewFolder(target, path);
                var resolved = ResolveLocalPath(targetPath, probe, links + 1, operation);
                if (resolved is null || probe.Attributes(resolved) is not { } targetAttributes || !targetAttributes.HasFlag(FileAttributes.Directory))
                    return null;
                folder = resolved;
            }
            if (requireOrdinaryFolders && attributes?.HasFlag(FileAttributes.Directory) != true &&
                !(allowMissingFolders && attributes is null))
                return null;
            path = folder;
        }
        return path;
    }

    // The caller has verified the local parent. Enumeration matches stored names, not aliases.
    internal static bool HasLiteralTildeEntry(string path)
    {
        var name = Path.GetFileName(path);
        return !OperatingSystem.IsWindows() || !name.Contains('~') ||
            Directory.EnumerateFileSystemEntries(@"\\?\" + Path.GetDirectoryName(path)!, name,
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, MatchCasing = MatchCasing.CaseInsensitive })
            .Any(entry => Path.GetFileName(entry).Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    // Copy may create a missing leaf. An occupied leaf must use its stored name, not a DOS alias.
    // Call only after resolving the local parent.
    internal static FileAttributes? ReadLiteralFileAttributes(string path)
    {
        var attributes = FileSafety.ReadAttributes(path);
        if (attributes is not null && !HasLiteralTildeEntry(path))
            throw new IOException("Expected an ordinary file name, not a short-name alias.");
        return attributes;
    }

    private static bool IsVerifiedLocalRoot(string path, FolderProbe probe, string? operation)
    {
        if (!OperatingSystem.IsWindows())
            return true;
        if (path is not [var drive, ':', '\\'] || !char.IsAsciiLetter(drive))
            return false;
        const string volumePrefix = @"\Device\HarddiskVolume";
        if (probe.DriveMapping(path[..2]) is not { } target)
            return false;
        if (operation is not null && (target.StartsWith(@"\Device\Mup", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(@"\Device\LanmanRedirector", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(@"\Device\WebDavRedirector", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase)))
            throw NetworkFolder(operation);
        return target.StartsWith(volumePrefix, StringComparison.OrdinalIgnoreCase) &&
            target.Length > volumePrefix.Length && target[volumePrefix.Length..].All(char.IsAsciiDigit);
    }

    private static string? ReadDriveMapping(string drive)
    {
        // Inspect the mapping without opening the drive. SUBST and mapped drives are not native volumes.
        var mapping = new StringBuilder(1024);
        return QueryDosDevice(drive, mapping, mapping.Capacity) == 0 ? null : mapping.ToString().Split('\0')[0];
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "QueryDosDeviceW")]
    private static extern uint QueryDosDevice(string name, StringBuilder targetPath, int maxChars);

    private string? ResolveLocalFolder(string path, int links = 0)
    {
        if (_folders.TryGetValue(path, out var resolved))
            return resolved;
        if (links >= 40)
            throw new IOException("Too many directory links while resolving a selected file.");

        var parent = Path.GetDirectoryName(path);
        if (parent is null)
            return _folders[path] = IsLocalRoot(path) ? path : null;
        if (ResolveLocalFolder(parent, links) is not { } resolvedParent)
            return _folders[path] = null;
        var folder = Path.Combine(resolvedParent, Path.GetFileName(path));
        // A planned folder needn't exist yet; existing parent junctions still matter.
        // Inspect one link at a time; do not follow paths onto a network share for identity.
        var info = new DirectoryInfo(folder);
        if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return _folders[path] = info.ResolveLinkTarget(returnFinalTarget: false) is { } target
                ? ResolveLocalFolder(Path.TrimEndingDirectorySeparator(NormalDriveSpelling(target.FullName)), links + 1) : null;
        return _folders[path] = folder;
    }

    private static bool IsLocalRoot(string path) => !OperatingSystem.IsWindows() ||
        (path is [_, ':', '\\'] && new DriveInfo(path).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom);
}
