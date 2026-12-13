using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace NodeDir.Desktop;

public partial class MainWindow : Window
{
    private WorkflowGraph _graph => _active?.Canvas ?? _emptyGraph;
    private readonly WorkflowGraph _emptyGraph = new();
    private readonly DispatcherTimer _refresh = new();
    private readonly PreviewRunner _previewRunner = new();
    private readonly string _defaultFolder = WorkflowRunner.DefaultFolder;
    private IReadOnlyDictionary<NodeCard, NodeResult> _results = new Dictionary<NodeCard, NodeResult>();
    private NodeResult? _displayedResult;
    private NodeCard? _displayedNode;
    private readonly List<NodeCard> _selectionOrder = [];
    private NodeCard? LastSelectedNode => _selectionOrder.LastOrDefault() ?? Editor.SelectedItem as NodeCard;
    // The current evaluation owns the output pane until replaced or invalidated.
    private CancellationTokenSource? _evaluationRequest;
    private string? _previewError;
    private string? _runSummary;
    private bool _switching;
    private readonly Action<string> _copyParameterName;
    private readonly Func<SaveFileDialog, bool?> _showDestinationFileDialog;

    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand RemoveLinkCommand { get; }

    public MainWindow() : this(WatchFolderPlaceholderPreferences.Load()) { }

    internal MainWindow(WatchFolderPlaceholderPreferences preferences, string? shortcutPath = null,
        Action<ProcessStartInfo>? openWithStart = null, Action<string>? copyParameterName = null,
        RunElevation? runElevation = null, string[]? startupArguments = null, Func<ProcessStartInfo, Process?>? runToolStart = null,
        string? preferencesPath = null, Func<SaveFileDialog, bool?>? showDestinationFileDialog = null)
    {
        _watchFolderPlaceholderPreferences = preferences;
        _preferencesPath = preferencesPath;
        _openWithStart = openWithStart;
        _runToolStart = runToolStart;
        _runElevation = runElevation ?? RunElevation.ForCurrentProcess();
        _copyParameterName = copyParameterName ?? Clipboard.SetText;
        _showDestinationFileDialog = showDestinationFileDialog ?? (dialog => dialog.ShowDialog(this));
        _shortcutPath = shortcutPath ?? DefaultShortcutPath;
        _shortcuts = LoadShortcuts(_shortcutPath);
        ConnectCommand = new EditorCommand(ConnectPorts, parameter =>
            parameter is ValueTuple<object, object> { Item1: NodePort from, Item2: NodePort to } && _graph.CanConnect(from, to));
        DisconnectCommand = new EditorCommand(parameter =>
        {
            if (parameter is NodePort port && _graph.Links.Any(link => link.From == port || link.To == port))
            {
                var before = CaptureEdit();
                _graph.Disconnect(port);
                CommitEdit(before);
            }
        });
        RemoveLinkCommand = new EditorCommand(parameter =>
        {
            if (parameter is NodeLink link && _graph.Links.Contains(link))
            {
                var before = CaptureEdit();
                _graph.Remove(link);
                CommitEdit(before);
            }
        });
        StartDragCommand = new EditorCommand(_ => StartDrag());
        FinishDragCommand = new EditorCommand(_ => FinishDrag());
        InitializeComponent();
        ApplyTimingPreferences();
        VisualSchemeResources.Apply(this, preferences.VisualScheme ?? VisualScheme.Dark);
        Icon = WindowIcons.DefaultApplication;
        if (_runElevation.IsElevated)
            Title = "NodeDir (Administrator)";
        ConfigureRunOptions();
        Editor.AddHandler(LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(EndTextEdit), handledEventsToo: true);
        ConfigurePendingWires();
        ConfigureNodePalette();
        ConfigureWorkspace();
        ConfigureWatch();
        _refresh.Tick += async (_, _) => await RefreshPreview();
        Closed += (_, _) =>
        {
            _refresh.Stop();
            CancelEvaluation();
        };

        InitializeStartupProject(startupArguments);
        ShowPreview();
    }

