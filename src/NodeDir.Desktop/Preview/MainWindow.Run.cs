using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private bool _running;
    private CancellationTokenSource? _runToolRequest;
    private readonly Func<ProcessStartInfo, Process?>? _runToolStart;

    private async void RunProjectClicked(object sender, RoutedEventArgs e)
    {
        if (_runToolRequest is { IsCancellationRequested: false } toolRun)
        {
            toolRun.Cancel();
            ShowPreview();
            return;
        }
        if (!_running && _active is { } tab)
            await RunOrKill(tab);
    }

    private sealed record ApprovedRunTools(IReadOnlyList<string> Executables, IReadOnlyList<string> PowerShellCommands);

    private async Task<bool> RunOnceAsync(ProjectTab tab, GraphData snapshot, OpenWithAuthorization? permission, string projectFolder,
        ApprovedRunTools? approvedTools)
    {
        _refresh.Stop();
        if (_running || _closingDebug || _active != tab || tab.Closing || tab.DebugRestoring)
            return false;

        using var request = BeginEvaluation();
        _running = true;
        _runToolRequest = approvedTools is null ? null : request;
        ShowPreview();
        var output = new Dictionary<RunToolExecution, ToolTerminalOutput>();
        var liveStart = tab.TerminalTranscript.Count;
        ToolTerminalOutput? lastOutput = null;
        try
        {
            var notices = new List<WorkflowNotice>();
            List<(string Text, RunToolExecution? Tool)> report = [];
            var runTool = approvedTools is null ? null : RunToolAuthorization.ForNodeOutput(approvedTools.Executables, approvedTools.PowerShellCommands, (invocation, text, isError, token) =>
                Dispatcher.Invoke(() =>
                {
                    if (_watchWindowClosed || !_projects.Contains(tab))
                        return;
                    var execution = invocation.Execution;
                    if (!output.TryGetValue(execution, out var group))
                    {
                        output.Add(execution, group = new());
                        var header = ToolOutputHeader(execution);
                        if (NeedsBreak(lastOutput)) header = Environment.NewLine + header;
                        AppendTerminal(tab, new TerminalEntry(header, group));
                        lastOutput = group;
                    }
                    var changedLine = group.Append(invocation, text, isError);
                    if (_active == tab && _visibleTool?.Output == group)
                    {
                        using (TerminalOutput.DeclareChangeBlock())
                            _visibleTool.Update(changedLine);
                        TerminalOutput.ScrollToEnd();
                    }
                }, DispatcherPriority.Background, token), _runToolStart);
            var evaluate = tab.Graph.CaptureRun(_defaultFolder, request.Token, projectFolder, notices.Add,
                tab.Journal, snapshot, permission, indexed =>
                {
                    using var writer = new StringWriter();
                    new RunReport(writer, writer) { ReportToolOutput = Flush }.Write(snapshot, indexed, notices);
                    Flush(null);

                    void Flush(RunToolExecution? tool)
                    {
                        report.Add((writer.ToString(), tool));
                        writer.GetStringBuilder().Clear();
                    }
                }, runTool);
            var results = await Task.Run(evaluate, request.Token);
            if (!_watchWindowClosed && _projects.Contains(tab))
            {
                if (output.Count == 0)
                    AppendTerminal(tab, string.Concat(report.Select(part => part.Text)));
                else
                {
                    // Only replace this run's live suffix. Report order and scoped labels come from RunReport.
                    var transcript = tab.TerminalTranscript;
                    transcript.RemoveRange(liveStart, transcript.Count - liveStart);
                    var reported = report.Select(part => part.Tool).ToHashSet();
                    foreach (var (execution, group) in output)
                        if (!reported.Contains(execution))
                            AddGroup(ToolOutputHeader(execution), group);
                    foreach (var (text, tool) in report)
                        if (tool is not null && output.Remove(tool, out var group))
                            AddGroup(text, group);
                        else if (text.Length > 0)
                            transcript.Add(new(text));
                    if (_active == tab)
                        ShowTerminal();

                    void AddGroup(string text, ToolTerminalOutput group)
                    {
                        transcript.Add(new(text, group));
                        if (NeedsBreak(group)) transcript.Add(new(Environment.NewLine));
                    }
                }
            }
            if (TryPublishResults(request, results))
            {
                _runSummary = SummarizeRun(results.Values);
                if (tab.Journal is { Failure: null } && FirstRunIssue(results.Values) is { } issue)
                    _runSummary += "\n" + issue;
                ReportNotices("Throw Message", notices);
            }
        }
        catch (RunToolElevationRequiredException error)
        {
            if (_watchWindowClosed || !_projects.Contains(tab))
                return false;
            var handoff = !_runElevation.IsElevated && !request.IsCancellationRequested;
            var next = handoff ? "Windows elevation will open the administrator editor if approved. " + RestartAfterToolFailure :
                _runElevation.IsElevated ? "This editor is already elevated; no new elevation was requested." :
                "Run was canceled; no elevation was requested.";
            AppendRunStatus($"Run stopped: {error.Message} Earlier changes were not undone. {next}{Environment.NewLine}");
            return handoff;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (!_watchWindowClosed && _projects.Contains(tab))
                AppendRunStatus("Run stopped." + Environment.NewLine);
        }
        catch (Exception error)
        {
            ReportEvaluationError(request, "run", error);
            if (!_watchWindowClosed && _projects.Contains(tab))
                AppendRunStatus($"Could not finish project run: {error.GetBaseException().Message}{Environment.NewLine}");
        }
        finally
        {
            _runToolRequest = null;
            _running = false;
            UpdateEditingAvailability();
            await CompleteDebugRun(tab);
            FinishEvaluation(request);
        }

        return false;

        void AppendRunStatus(string status) => AppendTerminal(tab, NeedsBreak(lastOutput) ? Environment.NewLine + status : status);
        static bool NeedsBreak(ToolTerminalOutput? group) => group?.NeedsBreak == true;
        static string ToolOutputHeader(RunToolExecution execution) => $"{execution.Label}: output{Environment.NewLine}";
    }
}
