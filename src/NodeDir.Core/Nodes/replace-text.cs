using System.Text;

namespace NodeDir.Core;

internal static class ReplaceTextNode
{
    public const string Id = "replace-text";
    private const string Name = "Replace Text";
    private static readonly NodeParameter AttributeName = FileAttributeValues.NameParameter with { DefaultValue = "Text", Optional = true };

    public static NodeDefinition Definition { get; } = new(Id, Name,
        "Overwrite each selected file in place on Run using its named String attribute. Preview only plans the write.",
        PortType.Files, PortType.Files, [AttributeName], Evaluate, HasEffects: true);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Replace Text.");

        var attribute = FileAttributeValues.ReadName(context, AttributeName);
        var preview = context.Preview;
        var token = context.CancellationToken;
        var diagnostics = new List<NodeDiagnostic>();
        var successful = new List<int>();
        var changed = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        for (var row = 0; row < input.Files.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            var path = input.Files[row];
            if (input.IsPlaceholderAt(row))
            {
                if (input.IsFileVisibleAt(row))
                    diagnostics.Add(new(path, "A Watch Folder placeholder cannot be overwritten.", Skipped: true));
                continue;
            }
            if (input.AttributeAt(attribute, row) is not string text)
            {
                diagnostics.Add(new(path, $"A String attribute named '{attribute}' is required.", Skipped: true));
                continue;
            }

            try
            {
                var name = Path.GetFileName(path);
                if (name.Length == 0 || !FileSafety.IsValidFilename(name))
                    throw new IOException("Expected an ordinary file name.");
                var (_, folder) = FileEntryKeys.GetLocalDestination(Path.GetDirectoryName(path)!, context.PathBase,
                    preview is not null, Name, requireOrdinaryFolders: true);
                context.CheckWatchDestination?.Invoke(folder);
                var key = Path.Combine(folder, name);
                var planned = preview is not null && (input.IsFilePlannedAt(row) || preview.ContainsResolvedFile(key));
                // Verify the leaf before the selection lookup can normalize a possible short name.
                var literal = FileEntryKeys.HasLiteralTildeEntry(key);
                if (changed.Contains(key) || preview?.IsResolvedVacated(key) == true || (literal && context.IsCurrent?.Invoke(path) == false))
                {
                    diagnostics.Add(new(path, "The selected file was changed by an earlier node or row.", Skipped: true));
                    continue;
                }

                if (planned)
                    throw new PreviewDeferredException("Replace Text needs the planned files to exist to verify that they can be overwritten. Use Run to replace their contents.");

                if (!literal)
                    throw new IOException("Expected an existing file by its ordinary name, not a short-name alias.");
                if (text.Contains('\0'))
                    throw new IOException("Replacement text cannot contain NUL characters.");
                VerifyAndReplace(key, text, preview is not null, token);
                successful.Add(row);
                changed.Add(key);
            }
            catch (DecoderFallbackException)
            {
                diagnostics.Add(new(path, "The file is not valid UTF-8 or BOM-marked UTF-16/UTF-32 text.", Skipped: false));
            }
            catch (Exception error) when (error is not PreviewDeferredException && FileSafety.IsFileError(error))
            {
                diagnostics.Add(new(path, error.Message, Skipped: false));
            }
        }

