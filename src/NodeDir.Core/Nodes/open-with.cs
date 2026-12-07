using System.ComponentModel;
using System.Diagnostics;

namespace NodeDir.Core;

internal static class OpenWithNode
{
    internal const string Id = "open-with";
    private const string Name = "Open With";
    internal const string Application = "application";
    private static readonly HashSet<string> NonDocuments = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".pif", ".dll", ".sys", ".cpl", ".msi", ".msp", ".msix", ".appx",
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta",
        ".sh", ".bash", ".zsh", ".py", ".pyw", ".rb", ".pl", ".lua", ".lnk", ".url", ".scf", ".reg"
    };

    internal static NodeParameter ApplicationParameter { get; } = new(Application, "Application", PortType.String, "", IsExecutable: true);

    public static NodeDefinition Definition { get; } = new(Id, Name,
        "Open each selected document in an explicitly approved local application. Preview only shows what would open.",
        PortType.Files, PortType.Files, [ApplicationParameter],
        Evaluate, HasEffects: true) { FileRowTemplates = new HashSet<string> { Application } };

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Open With.");

        var variesByRow = context.HasSequence(Application) || context.RowTemplates.ContainsKey(Application);
        var fixedApplication = variesByRow ? null : OpenWithAuthorization.ApplicationPath(context.Value(Application));
        var preview = context.Preview;
        var authorization = context.OpenWith;
        if (preview is null && fixedApplication is { } fixedPath)
        {
            if (authorization?.CanConsider(fixedPath) != true)
                return new([], $"Open With requires explicit approval for '{fixedPath}'.");
            VerifyFile(fixedPath, "Application");
        }

        var selected = new List<int>();
        var diagnostics = new List<NodeDiagnostic>();
        var approved = new HashSet<string>(StringComparer.Ordinal);
        var sequence = new ParameterReferences.Ordinals();
        for (var row = 0; row < input.Files.Count; row++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var path = input.Files[row];
            var number = sequence.Next(input.IsPlaceholderAt(row));
            if (input.IsPlaceholderAt(row))
            {
                if (input.IsFileVisibleAt(row))
                    diagnostics.Add(new(path, "A Watch Folder placeholder cannot be opened.", Skipped: true));
                continue;
            }

            string document, application;
            try
            {
                var operand = fixedApplication ?? context.ValueAt(Application, input, row, number);
                if (operand is null)
                    throw new IOException("No unambiguous Application value for the selected document.");
                application = fixedApplication ?? OpenWithAuthorization.ApplicationPath(operand);
                document = OpenWithAuthorization.OrdinaryAbsolutePath(path, "Document");
                if (NonDocuments.Contains(Path.GetExtension(document)))
                    throw new IOException("Executable files, scripts, and shortcuts are not supported as documents.");
                VerifyDocument(row, document);
            }
            catch (Exception error) when (error is FormatException || FileSafety.IsFileError(error))
            {
                diagnostics.Add(new(path, error.Message, Skipped: true));
                continue;
            }

            if (preview is null)
            {
                if (!approved.Contains(application))
                {
                    try
                    {
                        if (variesByRow && authorization?.CanConsider(application) == true)
                            VerifyFile(application, "Application");
                        if (authorization?.Allows(application, context.CancellationToken) != true)
                        {
                            var reason = $"Open With requires explicit approval for '{application}'.";
                            if (!variesByRow)
                                return new([], reason);
                            diagnostics.Add(new(path, reason, Skipped: true));
                            continue;
                        }
                        // The executable and the pending document may both have changed during consent.
                        VerifyFile(application, "Application");
                        approved.Add(application);
                        context.CancellationToken.ThrowIfCancellationRequested();
                        VerifyDocument(row, document);
                    }
                    catch (Exception error) when (FileSafety.IsFileError(error))
                    {
                        diagnostics.Add(new(path, error.Message, Skipped: true));
                        continue;
                    }
                }
                context.CancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var start = new ProcessStartInfo(application)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = Path.GetDirectoryName(application)!
                    };
                    start.ArgumentList.Add(document);
                    authorization!.Start(start);
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException || FileSafety.IsFileError(error))
                {
                    diagnostics.Add(new(path, error.Message, Skipped: false));
                    continue;
                }
            }
            selected.Add(row);
        }

        return context.SelectionRows(Enumerable.Range(0, input.Files.Count).ToArray(), selected,
            preview is null ? null : fixedApplication is { } withApplication
                ? $"Preview only: {selected.Count} would open with '{withApplication}'."
                : $"Preview only: {selected.Count} would open with their configured applications.") with
        {
            Effect = new(Name, preview is null ? "handed off" : "would open", selected.Count, diagnostics),
            FileEpochs = selected.Select(row => input.FileEpochAt(row, context.FileSelectionEpoch)).ToArray()
        };

        void VerifyDocument(int row, string document)
        {
            if (preview is null || !input.IsFilePlannedAt(row))
                VerifyFile(document, "Document");
            if (!context.IsCurrentFile(row) || preview?.IsResolvedVacated(document) == true)
                throw new IOException("The selected file was changed by an earlier node.");
        }
    }

    internal static void VerifyFile(string path, string role, string operation = Name)
    {
        var folder = Path.GetDirectoryName(path)!;
        FileEntryKeys.GetLocalDestination(folder, folder, preview: false, operation, requireOrdinaryFolders: true);
        if (!FileEntryKeys.HasLiteralTildeEntry(path) || FileSafety.ReadAttributes(path) is not { } attributes)
            throw new IOException($"{role} file does not exist: '{path}'.");
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException($"{role} must be an ordinary file, not a directory or link: '{path}'.");
    }
}
