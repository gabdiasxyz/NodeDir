using System.Text;

namespace NodeDir.Core;

internal static class WriteTextFileNode
{
    internal const string Id = "write-text-file";
    private const string Name = "Write Text File";
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static NodeDefinition Definition { get; } = new(Id, Name, "Create a new UTF-8 file without overwriting; the parent folder must already exist",
        null, PortType.Files, [new("value", "DESTINATION PATH", PortType.String, "", Optional: true, IsFilePath: true),
            new("contents", "CONTENTS", PortType.String, "", Optional: true, Multiline: true)], Evaluate, HasEffects: true);

    private static NodeResult Evaluate(NodeContext context)
    {
        var (path, parent) = ArchiveFiles.FileDestination(context, context.Value("value"), Name);
        context.CheckWatchDestination?.Invoke(parent);
        var existingParent = ArchiveFiles.CheckFolder(parent, context.Preview);
        if (existingParent != parent && context.Preview?.IsPlannedFolder(parent) != true)
            throw new DirectoryNotFoundException($"The destination folder does not exist: {parent}");
        ArchiveFiles.RequireVacantFile(path, context.Preview);
        if (DebugFileJournal.IsInsideCache(parent))
            throw new IOException("Write Text File cannot write inside the Debug cache.");
        var text = context.Value("contents");
        _ = Utf8.GetByteCount(text);
        var token = context.CancellationToken;
        token.ThrowIfCancellationRequested();
        if (context.Preview is { } preview)
        {
            ArchiveFiles.ReserveFile(preview, path);
            var planned = new NodeResult([path])
            {
                PlannedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path }, Effect = new(Name, "created", 1, [])
            };
            return PreviewFileEffects.Mark(planned.WithFileRoot(parent), [PreviewFileEffect.Destination]);
        }

        using var stage = new ArchiveFiles.Staging(parent);
        string staged;
        using (var stream = stage.Create(out staged))
        using (var writer = new StreamWriter(stream, Utf8))
            writer.WriteAsync(text.AsMemory(), token).GetAwaiter().GetResult();
        using var published = stage.Publish(staged, path, parent, [], protect: false, token);
        return new NodeResult([path]) { Effect = new(Name, "created", 1, []) }.WithFileRoot(parent);
    }
}