        if (preview is not null)
            foreach (var key in changed)
                preview.MarkContentChange(key);
        var result = input.SelectRows(successful).AsSelection();
        var other = preview is null ? 0 : result.Files.Count(path => !Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase));
        return result with
        {
            Warning = other == 0 ? null : other == 1 ? "1 non-.txt file will be overwritten on Run." : $"{other} non-.txt files will be overwritten on Run.",
            Effect = new(Name, "overwritten", successful.Count, diagnostics),
            InvalidatedPaths = result.Files,
            // The same displayed paths now name replacement entries, not the input snapshot.
            SelectionEpoch = null
        };
    }

    private static void VerifyAndReplace(string path, string text, bool preview, CancellationToken token)
    {
        var folder = Path.GetDirectoryName(path)!;
        var directoryId = OperatingSystem.IsWindows() ? FileIdentity.ReadDirectory(folder) : default;
        FileIdentity.Witness witness = default;
        var temporary = Path.Combine(folder, $".nodedir-{Guid.NewGuid():N}.tmp");
        var staged = false;
        try
        {
            using (var source = OpenWritableText(path, out witness))
            {
                var encoding = DetectEncoding(source);
                using var reader = new StreamReader(source, encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                var buffer = new char[4096];
                int count;
                while ((count = reader.Read(buffer)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (buffer.AsSpan(0, count).Contains('\0'))
                        throw new IOException("The file contains NUL characters; expected a text file.");
                }
                // Validate the replacement in Preview too (e.g. a String split inside a surrogate pair).
                _ = encoding.GetByteCount(text);
                if (preview)
                    return;
                using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                staged = true;
                using (var writer = new StreamWriter(stream, encoding, leaveOpen: true))
                    writer.Write(text);
                stream.Flush(flushToDisk: true);
            }

            token.ThrowIfCancellationRequested();
            _ = FileEntryKeys.GetLocalDestination(folder, folder, preview: false, Name, requireOrdinaryFolders: true);
            if (OperatingSystem.IsWindows())
            {
                if (FileIdentity.ReadDirectory(folder) != directoryId)
                    throw new IOException("The parent folder changed before the replacement could be committed.");
                if (!FileEntryKeys.HasLiteralTildeEntry(path))
                    throw new IOException("The file changed before the replacement could be committed.");
                using (OpenWritableText(path, out var current))
                    if (current != witness)
                        throw new IOException("The file changed before the replacement could be committed.");
                File.Replace(temporary, path, destinationBackupFileName: null);
            }
            else
            {
                // Windows is the Desktop target; on other hosts verify that the target still exists and is ordinary.
                using (OpenWritableText(path, out _)) { }
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
                File.Move(temporary, path, overwrite: true);
            }
            staged = false;
        }
        finally
        {
            if (staged)
                File.Delete(temporary);
        }
    }

    private static FileStream OpenWritableText(string path, out FileIdentity.Witness witness)
    {
        witness = default;
        ValidateAttributes(FileSafety.ReadAttributes(path), path);
        if (!OperatingSystem.IsWindows())
            return new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var handle = FileIdentity.OpenForRead(path);
        try
        {
            ValidateAttributes(File.GetAttributes(handle), path);
            witness = FileIdentity.Read(handle);
            return new(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void ValidateAttributes(FileAttributes? attributes, string path)
    {
        if (attributes is null)
            throw new FileNotFoundException("The selected file no longer exists.", path);
        if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Expected an ordinary file, not a directory or link.");
        if (attributes.Value.HasFlag(FileAttributes.ReadOnly))
            throw new IOException("The selected file is read-only.");
    }

    private static Encoding DetectEncoding(FileStream source)
    {
        Span<byte> bytes = stackalloc byte[4];
        var length = 0;
        int read;
        while (length < bytes.Length && (read = source.Read(bytes[length..])) > 0)
            length += read;
        var prefix = bytes[..length];
        Encoding encoding = prefix switch
        {
            [0xff, 0xfe, 0x00, 0x00] => new UTF32Encoding(false, true, true),
            [0x00, 0x00, 0xfe, 0xff] => new UTF32Encoding(true, true, true),
            [0xff, 0xfe, ..] => new UnicodeEncoding(false, true, true),
            [0xfe, 0xff, ..] => new UnicodeEncoding(true, true, true),
            [0xef, 0xbb, 0xbf, ..] => new UTF8Encoding(true, true),
            _ => new UTF8Encoding(false, true)
        };
        // The reader will skip this encoding's preamble; start at the original offset.
        source.Position = 0;
        return encoding;
    }
}
