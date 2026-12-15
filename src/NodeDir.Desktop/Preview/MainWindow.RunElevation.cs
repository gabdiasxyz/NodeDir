using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace NodeDir.Desktop;

internal sealed class RunElevation(bool isElevated, Func<string> editorPath, Action<ProcessStartInfo> start,
    TimeSpan? handoffTimeout = null)
{
    internal const string OpenArgument = "--administrator-open";
    internal const string OpenAfterToolFailureArgument = "--administrator-open-after-tool-failure";
    internal const string EventPrefix = @"Local\NodeDir-Administrator-";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    internal bool IsElevated { get; } = isElevated;

    internal static bool IsTransferCapability(string name) => name.StartsWith(EventPrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(name[EventPrefix.Length..], "N", out var nonce) && name == EventPrefix + nonce.ToString("N");

    internal static bool HasTransferArgument(string[] args) => args is [OpenArgument or OpenAfterToolFailureArgument, ..];

    internal static bool IsTransferRequest(string[]? args) =>
        args is [OpenArgument or OpenAfterToolFailureArgument, _, var capability] && IsTransferCapability(capability);

    internal static bool AcceptTransfer(string capability, Action openProject)
    {
        // The grant keeps the child from exposing an editable tab if the source times out or changed.
        // Hold both handles, but only acknowledge after validating and loading the actual document.
        using var grant = EventWaitHandle.OpenExisting(capability + "-grant");
        using var loaded = EventWaitHandle.OpenExisting(capability);
        openProject();
        loaded.Set();
        return grant.WaitOne(DefaultTimeout);
    }

    internal static RunElevation ForCurrentProcess()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator), CurrentEditorPath, info =>
        {
            using var editor = Process.Start(info) ?? throw new InvalidOperationException("Windows did not start the administrator editor.");
        });
    }

    private static string CurrentEditorPath()
    {
        var assembly = typeof(MainWindow).Assembly.Location;
        var process = Environment.ProcessPath;
        const string message = "Start NodeDir from its desktop executable to request administrator privileges.";
        // Use the actual process image, never an executable picked by a project or resolved via PATH.
        if (process is null || !Path.IsPathFullyQualified(process))
            throw new InvalidOperationException(message);
        if (assembly.Length == 0)
        {
            // The SDK bundle has no Assembly.Location; its base is the apphost directory.
            if (!ReferenceEquals(System.Reflection.Assembly.GetEntryAssembly(), typeof(MainWindow).Assembly) ||
                !string.Equals(process, Path.Combine(AppContext.BaseDirectory, "NodeDir.exe"), StringComparison.OrdinalIgnoreCase) ||
                process.Length <= 3 || !char.IsAsciiLetter(process[0]) || process[1] != ':' || process[2] != '\\')
                throw new InvalidOperationException(message);

            _ = Core.FileEntryKeys.GetLocalDestination(Path.GetDirectoryName(process)!, process[..3], preview: false,
                operation: "Administrator editor", requireOrdinaryFolders: true);
            if (!Core.FileEntryKeys.HasLiteralTildeEntry(process) ||
                (File.GetAttributes(@"\\?\" + process) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidOperationException(message);
        }
        else if (!string.Equals(process, Path.ChangeExtension(assembly, ".exe"), StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(process, Path.Combine(Path.GetDirectoryName(assembly)!, "NodeDir.exe"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(message);
        return process;
    }

    internal static void RequireLocalProject(string path)
    {
        const string message = "Choose a saved .ndir file on a local drive, not a network, device, or linked path.";
        if (path.Length <= 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            !string.Equals(Path.GetExtension(path), ".ndir", StringComparison.OrdinalIgnoreCase) ||
            !path[3..].Split('\\').All(name => name.Length > 0 && Core.FileSafety.IsValidFilename(name)))
            throw new IOException(message);
        // Verify the native drive and each parent before probing the project file itself.
        var folder = Path.GetDirectoryName(path)!;
        _ = Core.FileEntryKeys.GetLocalDestination(folder, path[..3], preview: false,
            operation: "Administrator handoff", requireOrdinaryFolders: true);
        if (!Core.FileEntryKeys.HasLiteralTildeEntry(path) ||
            (File.GetAttributes(@"\\?\" + path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException(message);
    }

    internal async Task OpenEditor(string projectPath, Func<Task<bool>> releaseSource, bool afterToolFailure = false)
    {
        RequireLocalProject(projectPath);
        var executable = editorPath();
        var capability = EventPrefix + Guid.NewGuid().ToString("N");
        using var loaded = new EventWaitHandle(false, EventResetMode.ManualReset, capability, out var createdLoaded);
        // Only one startup can consume the grant, even if the same arguments are replayed.
        using var grant = new EventWaitHandle(false, EventResetMode.AutoReset, capability + "-grant", out var createdGrant);
        if (!createdLoaded || !createdGrant)
            throw new InvalidOperationException("Could not create a private administrator handoff.");
        // Elevate only the trusted editor. These arguments can open a project, never run it.
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = true,
            Verb = "runas",
            ArgumentList = { afterToolFailure ? OpenAfterToolFailureArgument : OpenArgument, projectPath, capability }
        };
        var timeout = handoffTimeout ?? DefaultTimeout;
        var elapsed = Stopwatch.StartNew();
        try
        {
            await Task.Run(() => start(info)).WaitAsync(timeout);
            var remaining = timeout - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero || !await Task.Run(() => loaded.WaitOne(remaining)) || elapsed.Elapsed >= timeout)
                throw new TimeoutException();
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("The administrator editor did not confirm opening the project in time. The original tab was kept.");
        }
        if (!await releaseSource())
            throw new InvalidOperationException("The original project could not be transferred safely. Its tab was not closed by the handoff.");
        grant.Set();
    }
}

public partial class MainWindow
{
    private const string RestartAfterToolFailure = "Start Run manually in the administrator editor after reviewing any earlier changes. The workflow was not restarted.";
    private readonly RunElevation _runElevation;
    private bool _confirmingAdministratorRun;
    private bool _openingAdministratorProject;
    private ProjectTab? _administratorTransferTab;
    internal bool AdministratorTransferAccepted { get; private set; }

    private void InitializeStartupProject(string[]? args)
    {
        if (_runElevation.IsElevated && RunElevation.IsTransferRequest(args))
        {
            try
            {
                ProjectTab? project = null;
                var path = args![1];
                var capability = args[2];
                if (RunElevation.AcceptTransfer(capability, () =>
                    {
                        RunElevation.RequireLocalProject(path);
                        project = LoadProjectTab(path);
                    }))
                {
                    AddProject(project!);
                    if (args[0] == RunElevation.OpenAfterToolFailureArgument)
                        AppendTerminalLine(project!, RestartAfterToolFailure);
                    AdministratorTransferAccepted = true;
                    return;
                }
            }
            catch (Exception error) when (error is WaitHandleCannotBeOpenedException || IsDocumentError(error))
            {
                // Do not show an elevated editor on the strength of startup arguments alone.
                Trace.TraceWarning("NodeDir administrator handoff refused: {0}", error.Message);
            }
        }
        AddProject(new ProjectTab("Untitled", new WorkflowGraph()));
    }

    private async Task OpenWithAdministratorPrivileges(ProjectTab? stoppedRun = null)
    {
        const string title = "Open with Administrator Privileges";
        if (_runElevation.IsElevated || _openingAdministratorProject || _confirmingClose || _active is not { } tab ||
            (stoppedRun is not null && stoppedRun != tab))
            return;

        _openingAdministratorProject = true;
        try
        {
            if (!CanHandOff() || !IdleForTransfer())
                return;
            CommitFocusedFieldEdit();
            if (tab.Dirty || tab.Path is null)
            {
                if (!MessageDialog.OptIn(this, title,
                    $"Save {tab.Name} before moving it to an administrator editor? The project will not run automatically.", "Save") ||
                    _active != tab || !CanHandOff() || !IdleForTransfer() || !SaveProject(tab))
                {
                    if (stoppedRun is not null && CanHandOff())
                        AppendTerminalLine(tab, "The project was not transferred to the administrator editor.");
                    return;
                }
            }
            if (_active != tab || !CanHandOff() || !IdleForTransfer() || tab.Dirty || tab.Path is not { } path)
                return;

            var (graph, revision, options) = (tab.Graph, tab.Revision, tab.Options);
            _administratorTransferTab = tab;
            ShowPreview();
            await _runElevation.OpenEditor(path, async () =>
                CanHandOff() && !_confirmingClose && tab.Watcher is null && tab.Journal is null &&
                !tab.Dirty && tab.Path == path && tab.Graph == graph && tab.Revision == revision && tab.Options == options &&
                await CloseProjectAsync(tab, transferred: true), afterToolFailure: stoppedRun is not null);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) // ERROR_CANCELLED
        {
            ReportTransferError("Windows elevation was declined. The administrator editor was not opened.");
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException || IsDocumentError(error))
        {
            ReportTransferError(error.Message);
        }
        finally
        {
            _administratorTransferTab = null;
            _openingAdministratorProject = false;
            if (!_watchWindowClosed)
                ShowPreview();
        }

        bool CanHandOff() => !_watchWindowClosed && _projects.Contains(tab) && !tab.Closing && !_closingDebug;

        void ReportTransferError(string message)
        {
            if (_watchWindowClosed)
                return;
            ReportErrors(title, [message]);
            if (stoppedRun is not null && _projects.Contains(tab))
                AppendTerminalLine(tab, message);
        }

        bool IdleForTransfer()
        {
            var reason = tab.DebugPending || tab.DebugRestoring ? "Undo pending Debug Mode file operations and disable Debug Mode" :
                tab.Watcher is not null ? "Stop Watch Folder" : tab.Journal is not null ? "Disable Debug Mode" :
                _running ? "Wait for Run to finish" : null;
            if (reason is null)
                return true;
            ReportErrors(title, [$"{reason} before moving this project."]);
            return false;
        }
    }

    private bool PrepareAdministratorRun(ProjectTab tab, bool watching, bool hasOpenWith)
    {
        var unsupported = tab.Journal is not null ? "Debug Mode" : watching ? "Watch Folder" : hasOpenWith ? "Open With" : null;
        if (unsupported is not null)
        {
            ReportFailure($"Running with administrator privileges is not supported with {unsupported}. No workflow was started.");
            return false;
        }

        var project = tab.Path ?? tab.Name;
        var revision = tab.Revision;
        var options = tab.Options;
        var message = $"Run the current snapshot of this project with administrator privileges?{Environment.NewLine}{project}{Environment.NewLine}{Environment.NewLine}Only approve if you trust the entire workflow. Any current unsaved edits are included. This approval applies only to this Run.";
        _confirmingAdministratorRun = true;
        try
        {
            var approved = MessageDialog.OptIn(this, "Run project as administrator", message, "Run as administrator");
            if (_watchWindowClosed || _active != tab || !_projects.Contains(tab) || tab.Closing || _closingDebug)
                return false;
            if (!approved)
            {
                AppendTerminalLine(tab, "Run canceled: administrator privileges were not approved.");
                return false;
            }
            if (tab.Revision != revision || tab.Options != options || (tab.Path ?? tab.Name) != project)
            {
                ReportFailure("The project changed during confirmation. Review it and choose Run again.");
                return false;
            }
            return true; // Run the captured graph and folder, not a reloaded project.
        }
        finally { _confirmingAdministratorRun = false; }

        void ReportFailure(string error)
        {
            ReportErrors("Run", [error]);
            AppendTerminalLine(tab, error);
        }
    }
}
