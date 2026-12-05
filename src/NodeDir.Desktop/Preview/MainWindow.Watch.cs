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
        if (_closingDebug || tab.DebugRestoring || tab.Closing)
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
        if (_projects.Any(other => other != tab && other.Journal is not null))
        {
            ReportErrors("Run", ["Disable Debug Mode in the other project before running this one."]);
            return;
        }

        GraphData snapshot;
        OpenWithAuthorization? openWith = null;
        bool watching;
        try
        {
            CommitFocusedFieldEdit();
            snapshot = tab.Graph.CaptureData();
            watching = WatchWorkflow.ContainsWatcher(snapshot);
            if (tab.Journal is null && OpenWithAuthorization.ContainsOpenWith(snapshot))
            {
                var applications = OpenWithAuthorization.ConfiguredApplications(snapshot);
                if (applications.Count > 0)
                {
                    if (!_openWithPrompt.Wait(0))
                        return;
                    try
                    {
                        if (!MessageDialog.OptIn(this, "Allow Open With", OpenWithMessage(tab, watching, applications),
                            watching ? "Allow and Watch" : "Allow and Run"))
                            return;
                    }
                    finally { _openWithPrompt.Release(); }
                }
                if (_watchWindowClosed || _active != tab || tab.Closing)
                    return;
                openWith = _openWithStart is null ? OpenWithAuthorization.ForSession(applications, ApproveResolved)
                    : new OpenWithAuthorization(applications, _openWithStart, ApproveResolved);

                bool? ApproveResolved(string application, CancellationToken token) =>
                    ApproveResolvedApplication(tab, watching, application, token);
            }
        }
        catch (Exception error) when (IsDocumentError(error))
        {
            ReportError("Run", error);
            return;
        }
        tab.DebugPending = tab.Journal is not null;
        if (!watching)
        {
            var run = RefreshPreview(run: (snapshot, openWith));
            _oneShotRun = run;
            try { await run; }
            finally { if (_oneShotRun == run) _oneShotRun = null; }
            return;
        }

        using var stop = new CancellationTokenSource();
        var session = new WatchSession(stop);
        var previewNotificationQueued = 0;
        tab.Watcher = session;
        tab.WatchError = null;
        tab.WatchSummary = null;
        ShowPreview();
        try
        {
            var folder = ProjectFolder(tab);
            await Task.Run(() => WatchWorkflow.RunAsync(snapshot, _defaultFolder, folder,
                () => Publish(() =>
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
                    Publish(() =>
                    {
                        tab.WatchSummary = summary;
                        if (_active == tab)
                        {
                            ReportNotices("Throw Message", notices);
                            ShowPreview();
                        }
                        RequestPreview();
                    });
                }, stop.Token, OnFolderChanged, tab.Journal, openWith));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            session.TerminalFailure = error.Message;
            if (tab.Journal is null && IsAttached() && !stop.IsCancellationRequested)
            {
                tab.WatchError = error.Message;
                if (_active == tab)
                    ReportError($"Watch Folder ({tab.Name})", error);
            }
        }
        finally
        {
            var attached = IsAttached();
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
