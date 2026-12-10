using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows.Threading;
using System.Windows.Media;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private static readonly Geometry RunPlayGeometry = FrozenGeometry("M0,0 L9,6 0,12 Z");
    private static readonly Geometry RunStopGeometry = FrozenGeometry("M0,0 H9 V12 H0 Z");

    private static Geometry FrozenGeometry(string path)
    {
        var geometry = Geometry.Parse(path);
        geometry.Freeze();
        return geometry;
    }

    private readonly DispatcherTimer _watchAnimation = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private int _watchFrame;
    private bool _watchWindowClosed;
    private readonly SemaphoreSlim _openWithPrompt = new(1, 1);
    private readonly Action<ProcessStartInfo>? _openWithStart;
    private volatile bool _awaitingRunConsent;
    private bool _confirmingRunTool;
    private Task? _oneShotRun;

    private void ConfigureWatch()
    {
        _watchAnimation.Tick += (_, _) =>
        {
            _watchFrame = (_watchFrame + 1) % 3;
            UpdateWatchTitle();
        };
        Closed += (_, _) =>
        {
            _watchWindowClosed = true;
            _watchAnimation.Stop();
            // A forced WPF shutdown can ignore Closing cancellation.
            foreach (var tab in _projects)
                tab.Watcher?.Stop.Cancel();
        };
    }

    private async Task RunOrKill(ProjectTab tab)
    {
        if (_closingDebug || _confirmingAdministratorRun || _confirmingRunTool || tab.DebugRestoring || tab.Closing || tab == _administratorTransferTab)
            return;
        if (tab.Watcher is { } active)
        {
            if (tab.Journal is not null) await RestoreDebug(tab);
            else active.Stop.Cancel();
            ShowPreview();
            return;
        }
        if (tab.DebugPending)
        {
            await RestoreDebug(tab);
            return;
        }
        if (_openingAdministratorProject)
            return;
        if (tab.Options.AutomaticallyClearTerminal)
            ClearTerminal(tab);
        if (_projects.Any(other => other != tab && other.Journal is not null))
        {
            const string error = "Disable Debug Mode in the other project before running this one.";
            ReportErrors("Run", [error]);
            AppendTerminalLine(tab, error);
            return;
        }

        GraphData snapshot;
        string projectFolder;
        OpenWithAuthorization? openWith = null;
        ApprovedRunTools? approvedTools = null;
        bool watching;
        try
        {
            CommitFocusedFieldEdit();
            snapshot = tab.Graph.CaptureData();
            if (tab.Journal is not null && DebugFileJournal.ContainsTextWriter(snapshot))
            {
                ReportDebugFailure(tab, DebugFileJournal.TextWriterRefusal);
                ShowPreview();
                return;
            }
            projectFolder = ProjectFolder(tab);
            watching = WatchWorkflow.ContainsWatcher(snapshot);
            var hasOpenWith = OpenWithAuthorization.ContainsOpenWith(snapshot);
            var revision = tab.Revision;
            var project = tab.Path ?? tab.Name;
            if (RunToolAuthorization.ContainsRunTool(snapshot))
            {
                if (tab.Journal is not null)
                {
                    const string reason = "Run Tool cannot run in Debug Mode. No workflow was started.";
                    ReportErrors("Run", [reason]);
                    AppendTerminalLine(tab, reason);
                    return;
                }
                var executables = RunToolAuthorization.ConfiguredExecutables(snapshot);
                var scripts = RunToolAuthorization.ConfiguredPowerShellCommands(snapshot);
                var lines = Environment.NewLine;
                var scope = watching ? "this Watch session" : "this Run";
                var approve = watching ? "Allow and Watch" : "Allow and Run";
                var watchWarning = watching ? " Unless New Files Only is enabled, each arrival can process existing files again. " +
                    "Use {StagedOutput} or {StagedOutputFolder} to publish declared results into a watched folder. Keep all other tool writes outside watched folders." : "";
                _confirmingRunTool = true;
                try
                {
                    if (executables.Count > 0)
                    {
                        var message = $"Allow this project to run these local executables on the selected files?{lines}{project}{lines}{lines}" +
                            string.Join(lines, executables) + lines + lines +
                            $"The programs can change files and otherwise act with your permissions. Only approve if you trust the programs and this project's arguments. Approval applies only to {scope}." + watchWarning;
                        if (!_runElevation.IsElevated && !watching)
                            message += lines + lines +
                                "If Windows requires administrator privileges to start a tool, Run stops and Windows can open the administrator editor. Run never restarts automatically.";
                        if (!MessageDialog.OptIn(this, "Allow Run Tool", message, approve))
                        {
                            if (!_watchWindowClosed && _projects.Contains(tab))
                                AppendTerminalLine(tab, "Run canceled: Run Tool was not approved.");
                            return;
                        }
                        if (_watchWindowClosed || _active != tab || tab.Closing || tab == _administratorTransferTab)
                            return;
                    }
                    if (scripts.Count > 0)
                    {
                        var commands = string.Join(lines + lines, scripts.Select((script, index) => $"Command {index + 1}:{lines}{script}"));
                        var message = $"Allow Windows PowerShell to run these exact commands once per input file?{lines}{project}{lines}{lines}" +
                            $"PowerShell runs non-interactively from the project folder. Commands and programs resolved by the shell can change files and otherwise act with your permissions. Only approve if you trust this project and the commands it can resolve. Approval applies only to {scope}." + watchWarning + lines + lines + commands;
                        if (!MessageDialog.OptIn(this, "Allow Run Tool PowerShell Commands", message, approve))
                        {
                            if (!_watchWindowClosed && _projects.Contains(tab))
                                AppendTerminalLine(tab, "Run canceled: PowerShell commands were not approved.");
                            return;
                        }
                    }
                }
                finally { _confirmingRunTool = false; }
                if (_watchWindowClosed || _active != tab || tab.Closing || tab == _administratorTransferTab)
                    return;
                approvedTools = new(executables, scripts);
            }
            if (_runElevation.IsElevated && !PrepareAdministratorRun(tab, watching, hasOpenWith))
                return;
            if (tab.Journal is null && hasOpenWith)
            {
                var applications = OpenWithAuthorization.ConfiguredApplications(snapshot);
                if (applications.Count > 0)
                {
                    if (!_openWithPrompt.Wait(0))
                    {
                        AppendTerminalLine(tab, "Another Open With confirmation is pending. Resolve it before choosing Run again.");
                        return;
                    }
                    try
                    {
                        if (!MessageDialog.OptIn(this, "Allow Open With", OpenWithMessage(tab, watching, applications),
                            watching ? "Allow and Watch" : "Allow and Run"))
                        {
                            if (!_watchWindowClosed && _projects.Contains(tab))
                                AppendTerminalLine(tab, "Run canceled: Open With was not approved.");
                            return;
                        }
                    }
                    finally { _openWithPrompt.Release(); }
                }
                if (_watchWindowClosed || _active != tab || tab.Closing || tab == _administratorTransferTab)
                    return;
                openWith = _openWithStart is null ? OpenWithAuthorization.ForSession(applications, ApproveResolved)
                    : new OpenWithAuthorization(applications, _openWithStart, ApproveResolved);

                bool? ApproveResolved(string application, CancellationToken token) =>
                    ApproveResolvedApplication(tab, watching, application, token);
            }
            if (approvedTools is not null && (revision != tab.Revision || project != (tab.Path ?? tab.Name) || tab.Journal is not null))
            {
                const string reason = "The project changed during confirmation. Review it and choose Run again.";
                ReportErrors("Run", [reason]);
                AppendTerminalLine(tab, reason);
                return;
            }
        }
        catch (Exception error) when (error is FormatException || IsDocumentError(error))
        {
            ReportError("Run", error);
            AppendTerminalLine(tab, $"Could not start project run: {error.Message}");
            return;
        }
        tab.DebugPending = tab.Journal is not null;
        if (!watching)
        {
            var run = RunOnceAsync(tab, snapshot, openWith, projectFolder, approvedTools);
            _oneShotRun = run;
            bool requestElevation;
            try { requestElevation = await run; }
            finally { if (_oneShotRun == run) _oneShotRun = null; }
            if (requestElevation)
                await OpenWithAdministratorPrivileges(tab);
            return;
        }

        using var stop = new CancellationTokenSource();
        var session = new WatchSession(stop);
        var pendingTerminal = new ConcurrentQueue<Action<bool>>();
        var watchOutput = new Dictionary<RunToolExecution, ToolTerminalOutput>();
        var previewNotificationQueued = 0;
        tab.Watcher = session;
        tab.WatchError = null;
        tab.WatchSummary = null;
        ShowPreview();
        try
        {
            var watchTools = approvedTools is null ? null : RunToolAuthorization.ForNodeOutput(
                approvedTools.Executables, approvedTools.PowerShellCommands,
                (invocation, text, isError, token) =>
                {
                    lock (pendingTerminal)
                    {
                        // A timed-out invocation can unwind while a reader is still in its callback.
                        token.ThrowIfCancellationRequested();
                        pendingTerminal.Enqueue(_ => AppendToolOutput(tab, watchOutput, invocation, text, isError));
                    }
                    // Backpressure both pipes, but let finalization drain an already queued chunk after Kill.
                    Dispatcher.Invoke(() =>
                    {
                        if (!stop.IsCancellationRequested && IsAttached())
                            DrainTerminal(publish: true);
                    }, DispatcherPriority.Background, token);
                }, _runToolStart);
            await Task.Run(() => WatchWorkflow.RunAsync(snapshot, _defaultFolder, projectFolder,
                () => PublishReport("Watching." + Environment.NewLine, () =>
                {
                    session.IsWatching = true;
                    if (_active == tab)
                    {
                        _watchFrame = 0;
                        ShowPreview();
                    }
                    RequestPreview();
                }),
                (results, notices) =>
                {
                    var summary = SummarizeRun(results.Values);
                    if (tab.Journal?.Failure is null && FirstRunIssue(results.Values) is { } firstIssue)
                        summary += "\n" + firstIssue;
                    if (notices.FirstOrDefault(notice => notice.Severity == NoticeSeverity.Error) is { } errorNotice)
                        summary += "\n" + errorNotice.DisplayText;
                    session.LastCompletedSummary = summary;
                    PublishReport(FormatRunReport(snapshot, results, notices), () =>
                    {
                        tab.WatchSummary = summary;
                        if (_active == tab)
                        {
                            ReportNotices("Throw Message", notices);
                            ShowPreview();
                        }
                        RequestPreview();
                    });
                }, stop.Token, OnFolderChanged, tab.Journal, openWith, watchTools));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            session.TerminalFailure = error.Message;
            if (tab.Journal is null && IsAttached() && !stop.IsCancellationRequested)
            {
                tab.WatchError = error.Message;
                EnqueueReport($"Could not finish project run: {error.Message}{Environment.NewLine}");
                if (_active == tab)
                    ReportError($"Watch Folder ({tab.Name})", error);
            }
        }
        finally
        {
            var attached = IsAttached();
            // Only the dispatcher consumes this queue. Drain a valid stopped session before releasing it;
            // any late completion posts then have neither ownership nor another copy of the report.
            if (attached && !session.SnapshotInvalidated)
            {
                DrainTerminal(publish: false);
                if (stop.IsCancellationRequested)
                    AppendTerminalLine(tab, "Run stopped.");
            }
            if (tab.Watcher == session)
                tab.Watcher = null;
            session.Finished.TrySetResult();
            if (attached)
            {
                await CompleteDebugRun(tab, session.TerminalFailure);
                // Kill may cancel dispatcher delivery without invalidating the graph snapshot.
                // Keep that outcome without replaying notices or requesting Preview.
                if (!session.SnapshotInvalidated && session.LastCompletedSummary is { } summary)
                    tab.WatchSummary = summary;
                if (_active == tab)
                    ShowPreview();
            }
        }

        bool IsAttached() => !_watchWindowClosed && tab.Watcher == session && _projects.Contains(tab);

        void PublishReport(string text, Action callback)
        {
            EnqueueReport(text, callback);
            Publish(() => DrainTerminal(publish: true));
        }

        void EnqueueReport(string text, Action? callback = null)
        {
            lock (pendingTerminal)
                pendingTerminal.Enqueue(publish =>
                {
                    // Every batch evaluates a fresh graph; keep rendered groups in the tab, not the next batch's lookup.
                    watchOutput.Clear();
                    AppendTerminal(tab, text);
                    if (publish)
                        callback?.Invoke();
                });
        }

        void DrainTerminal(bool publish)
        {
            while (pendingTerminal.TryDequeue(out var render))
                render(publish);
        }

        void Publish(Action callback) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!stop.IsCancellationRequested && IsAttached())
                callback();
        });

        void OnFolderChanged()
        {
            if (Interlocked.Exchange(ref previewNotificationQueued, 1) == 0)
                Publish(() =>
                {
                    Interlocked.Exchange(ref previewNotificationQueued, 0);
                    RequestPreview();
                });
        }

        void RequestPreview()
        {
            if (_active == tab && tab.PreviewAuthorized && tab.Options.AutomaticPreview)
                QueueAutomaticPreview();
        }
    }

    private bool? ApproveResolvedApplication(ProjectTab tab, bool watching, string application, CancellationToken token)
    {
        // A one-shot run can also be waiting behind a prompt from another tab's Watch session.
        if (!watching) _awaitingRunConsent = true;
        try { return PromptForResolvedApplication(tab, watching, application, token).WaitAsync(token).GetAwaiter().GetResult(); }
        finally { if (!watching) _awaitingRunConsent = false; }
    }

    private async Task<bool?> PromptForResolvedApplication(ProjectTab tab, bool watching, string application, CancellationToken token)
    {
        // The worker can leave on cancellation, but keep other prompts out until this dialog is closed.
        await _openWithPrompt.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Dispatcher.InvokeAsync(async () => _watchWindowClosed || _closingDebug || _confirmingClose || tab.Closing
                ? (bool?)null
                : await MessageDialog.OptInWhileRunning(this, "Allow Open With", OpenWithMessage(tab, watching, [application]), "Allow", token),
                DispatcherPriority.Background, token).Task.Unwrap().ConfigureAwait(false);
        }
        finally { _openWithPrompt.Release(); }
    }

    private static string OpenWithMessage(ProjectTab tab, bool watching, IReadOnlyList<string> applications)
    {
        var scope = watching ? "this Watch session" : "this run";
        var batchWarning = watching ? " Each batch can reopen existing files." : "";
        return $"Allow the following applications to open files during {scope} of '{tab.Name}'?{batchWarning} Only approve applications you trust.\n\n" +
            string.Join("\n\n", applications);
    }

    private void StopWatcherForEdit()
    {
        if (_active is not { Watcher: { } session } tab || session.SnapshotInvalidated)
            return;
        // An edit invalidates the snapshot even if Kill has already canceled the worker.
        session.SnapshotInvalidated = true;
        session.Stop.Cancel();
        const string message = "Watch Folder stopped because the graph changed. Choose Run to watch again.";
        tab.WatchSummary = tab.WatchSummary is null ? message : tab.WatchSummary + "\n" + message;
        AppendTerminalLine(tab, message);
    }

    private void UpdateWatchTitle()
    {
        if (_active?.Watcher is { IsWatching: true } session && !session.Stop.IsCancellationRequested)
        {
            if (!_watchAnimation.IsEnabled)
            {
                _watchFrame = 0;
                _watchAnimation.Start();
            }
            PreviewTitle.Text = "Watching" + new string('.', _watchFrame + 1);
        }
        else
        {
            _watchAnimation.Stop();
            var node = LastSelectedNode;
            PreviewTitle.Text = node is null ? "Node output" : $"> {node.Definition.Name}";
        }
    }

    private sealed class WatchSession(CancellationTokenSource stop)
    {
        public CancellationTokenSource Stop { get; } = stop;
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsWatching { get; set; }
        public bool SnapshotInvalidated { get; set; }
        public string? LastCompletedSummary { get; set; }
        public string? TerminalFailure { get; set; }

        public Task StopAndDrain()
        {
            Stop.Cancel();
            return Finished.Task;
        }
    }
}