    private void SlideOpenCompactMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu)
            return;
        VisualSchemeResources.ApplyMenu(menu, this);
        if (menu.Template.FindName("CompactMenuPlate", menu) is not Border plate)
            return;

        // Template transforms may be frozen; each opening gets a fresh one.
        var slide = new TranslateTransform();
        plate.RenderTransform = slide;
        if (SystemParameters.ClientAreaAnimation)
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-plate.ActualHeight, 0,
                TimeSpan.FromMilliseconds(190)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
    }

    private void WindowLoaded(object sender, RoutedEventArgs e)
    {
        UpdateMaximizedContentBounds();
        FitOnOpen();
    }

    private void ConnectPorts(object? parameter)
    {
        if (parameter is not ValueTuple<object, object> { Item1: NodePort from, Item2: NodePort to })
            return;
        if (!_graph.CanConnect(from, to))
            return;
        var before = CaptureEdit();
        if (_graph.Connect(from, to))
            CommitEdit(before);
    }

    private void AddBuildStringInput(object sender, RoutedEventArgs e)
    {
        if (_active is null || _running || _switching || CloseEditsLocked || _dragEdit is not null ||
            sender is not Button button)
            return;
        var after = button.DataContext as NodeField;
        var node = after?.Port.Node ?? button.DataContext as NodeCard;
        if (node is null || !_graph.Nodes.Contains(node) || !node.CanInsertInputAfter(after))
            return;
        var before = CaptureEdit();
        StopWatcherForEdit();
        if (after is null && button.IsKeyboardFocusWithin)
            Editor.Focus();
        node.InsertInputAfter(after);
        CommitEdit(before);
    }

    private void RemoveBuildStringInput(object sender, RoutedEventArgs e)
    {
        if (_active is null || _running || _switching || CloseEditsLocked || _dragEdit is not null ||
            sender is not Button { DataContext: NodeField field } button ||
            !_graph.Nodes.Contains(field.Port.Node) || !field.Port.Node.CanRemoveInput(field))
            return;
        var before = CaptureEdit();
        StopWatcherForEdit();
        // As with manually disconnecting a wire, keep a subnet's public input intact.
        _graph.Disconnect(field.Port);
        if (button.IsKeyboardFocusWithin)
            Editor.Focus();
        field.Port.Node.RemoveInput(field);
        CommitEdit(before);
    }

    private void BrowseParameter(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not NodeField { Port.IsEditable: true } field)
            return;
        string value;
        if (field.Definition.IsExecutable)
        {
            var dialog = new OpenFileDialog { Title = "Choose an application", Filter = "Applications (*.exe)|*.exe", CheckFileExists = true };
            if (dialog.ShowDialog(this) != true)
                return;
            value = dialog.FileName;
        }
        else if (field.Definition.IsZipPath)
        {
            var dialog = new SaveFileDialog { Title = "Choose a ZIP destination", Filter = "ZIP archives (*.zip)|*.zip",
                DefaultExt = ".zip", AddExtension = true, OverwritePrompt = false };
            if (dialog.ShowDialog(this) != true)
                return;
            value = dialog.FileName;
        }
        else if (field.Definition.IsFilePath)
        {
            var dialog = new SaveFileDialog { Title = "Choose a destination file", Filter = "All files (*.*)|*.*", OverwritePrompt = false };
            if (_showDestinationFileDialog(dialog) != true)
                return;
            // The destination editor accepts templates; a path from the picker is literal.
            value = dialog.FileName.Replace("{", "{{").Replace("}", "}}");
        }
        else if (field.Definition.IsFolder)
        {
            var dialog = new OpenFolderDialog { Title = "Choose a folder" };
            if (dialog.ShowDialog(this) != true)
                return;
            value = dialog.FolderName;
        }
        else
            return;
        field.Value = value;
        GraphEdited();
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_switching || e.Source != Editor)
            return;
        foreach (var node in e.RemovedItems.OfType<NodeCard>())
            _selectionOrder.Remove(node);
        foreach (var node in e.AddedItems.OfType<NodeCard>())
        {
            _selectionOrder.Remove(node);
            _selectionOrder.Add(node);
        }
        ShowPreview();
    }

    private void SettingEdited(object? sender, DataTransferEventArgs e)
    {
        if (!_applyingSavedPaths)
            GraphEdited();
    }

    private void GraphEdited()
    {
        if (_running || _switching || _active is null)
            return;
        if (_active.Subnets.LastOrDefault() is { } frame)
            frame.Parent.RefreshSubnet(frame.Subnet);
        MarkDirty();
        InvalidatePreview();
        QueueAutomaticPreview();
        ShowPreview();
    }

    private void QueueAutomaticPreview()
    {
        _refresh.Stop();
        if (!_runElevation.IsElevated && !_running && !_closingDebug &&
            _active != _administratorTransferTab &&
            _active is { Closing: false, DebugRestoring: false, PreviewAuthorized: true, Options.AutomaticPreview: true })
            _refresh.Start();
    }

    private void ToggleAutomaticPreview(object sender, RoutedEventArgs e)
    {
        if (_runElevation.IsElevated || _running || CloseEditsLocked || _active is not { } tab)
            return;
        var enabled = AutomaticPreviewToggle.IsChecked == true;
        if (tab.Options.AutomaticPreview != enabled)
        {
            tab.Options = tab.Options with { AutomaticPreview = enabled };
            MarkDirty();
        }
        if (enabled)
            tab.PreviewAuthorized = true;
        else
            CancelEvaluation();
        QueueAutomaticPreview();
        ShowPreview();
    }

    private async Task RefreshPreview(bool explicitlyRequested = false)
    {
        _refresh.Stop();
        if (_runElevation.IsElevated)
        {
            if (explicitlyRequested)
                ReportErrors("Preview", ["Preview is unavailable in the administrator editor. Use the normal NodeDir editor to preview."]);
            return;
        }
        if (_running || CloseEditsLocked || _active is not { DebugRestoring: false } tab ||
            (!explicitlyRequested && (!tab.PreviewAuthorized || !tab.Options.AutomaticPreview)))
            return;
        if (explicitlyRequested)
            tab.PreviewAuthorized = true;

        using var request = BeginEvaluation();
        PreviewRunner.Output? output = null;
        ShowPreview();
        try
        {
            var evaluate = tab.Graph.Capture(_defaultFolder, request.Token, ProjectFolder(tab),
                _watchFolderPlaceholderPreferences.WatchFolderPlaceholders);
            output = await _previewRunner.EvaluateAsync(evaluate, LastSelectedNode, request.Token);
            TryPublishResults(request, output.Results);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // A newer graph or a closed window no longer needs these results.
        }
        catch (Exception error)
        {
            ReportEvaluationError(request, "preview", error);
        }
        finally
        {
            FinishEvaluation(request, output);
        }
    }

    private CancellationTokenSource BeginEvaluation()
    {
        InvalidatePreview();
        return _evaluationRequest = new CancellationTokenSource();
    }

    private bool TryPublishResults(CancellationTokenSource request, IReadOnlyDictionary<NodeCard, NodeResult> results)
    {
        if (_evaluationRequest != request)
            return false;
        _results = MapResults(results);
        return true;
    }

    private void ReportEvaluationError(CancellationTokenSource request, string operation, Exception error)
    {
        Trace.TraceError("NodeDir {0} failed: {1}", operation, error);
        if (_evaluationRequest == request)
            _previewError = error.GetBaseException().Message;
    }

    private void FinishEvaluation(CancellationTokenSource request, PreviewRunner.Output? output = null)
    {
        if (_evaluationRequest != request)
            return;
        _evaluationRequest = null;
        ShowPreview(output);
    }

    private void InvalidatePreview()
    {
        CancelEvaluation();
        _results = new Dictionary<NodeCard, NodeResult>();
        _previewError = null;
        _runSummary = null;
    }

    private static IReadOnlyDictionary<NodeCard, NodeResult> MapResults(IReadOnlyDictionary<NodeCard, NodeResult> root)
    {
        var mapped = new Dictionary<NodeCard, NodeResult>();
        foreach (var (node, result) in root)
            Add(node, result);
        return mapped;

        void Add(NodeCard node, NodeResult result)
        {
            mapped.Add(node, result);
            if (node.Network is { } child && result.Children is { } inner)
                foreach (var (index, output) in inner)
                    Add(child.Nodes[index], output);
        }
    }

    private void CancelEvaluation()
    {
        var request = _evaluationRequest;
        _evaluationRequest = null;
        request?.Cancel();
    }

    private bool CloseEditsLocked => _closingDebug || _active is { Closing: true } ||
        (_administratorTransferTab is not null && _active == _administratorTransferTab);

    private void UpdateEditingAvailability()
    {
        var canEdit = !_running && !CloseEditsLocked;
        if (Editor.IsEnabled && !canEdit)
        {
            CloseNodePalette();
            CancelPendingWire();
        }
        Editor.IsEnabled = MainMenu.IsEnabled = SubnetNavigation.IsEnabled = canEdit;
        // Closing one tab must not lock the other projects.
        ProjectTabs.IsEnabled = !_running && !_closingDebug;
    }

    private void ShowPreview(PreviewRunner.Output? output = null)
    {
        if (PreviewTitle is null)
            return;
        UpdateEditingAvailability();
        OpenAdministratorMenu.IsEnabled = !_runElevation.IsElevated && !_openingAdministratorProject && _active is not null;
        AutomaticPreviewToggle.IsChecked = !_runElevation.IsElevated && _active is { PreviewAuthorized: true, Options.AutomaticPreview: true };
        var watcher = _active?.Watcher;
        UpdateDebugControls(_active);
        var canRun = _active is { DebugRestoring: false } && !_running && !CloseEditsLocked;
        var canKillToolRun = _runToolRequest is { IsCancellationRequested: false } && !CloseEditsLocked;
        AutomaticPreviewToggle.IsEnabled = canRun && !_runElevation.IsElevated;
        var undoing = _active?.DebugRestoring == true;
        var undo = !undoing && !_running && watcher is null && _active?.DebugPending == true;
        RunProjectButton.IsEnabled = canKillToolRun || canRun && watcher?.Stop.IsCancellationRequested != true &&
            (!_openingAdministratorProject || watcher is not null || undo);
        RunProjectLabel.Text = undoing ? "Undoing…" : canKillToolRun ? "Kill" : _runToolRequest is not null ? "Stopping…" :
            _running ? "Running…" : watcher is not null ? "Kill" : undo ? "Undo" : "Run";
        AutomationProperties.SetName(RunProjectButton, undoing ? "Undoing Debug Mode file operations" :
            undo ? "Undo Debug Mode file operations" : RunProjectLabel.Text);
        RunProjectButton.ToolTip = undoing ? "Restoring files changed by Debug Mode." :
            undo ? "Undo this project's Debug Mode file operations. Ctrl+Z only undoes graph edits." :
            _runToolRequest is not null ? "Cancel this run and stop the active tool." :
            watcher is not null ? (_active?.Journal is null ? "Stop watching and cancel the current run." : "Stop watching and undo Debug Mode file operations.") :
            _openingAdministratorProject ? "Wait for the administrator handoff before starting a Run." :
            "Execute the project and apply file operations.";
        RunPlayIcon.Data = watcher is null && _runToolRequest is null ? RunPlayGeometry : RunStopGeometry;
        RunPlayIcon.Visibility = undo || undoing ? Visibility.Collapsed : Visibility.Visible;
        RunUndoIcon.Visibility = undo || undoing ? Visibility.Visible : Visibility.Collapsed;
        var node = LastSelectedNode;
        UpdateWatchTitle();
        PreviewMessage.Text = _active?.SaveError ?? "";
        AppendMessage(_runSummary);
        AppendMessage(_active?.WatchSummary);
        AppendMessage(_active?.WatchError);

        var result = node is null ? null : _results.GetValueOrDefault(node);
        var multipleExports = node is { Network: not null, Outputs.Count: > 1 } && result?.Children is not null;
        var branch = node?.Definition.Id == BranchNode.Id && result?.Ports.ContainsKey(BranchNode.False) == true;
        var loop = node?.LoopId is not null && result is { Error: null, IsInactive: false };
        var loopOut = loop && node!.Definition.Id is ForEachOutNode.Id or ForLoopOutNode.Id;
        var recovery = node?.Definition.Id == OnFailureNode.Id && result?.Ports.ContainsKey(OnFailureNode.Details) == true;
        var jsonInvalid = node?.Definition.Id == ValidateJsonNode.Definition.Id ? result?.Ports.GetValueOrDefault("invalid") : null;
        var showPrimaryWithOtherOutputs = branch || loop || recovery || jsonInvalid is not null;
        if (!ReferenceEquals(_displayedNode, node) || !ReferenceEquals(_displayedResult, result))
        {
            ClosePreviewAttribute();
            _displayedNode = node;
            _displayedResult = result;
            PreviewFiles.ItemsSource = node is null || result is null ? null
                : multipleExports || showPrimaryWithOtherOutputs ? MultiOutputPreviewRows(node, result, showPrimaryWithOtherOutputs).ToArray()
                : result.Error is null || result.PreviewDeferred && result.Files.Count > 0
                    ? output?.RowsFor(node) ?? PreviewRows(node, result).ToArray() : null;
        }
        if (_previewError is not null)
        {
            PreviewStatus.Text = "Preview unavailable";
            AppendMessage(_previewError);
            return;
        }
        if (_running)
        {
            PreviewStatus.Text = "Running project…";
            return;
        }
        if (node is null)
        {
            PreviewStatus.Text = "Select a node.";
            return;
        }
        if (result is null)
        {
            PreviewStatus.Text = _evaluationRequest is not null || _refresh.IsEnabled ? "Recalculating…"
                : _results.Count > 0 ? "Not evaluated" : "Choose Project → Run Preview. No files will be changed.";
            return;
        }
        var fileCount = result.Files.Count + (jsonInvalid?.Files.Count ?? 0);
        var plannedCount = PlannedFileCount(result) + (jsonInvalid is null ? 0 : PlannedFileCount(jsonInvalid));
        var showsGroups = ShowsGroups(node);
        PreviewStatus.Text = multipleExports ? SubnetPreviewStatus(result)
            : loopOut ? LoopStatus(result)
            : recovery ? result.Ports[OnFailureNode.Details].IterationFailures.Count switch
            {
                0 => "No failed iterations",
                1 => "1 failed iteration",
                var count => $"{count:N0} failed iterations"
            }
            : branch ? BranchStatus(result, result.Ports[BranchNode.False], showsGroups)
            : result.IsInactive ? "Inactive"
            : node.Definition.Id == ReplaceTextNode.Id && result.Effect is { Succeeded: > 0 } overwrite
            ? $"{overwrite.Succeeded:N0} {(overwrite.Succeeded == 1 ? "file" : "files")} {(_runSummary is null ? "to overwrite on Run" : overwrite.Verb)}"
            : result.Notice is not null && result is { Scalar: null, Series: null, Files.Count: 0, Groups.Count: 0 } ? ""
            : result.Error is not null ? "Output unavailable" : showsGroups ? GroupCount(result)
            : node.Definition.Id == CompareFoldersNode.Id
            ? (result.Files.Count == 0 && result.Ports.Values.All(output => output.Files.Count == 0) ? "No matching files" : "")
            : node.Definition.Id == JoinByAttributeNode.Id && result.Ports.GetValueOrDefault(JoinByAttributeNode.Unmatched) is { } joinUnmatched &&
                result.Ports.GetValueOrDefault(JoinByAttributeNode.Ambiguous) is { } joinAmbiguous
            ? $"{result.Files.Count:N0} matched · {joinUnmatched.Files.Count:N0} unmatched · {joinAmbiguous.Files.Count:N0} ambiguous"
            : node.Definition.Id == "split" &&
            result.Ports.GetValueOrDefault("unmatched") is { } unmatched
            ? $"{result.Files.Count:N0} matched · {unmatched.Files.Count:N0} unmatched" : result.Scalar is not null ? ""
            : result.Series is { } series ? $"{series.Rows.Count:N0} per-file values"
            : ShowsFailures(node) ? $"{result.IterationFailures.Count:N0} failed iterations" : fileCount == 0
            ? "No matching files" : plannedCount > 0 ? $"{fileCount:N0} {(fileCount == 1 ? "file" : "files")} ({plannedCount:N0} planned)"
            : $"{fileCount:N0} {(fileCount == 1 ? "file" : "files")}";
        if (result.PlannedRemovals.Count > 0 && (multipleExports || result.Error is null))
        {
            var count = result.PlannedRemovals.Count;
            var removal = $"{count:N0} {(count == 1 ? "file" : "files")} to remove";
            PreviewStatus.Text = string.IsNullOrEmpty(PreviewStatus.Text) || (!loopOut && !multipleExports && !showsGroups && fileCount == 0)
                ? removal : $"{PreviewStatus.Text} · {removal}";
        }
        AppendMessage(result.Notice?.DisplayText);
        AppendMessage(result.Error);
        if (result.Error is null || result.PreviewDeferred)
            AppendMessage(branch && result.IsInactive ? result.Ports[BranchNode.False].Warning : result.Warning);
        if (result.Effect is { Diagnostics.Count: > 0 } effect)
            AppendMessage(FormatDiagnostics(effect));
        if (result.Children is not null)
            foreach (var child in result.DescendantsAndSelf().Skip(1).Where(item => item.Error is not null || item.Effect?.Diagnostics.Count > 0).Take(8))
                AppendMessage(child.Error ?? FormatDiagnostics(child.Effect!));

        static int PlannedFileCount(NodeResult output) => Enumerable.Range(0, output.Files.Count)
            .Count(row => output.PreviewEffectAt(row) is PreviewFileEffect.Changed or PreviewFileEffect.Destination);
    }

    private static string BranchStatus(NodeResult whenTrue, NodeResult whenFalse, bool showsGroups)
    {
        // Independent Watch arrivals can activate both arms in the same preview.
        if (whenTrue.IsInactive) return whenFalse.IsInactive ? "Inactive" : "False arm active";
        if (whenFalse.IsInactive) return "True arm active";
        return whenTrue.PreviewDeferred || whenFalse.PreviewDeferred || whenTrue.Error is not null || whenFalse.Error is not null
            ? "Both arms (incomplete)" : $"True: {Count(whenTrue):N0} · False: {Count(whenFalse):N0}";

        int Count(NodeResult arm) => showsGroups ? arm.Groups.Count : arm.Files.Count;
    }

    private static string SubnetPreviewStatus(NodeResult result)
    {
        var active = result.Ports.Values.Where(output => !output.IsInactive).ToArray();
        return active.Length == 0 ? "Inactive" : !active.Any(output => output.Error is null)
            ? "Output unavailable" : active.Any(output => output.Error is not null) ? "Some outputs unavailable" : "";
    }

    private static bool ShowsGroups(NodeCard node) => (node.Output?.Type ?? node.Boundary?.Type) == PortType.FileGroups;

    private static bool ShowsFailures(NodeCard node) => (node.Output?.Type ?? node.Boundary?.Type) == PortType.IterationFailures;

    private static string GroupCount(NodeResult result) => result.Groups.Count switch
    {
        0 => "No groups",
        1 => "1 group",
        var count => $"{count:N0} groups"
    };

    private static string LoopStatus(NodeResult result)
    {
        var failed = result.Iterations.Count(iteration => iteration.Failure is not null);
        var succeeded = result.Iterations.Count(iteration => iteration.Output is not null);
        return $"{result.Iterations.Count:N0} iterations · {succeeded:N0} succeeded · {failed:N0} failed · {result.Iterations.Count - failed - succeeded:N0} skipped";
    }

    private static IEnumerable<PreviewRow> MultiOutputPreviewRows(NodeCard node, NodeResult result, bool primaryIsResult)
    {
        var displayedSelections = new List<NodeResult>();
        foreach (var port in node.Outputs)
        {
            var output = primaryIsResult && port == node.Output ? result : result.Ports.GetValueOrDefault(port.Id);
            if (output is null)
                continue;
            if (output.IsInactive)
            {
                yield return new("", $"{port.Label} (inactive)");
                continue;
            }
            var partial = output.PreviewDeferred && (port.Type == PortType.Files && output.Files.Count > 0
                || port.Type == PortType.FileGroups && output.Groups.Count > 0);
            var filesAvailable = port.Type == PortType.Files && (output.Error is null || partial);
            var groupsAvailable = port.Type == PortType.FileGroups && (output.Error is null || partial);
            yield return new("", partial ? $"{port.Label} (incomplete)" : filesAvailable ? $"{port.Label} ({output.Files.Count:N0})"
                : groupsAvailable ? $"{port.Label} ({GroupCount(output)})" : port.Label);
            if (filesAvailable)
                displayedSelections.Add(output);
            if (groupsAvailable)
                displayedSelections.AddRange(output.Groups.Select(group => group.Selection));
            foreach (var row in filesAvailable ? PreviewTree.Format(output with { PlannedRemovals = [] })
                : groupsAvailable ? PreviewTree.Groups(output) : port.Type == PortType.IterationFailures
                    ? PreviewTree.Failures(output) : PreviewTree.Values(output))
                yield return row;
            if (partial && output.Error is { } error)
                yield return new("", error);
        }
        var remainingRemovals = PreviewTree.Format(result with { Files = [], PlannedFiles = null }, displayedSelections);
        if (remainingRemovals.Count > 0)
        {
            yield return new("", "Planned removals");
            foreach (var row in remainingRemovals)
                yield return row;
        }
    }

    private static IEnumerable<PreviewRow> PreviewRows(NodeCard node, NodeResult result)
    {
        if (ShowsGroups(node))
            return PreviewTree.Groups(result).Concat(PreviewTree.Format(result, result.Groups.Select(group => group.Selection).Prepend(result)));
        if (ShowsFailures(node))
            return PreviewTree.Failures(result);
        if (node.Definition.Id == CompareFoldersNode.Id ||
            node.Definition.Id == JoinByAttributeNode.Id && result.Ports.ContainsKey(JoinByAttributeNode.Ambiguous))
            return MultiOutputPreviewRows(node, result, primaryIsResult: true);
        if (node.Definition.Id == "split" && result.Ports.GetValueOrDefault("unmatched") is { } unmatched)
            return new PreviewRow[] { new("", $"Matched ({result.Files.Count:N0})") }
                .Concat(PreviewTree.Format(result)).Append(new("", $"Unmatched ({unmatched.Files.Count:N0})"))
                .Concat(PreviewTree.Format(unmatched));

        var extraValues = node.Outputs.Skip(1).Where(port => port.Type != PortType.Files && result.Ports.ContainsKey(port.Id)).ToArray();
        IEnumerable<PreviewRow> rows = result.Scalar is not null || result.Series is not null ? PreviewTree.Values(result) : PreviewTree.Format(result);
        if (extraValues.Length == 0)
            return rows;
        if (node.Output.Type == PortType.Files)
            rows = rows.Prepend(new("", $"{node.Output.Label} ({result.Files.Count:N0})"));
        foreach (var port in extraValues)
            rows = rows.Append(new("", port.Label)).Concat(PreviewTree.Values(result.Ports[port.Id]));
        return rows;
    }

    private void AppendMessage(string? message)
    {
        if (!string.IsNullOrEmpty(message))
            PreviewMessage.Text = string.IsNullOrEmpty(PreviewMessage.Text) ? message : PreviewMessage.Text + "\n" + message;
    }

    private static string FormatDiagnostics(NodeEffect effect)
    {
        const int limit = 8;
        var messages = effect.Diagnostics.Take(limit).Select(FormatDiagnostic);
        if (effect.Diagnostics.Count > limit)
            messages = messages.Append($"{effect.Diagnostics.Count - limit:N0} more {effect.Action.ToLowerInvariant()} notices.");
        return string.Join("\n", messages);
    }

    private static string FormatDiagnostic(NodeDiagnostic item) =>
        $"{(item.Skipped ? "Skipped" : "Failed")}: {item.Path} — {item.Reason}";

    private static string? NodeIssue(NodeResult result) => result.Error ?? (result.Children is null
        ? result.Ports.Values.Select(port => port.Error).FirstOrDefault(error => error is not null) : null);

    private static string? FirstRunIssue(IEnumerable<NodeResult> results)
    {
        var nodes = results.SelectMany(result => result.DescendantsAndSelf()).ToArray();
        string? firstPortIssue = null;
        foreach (var node in nodes)
        {
            if (NodeIssue(node) is not { } issue)
                continue;
            if (node.Error is not null)
                return issue;
            firstPortIssue ??= issue;
        }
        if (firstPortIssue is not null)
            return firstPortIssue;

        var diagnostics = nodes.SelectMany(result => result.Effect?.Diagnostics ?? []).ToArray();
        var item = diagnostics.FirstOrDefault(diagnostic => !diagnostic.Skipped) ?? diagnostics.FirstOrDefault();
        return item is null ? null : FormatDiagnostic(item);
    }

    private static string SummarizeRun(IEnumerable<NodeResult> results)
    {
        var summary = "Run finished.";
        var allResults = results.SelectMany(result => result.DescendantsAndSelf()).ToArray();
        foreach (var operation in allResults.Select(result => result.Effect).OfType<NodeEffect>().GroupBy(effect => (effect.Action, effect.Verb)))
        {
            var diagnostics = operation.SelectMany(effect => effect.Diagnostics).ToArray();
            summary += $" {operation.Key.Action}: {operation.Sum(effect => effect.Succeeded):N0} {operation.Key.Verb}, " +
                $"{diagnostics.Count(item => item.Skipped):N0} skipped, {diagnostics.Count(item => !item.Skipped):N0} failed.";
        }
        var iterationFailures = allResults.Sum(result => result.Ports.GetValueOrDefault(ForEachOutNode.Failures)?.IterationFailures.Count ?? 0);
        if (iterationFailures > 0)
            summary += $" Loop failures: {iterationFailures:N0}.";
        var errors = allResults.Count(result => result.Notice?.Severity == NoticeSeverity.Error || NodeIssue(result) is not null);
        return errors == 0 ? summary : $"{summary} Node errors: {errors:N0}.";
    }

    private sealed class EditorCommand(Action<object?> execute, Predicate<object?>? canExecute = null) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;
        public void Execute(object? parameter) => execute(parameter);
    }
}