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
        Evaluate, HasEffects: true);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Open With.");

        var application = OpenWithAuthorization.ApplicationPath(context.Value(Application));
        var preview = context.Preview;
        var authorization = context.OpenWith;
        if (preview is null)
        {
            if (authorization?.CanConsider(application) != true)
                return new([], $"Open With requires explicit approval for '{application}'.");
            VerifyFile(application, "Application");
        }

        var selected = new List<int>();
        var diagnostics = new List<NodeDiagnostic>();
        var launchApproved = false;
        for (var row = 0; row < input.Files.Count; row++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var path = input.Files[row];
            if (input.IsPlaceholderAt(row))
            {
                if (input.IsFileVisibleAt(row))
                    diagnostics.Add(new(path, "A Watch Folder placeholder cannot be opened.", Skipped: true));
                continue;
            }

            string document;
            try
            {
                document = OpenWithAuthorization.OrdinaryAbsolutePath(path, "Document");
                if (NonDocuments.Contains(Path.GetExtension(document)))
                    throw new IOException("Executable files, scripts, and shortcuts are not supported as documents.");
                VerifyDocument(row, document);
            }
            catch (Exception error) when (FileSafety.IsFileError(error))
            {
                diagnostics.Add(new(path, error.Message, Skipped: true));
                continue;
            }

            if (preview is null)
            {
                if (!launchApproved)
                {
                    if (!authorization!.Allows(application, context.CancellationToken))
                        return new([], $"Open With requires explicit approval for '{application}'.");
                    // The executable and the pending document may both have changed during consent.
                    VerifyFile(application, "Application");
                    launchApproved = true;
                    context.CancellationToken.ThrowIfCancellationRequested();
                    try
                    {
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
            preview is not null ? $"Preview only: {selected.Count} would open with '{application}'." : null) with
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
