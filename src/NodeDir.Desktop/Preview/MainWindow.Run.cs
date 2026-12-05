using System.Windows;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private bool _running;

    private async void RunProjectClicked(object sender, RoutedEventArgs e)
    {
        if (!_running && _active is { } tab)
            await RunOrKill(tab);
    }

    private async Task RunOnceAsync(ProjectTab tab, GraphData snapshot, OpenWithAuthorization? permission)
    {
        _refresh.Stop();
        if (_running || _closingDebug || _active != tab || tab.Closing || tab.DebugRestoring)
            return;

        using var request = BeginEvaluation();
        _running = true;
        ShowPreview();
        try
        {
            var notices = new List<WorkflowNotice>();
            var evaluate = tab.Graph.CaptureRun(_defaultFolder, request.Token, ProjectFolder(tab), notices.Add,
                tab.Journal, snapshot, permission);
            var results = await Task.Run(evaluate, request.Token);
            if (TryPublishResults(request, results))
            {
                _runSummary = SummarizeRun(results.Values);
                if (tab.Journal is { Failure: null } && FirstRunIssue(results.Values) is { } issue)
                    _runSummary += "\n" + issue;
                ReportNotices("Throw Message", notices);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // Quit can cancel a run while it waits for consent.
        }
        catch (Exception error)
        {
            ReportEvaluationError(request, "run", error);
        }
        finally
        {
            _running = false;
            UpdateEditingAvailability();
            await CompleteDebugRun(tab);
            FinishEvaluation(request);
        }
    }
}
