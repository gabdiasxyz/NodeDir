using System.Text;

namespace NodeDir.Core;

internal static class ProjectInputs
{
    internal static string Name(string label)
    {
        var result = new StringBuilder();
        var depth = 0;
        var gap = false;
        foreach (var c in label)
        {
            if (c == '(') { depth++; continue; }
            if (c == ')' && depth > 0) { depth--; continue; }
            if (depth > 0) continue;
            if (char.IsWhiteSpace(c)) gap = result.Length > 0;
            else if (char.IsAsciiLetterOrDigit(c))
            {
                if (gap) result.Append('-');
                result.Append(char.ToLowerInvariant(c));
                gap = false;
            }
        }
        return result.ToString();
    }

    internal static NodeResult Parse(BoundaryPort port, string text, string folder, bool cli,
        Func<string, string?>? deferSelection = null, int snapshotEpoch = 0)
    {
        try
        {
            if (!port.Type.IsFileFlow())
            {
                if (port.Parameter?.AcceptsChoiceValue(text) == false)
                    throw new FormatException("Choose a supported option.");
                return new([], Scalar: TypedValue.Format(TypedValue.Parse(text, port.Type)));
            }
            var files = new List<string>();
            var roots = new List<string>();
            foreach (var operand in Paths(text, cli))
            {
                if (Path.IsPathRooted(operand) && !Path.IsPathFullyQualified(operand))
                    throw new IOException($"Use a project-relative or fully qualified path: {operand}");
                var path = FileEntryKeys.NormalizePreviewFolder(operand, folder, allowLiteralTildes: true);
                if (deferSelection?.Invoke(path) is { } reason)
                    return new([], reason) { PreviewDeferred = true };
                var parent = Path.GetDirectoryName(path) ?? path;
                var (_, key) = FileEntryKeys.GetLocalDestination(parent, folder, preview: false, "Input", requireOrdinaryFolders: true);
                using var parentScope = new ArchiveFiles.DirectoryScope(key, create: false);
                if (DebugFileJournal.IsInsideCache(path))
                    throw new IOException("Files inside the Debug cache are not selectable.");
                var ioPath = OperatingSystem.IsWindows() ? @"\\?\" + path : path;
                if (!FileSafety.IsValidFilename(Path.GetFileName(path)) || !FileEntryKeys.HasLiteralTildeEntry(path) ||
                    FileSafety.ReadAttributes(ioPath) is not { } attributes || (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    throw new IOException($"Not an ordinary local file or folder: {operand}");
                if (!attributes.HasFlag(FileAttributes.Directory))
                {
                    files.Add(path);
                    roots.Add(parent);
                    continue;
                }
                using var folderScope = new ArchiveFiles.DirectoryScope(path, create: false);
                foreach (var file in Directory.EnumerateFiles(ioPath, "*", new EnumerationOptions
                {
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Device,
                    IgnoreInaccessible = false
                }).Order(StringComparer.Ordinal))
                {
                    files.Add(Path.Combine(path, Path.GetFileName(file)));
                    roots.Add(path);
                }
            }
            // CLI selections are captured before evaluation; runtime literals use the read's epoch.
            var selection = new NodeResult(files.ToArray()) { FileRoots = roots.ToArray(), SelectionEpoch = snapshotEpoch };
            return port.Type == PortType.Files ? selection : new([]) { Groups = [new(port.Label, selection) { Epoch = snapshotEpoch }] };
        }
        catch (Exception error) when (error is FormatException || FileSafety.IsFileError(error))
        {
            return new([], $"Input '{port.Label}': {error.Message}");
        }
    }

    internal static string RebaseFileList(string text, string source, string target)
    {
        try
        {
            return string.Join(' ', Paths(text, cli: false).Select(path =>
            {
                if (!Path.IsPathFullyQualified(path))
                {
                    var absolute = FileEntryKeys.NormalizePreviewFolder(path, source, allowLiteralTildes: true);
                    path = ProjectPaths.LexicalPath(target, absolute, Path.GetRelativePath);
                }
                return path.Any(char.IsWhiteSpace) ? $"\"{path}\"" : path;
            }));
        }
        catch (Exception error) when (error is FormatException || FileSafety.IsFileError(error))
        {
            throw new InvalidDataException($"Fix the Input default file list before moving this project: {error.Message}", error);
        }
    }

    private static IEnumerable<string> Paths(string text, bool cli)
    {
        var value = new StringBuilder();
        var quoted = false;
        var started = false;
        foreach (var c in text)
        {
            if (c == '"') { quoted = !quoted; started = true; }
            else if (!quoted && (cli ? c == ',' : char.IsWhiteSpace(c)))
            {
                if (cli || started) yield return Finish();
            }
            else { value.Append(c); started = true; }
        }
        if (quoted) throw new FormatException("Unclosed double quote in path list.");
        if (started || cli) yield return Finish();

        string Finish()
        {
            var path = cli ? value.ToString().Trim() : value.ToString();
            value.Clear();
            started = false;
            return path.Length > 0 ? path : throw new FormatException("An input path cannot be empty.");
        }
    }
}
