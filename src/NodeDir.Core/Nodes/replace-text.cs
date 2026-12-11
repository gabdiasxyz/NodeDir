using System.Text;

namespace NodeDir.Core;

internal static class ReplaceTextNode
{
    public const string Id = "replace-text";
    private const string Name = "Replace Text";
    private static readonly NodeParameter AttributeName = FileAttributeValues.NameParameter with { DefaultValue = "Text", Optional = true };
    private static readonly NodeParameter SkipUnchanged = new("skip-unchanged", "Skip Unchanged", PortType.Boolean, "false", Optional: true);

    public static NodeDefinition Definition { get; } = new(Id, Name,
        "Overwrite each selected file in place on Run using its named String attribute. Preview only plans the write.",
        PortType.Files, PortType.Files, [AttributeName, SkipUnchanged], Evaluate, HasEffects: true)
    { RowSequenceExpressions = new HashSet<string> { AttributeName.Id } };

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Replace Text.");

        var initialAttribute = context.HasSequenceExpression(AttributeName.Id) ? null : FileAttributeValues.ReadName(context, AttributeName);
        var varies = context.HasSequence(AttributeName.Id);
        var sequence = new ParameterReferences.Ordinals();
        var skipUnchanged = context.Value(SkipUnchanged) == "true";
        var preview = context.Preview;
        var token = context.CancellationToken;
        var diagnostics = new List<NodeDiagnostic>();
        var successful = new HashSet<int>();
        var deferredPaths = new List<string>();
        var unbounded = false;
        string? incomplete = null;
        var changed = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        for (var row = 0; row < input.Files.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            var path = input.Files[row];
            var number = sequence.Next(input.IsPlaceholderAt(row));
            if (input.IsPlaceholderAt(row))
            {
                if (input.IsFileVisibleAt(row))
                    diagnostics.Add(new(path, "A Watch Folder placeholder cannot be overwritten.", Skipped: true));
                continue;
            }
            string attribute;
            try
            {
                attribute = !varies || number == 0 && initialAttribute is not null
                    ? initialAttribute! : FileAttributeValues.ReadName(context, AttributeName, number, new(input, row));
            }
            catch (FormatException error)
            {
                diagnostics.Add(new(path, error.Message, Skipped: false));
                continue;
            }
            if (input.AttributeAt(attribute, row) is not string text)
            {
                diagnostics.Add(new(path, $"A String attribute named '{attribute}' is required.", Skipped: true));
                continue;
            }

            try
            {
                // An upstream plan already verified this destination. Its parents may not
                // exist on disk yet, so do not try to open them just to defer this row.
                if (preview is not null && input.IsFilePlannedAt(row) && context.IsCurrentFile(row) && !preview.IsVacated(path))
                {
                    DeferPlannedRow(path);
                    continue;
                }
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
                if (changed.Contains(key) || preview?.IsResolvedVacated(key) == true || (literal && !context.IsCurrentFile(row)))
                {
                    diagnostics.Add(new(path, "The selected file was changed by an earlier node or row.", Skipped: true));
                    continue;
                }

                if (planned)
                {
                    DeferPlannedRow(path);
                    continue;
                }

                if (!literal)
                    throw new IOException("Expected an existing file by its ordinary name, not a short-name alias.");
                if (text.Contains('\0'))
                    throw new IOException("Replacement text cannot contain NUL characters.");
                if (!VerifyAndReplace(key, text, preview is not null, skipUnchanged, token, context.Journal))
                    continue;
                successful.Add(row);
                changed.Add(key);
            }
            catch (PreviewDeferredException error) when (preview is not null)
            {
                unbounded = true;
                incomplete ??= error.Message;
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
        var result = input.AsSelection().WithoutNotice();
        var other = preview is null ? 0 : successful.Count(row => !Path.GetExtension(input.Files[row]).Equals(".txt", StringComparison.OrdinalIgnoreCase));
        result = result with
        {
            Error = incomplete, PreviewDeferred = incomplete is not null,
            DeferredMutationPaths = incomplete is not null && !unbounded ? deferredPaths : null,
            Warning = other == 0 ? null : other == 1 ? "1 non-.txt file will be overwritten on Run." : $"{other} non-.txt files will be overwritten on Run.",
            Effect = new(Name, "overwritten", successful.Count, diagnostics),
            InvalidatedPaths = successful.Order().Select(row => input.Files[row]).ToArray(),
            SelectionEpoch = null,
            FileEpochs = Enumerable.Range(0, input.Files.Count).Select(row => successful.Contains(row)
                ? context.CurrentEpoch + 1 : input.FileEpochAt(row, context.FileSelectionEpoch)).ToArray()
        };
        if (preview is null || successful.Count == 0)
            return result;
        // An overwrite creates a new display version at the same path. Sibling
        // exports of the old version must not inherit this write or a later removal.
        result = result with { PreviewOccurrences = Enumerable.Range(0, input.Files.Count)
            .Select(row => successful.Contains(row) ? new PreviewFileOccurrence() : input.PreviewOccurrenceAt(row)).ToArray() };
        return PreviewFileEffects.Mark(result, Enumerable.Range(0, input.Files.Count)
            .Select(row => successful.Contains(row) ? PreviewFileEffect.Changed : PreviewFileEffect.None).ToArray());

        void DeferPlannedRow(string path)
        {
            deferredPaths.Add(path);
            incomplete ??= "Replace Text needs the planned files to exist to verify the overwrite. Use Run to see the complete results.";
        }
    }

    private static bool VerifyAndReplace(string path, string text, bool preview, bool skipUnchanged, CancellationToken token, DebugFileJournal? journal)
    {
        var folder = Path.GetDirectoryName(path)!;
        using var parentGuard = journal?.VerifyParent(path, allowLiteralTildes: true);
        var directoryId = OperatingSystem.IsWindows() ? FileIdentity.ReadDirectory(folder) : default;
        FileIdentity.Witness witness = default;
        DebugFileJournal.Stamp debugWitness = default;
        var temporary = Path.Combine(folder, $".nodedir-{Guid.NewGuid():N}.tmp");
        var staged = false;
        try
        {
            using (var source = OpenWritableText(path, out witness))
            {
                var encoding = FileContentReader.DetectTextEncoding(source);
                using var reader = new StreamReader(source, encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                var buffer = new char[4096];
                int count, compared = 0;
                var same = skipUnchanged;
                while ((count = reader.Read(buffer)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (buffer.AsSpan(0, count).Contains('\0'))
                        throw new IOException("The file contains NUL characters; expected a text file.");
                    if (same)
                    {
                        same = count <= text.Length - compared && buffer.AsSpan(0, count).SequenceEqual(text.AsSpan(compared, count));
                        if (same) compared += count;
                    }
                }
                if (same && compared == text.Length)
                    return false;
                // Validate the replacement in Preview too (e.g. a String split inside a surrogate pair).
                _ = encoding.GetByteCount(text);
                if (!preview)
                {
                    if (journal is not null)
                    {
                        debugWitness = journal.StageReplacement(path, temporary, source.SafeFileHandle);
                        staged = true;
                    }
                    using var stream = new FileStream(temporary, journal is null ? FileMode.CreateNew : FileMode.Truncate, FileAccess.Write, FileShare.None);
                    staged = true;
                    using (var writer = new StreamWriter(stream, encoding, leaveOpen: true))
                        writer.Write(text);
                    stream.Flush(flushToDisk: true);
                }
            }

            token.ThrowIfCancellationRequested();
            if (preview)
            {
                // The read handle deliberately denies delete sharing. Close it before testing replacement access.
                FileIdentity.CheckPreviewDeleteSharing(path);
                return true;
            }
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
                if (journal is null) File.Replace(temporary, path, destinationBackupFileName: null);
                else journal.Replace(path, temporary, debugWitness);
            }
            else
            {
                // Windows is the Desktop target; on other hosts verify that the target still exists and is ordinary.
                using (OpenWritableText(path, out _)) { }
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
                File.Move(temporary, path, overwrite: true);
            }
            staged = false;
            return true;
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
}
