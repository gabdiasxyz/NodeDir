using System.Text.RegularExpressions;
using NodeDir.Core;

internal sealed class ProjectWorkspace
{
    private static readonly char[] Separators = ['/', '\\'];
    private static readonly Regex DeviceName = new(@"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly string _drive;
    private readonly string[] _rootParts;
    private readonly object _rootGate = new();
    private (string Volume, WorkspaceDirectory.FileId Id)? _authorizedRoot;

    public string Root { get; }

    public ProjectWorkspace(string folder)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Workspace project access requires a local Windows NTFS volume.");
        if (string.IsNullOrWhiteSpace(folder) || folder.StartsWith("//", StringComparison.Ordinal) ||
            folder.StartsWith('\\') || Path.IsPathRooted(folder) && !Path.IsPathFullyQualified(folder))
            throw new IOException("Use an ordinary local workspace directory.");
        Root = Path.TrimEndingDirectorySeparator(ProjectPaths.LexicalPath(folder, Environment.CurrentDirectory, Path.GetFullPath));
        var drive = Path.GetPathRoot(Root)!;
        if (drive.Length != 3 || !char.IsAsciiLetter(drive[0]) || drive[1] != ':')
            throw new IOException("Use an ordinary local workspace directory.");
        _drive = drive;
        _rootParts = Root[drive.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in _rootParts)
            CheckComponent(part);
    }

    public void Revalidate()
    {
        using var directory = VerifiedRoot();
    }

    public ProjectDocument Read(string path)
    {
        var components = Resolve(path);
        using var directory = OpenParent(components);
        using var file = directory.ReadFile(components[^1]);
        var (json, revision) = ProjectFile.ReadDocument(file);
        return new(json, revision);
    }

    public ProjectRevision Write(string path, string json, string? expectedRevision)
    {
        var components = Resolve(path);
        using var directory = OpenParent(components);
        var leaf = components[^1];
        if (expectedRevision is not null && leaf.Contains('~'))
        {
            // Obtain the long slot name before locking. Reopen it under the lock to get the
            // current verified bytes; never publish to a short alias as a new filename.
            using var original = directory.ReadFile(leaf);
            leaf = Path.GetFileName(WorkspaceDirectory.DosPath(original.SafeFileHandle));
            CheckComponent(leaf);
            CheckExtension(leaf);
        }
        string revision = null!;
        directory.WithProjectWriteLock(leaf, () =>
        {
            using var current = expectedRevision is null ? null : directory.ReadFile(leaf, composingUpdate: true);
            revision = ProjectFile.WriteDocument(json, expectedRevision, current,
                (bytes, _) => directory.Publish(leaf, bytes, current));
        });
        return new(revision);
    }

    private WorkspaceDirectory OpenRoot(string volume)
    {
        var directory = new WorkspaceDirectory(volume);
        try
        {
            foreach (var component in _rootParts)
                directory.Enter(component);
            return directory;
        }
        catch { directory.Dispose(); throw; }
    }

    private WorkspaceDirectory VerifiedRoot()
    {
        lock (_rootGate)
        {
            var volume = _authorizedRoot?.Volume ?? WorkspaceDirectory.FixedVolume(_drive);
            var directory = OpenRoot(volume);
            try
            {
                var id = directory.Identity;
                if (_authorizedRoot is { } original && id != original.Id)
                    throw new IOException("The authorized workspace directory changed. Restart with the intended workspace.");
                _authorizedRoot ??= (volume, id);
                return directory;
            }
            catch { directory.Dispose(); throw; }
        }
    }

    private WorkspaceDirectory OpenParent(string[] components)
    {
        var directory = VerifiedRoot();
        try
        {
            for (var i = 0; i < components.Length - 1; i++)
                directory.Enter(components[i]);
            return directory;
        }
        catch { directory.Dispose(); throw; }
    }

    private static string[] Resolve(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath) || Path.IsPathRooted(relativePath))
            throw new IOException("Use a workspace-relative .ndir path.");
        var components = relativePath.Split(Separators);
        foreach (var part in components)
            CheckComponent(part);
        CheckExtension(components[^1]);
        return components;
    }

    private static void CheckExtension(string leaf)
    {
        if (!Path.GetExtension(leaf).Equals(".ndir", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Project paths must end in .ndir.");
    }

    private static void CheckComponent(string part)
    {
        if (part.Length == 0 || part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            part.EndsWith('.') || part.EndsWith(' ') || DeviceName.IsMatch(part.Split('.')[0].TrimEnd()))
            throw new IOException("Path contains an unsupported component (traversal, stream, or device name).");
    }
}

internal sealed record ProjectDocument(string Json, string Revision);
internal sealed record ProjectRevision(string Revision);
internal sealed record ProjectValidation(bool Valid);
