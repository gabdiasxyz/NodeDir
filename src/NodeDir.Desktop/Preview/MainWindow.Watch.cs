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
            foreach (var tab in _projects)
                tab.Watcher?.Stop.Cancel();
        };
    }

    private async Task RunOrKill(ProjectTab tab)
    {
        if (tab.Watcher is { } active)
        {
            active.Stop.Cancel();
            ShowPreview();
            return;
        }

        GraphData snapshot;
        try { snapshot = tab.Graph.CaptureData(); }
        catch (Exception error) when (IsDocumentError(error))
        {
            ReportError("Run", error);
            return;
        }
        if (!WatchWorkflow.ContainsWatcher(snapshot))
        {
            await RefreshPreview(runProject: true);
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
                    var batch = results.Values.SelectMany(result => result.DescendantsAndSelf()).ToArray();
                    var diagnostics = batch.SelectMany(result => result.Effect?.Diagnostics ?? []).ToArray();
                    var diagnostic = diagnostics.FirstOrDefault(item => !item.Skipped) ?? diagnostics.FirstOrDefault();
                    var firstIssue = batch.Select(result => result.Error).FirstOrDefault(error => error is not null)
                        ?? (diagnostic is null ? null : FormatDiagnostic(diagnostic));
                    if (firstIssue is not null)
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
                }, stop.Token, OnFolderChanged));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (IsAttached() && !stop.IsCancellationRequested)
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
            if (attached)
            {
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
        public bool IsWatching { get; set; }
        public bool SnapshotInvalidated { get; set; }
        public string? LastCompletedSummary { get; set; }
    }
}
