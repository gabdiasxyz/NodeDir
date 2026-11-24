using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace NodeDir.Desktop;

public partial class MainWindow : Window
{
    private WorkflowGraph _graph => _active?.Graph ?? _emptyGraph;
    private readonly WorkflowGraph _emptyGraph = new();
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(420) };
    private readonly PreviewRunner _previewRunner = new();
    private readonly string _defaultFolder = Path.GetPathRoot(Environment.SystemDirectory)!;
    private IReadOnlyDictionary<NodeCard, NodeResult> _results = new Dictionary<NodeCard, NodeResult>();
    private IReadOnlyList<string>? _displayedPreviewPaths;
    private readonly List<NodeCard> _selectionOrder = [];
    private NodeCard? LastSelectedNode => _selectionOrder.LastOrDefault() ?? Editor.SelectedItem as NodeCard;
    private CancellationTokenSource? _currentPreview;
    private string? _previewError;
    private bool _switching;

    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand RemoveLinkCommand { get; }

    public MainWindow()
    {
        ConnectCommand = new EditorCommand(ConnectPorts, parameter =>
            parameter is ValueTuple<object, object> { Item1: NodePort from, Item2: NodePort to } && _graph.CanConnect(from, to));
        DisconnectCommand = new EditorCommand(parameter =>
        {
            if (parameter is NodePort port && _graph.Disconnect(port))
                GraphEdited();
        });
        RemoveLinkCommand = new EditorCommand(parameter =>
        {
            if (parameter is NodeLink link && _graph.Remove(link))
                GraphEdited();
        });
        InitializeComponent();
        ConfigureWorkspace();
        var initialGraph = new WorkflowGraph();
        _refresh.Tick += async (_, _) => await RefreshPreview();
        Closed += (_, _) =>
        {
            _refresh.Stop();
            CancelPreview();
        };

        NodeCard? previous = null;
        foreach (var definition in NodeDefinition.All.Where(node => node.Kind != NodeKind.Variable))
        {
            var index = (int)definition.Kind;
            var node = initialGraph.Add(definition.Kind, new Point(225 * index, 22 * (index % 2)));
            if (previous is not null)
                initialGraph.Connect(previous.Output, node.Input);
            previous = node;
        }
        AddProject(new ProjectTab("Untitled", initialGraph) { Selection = previous is null ? [] : [previous] });
        ShowPreview();
    }

    private void WindowLoaded(object sender, RoutedEventArgs e) => FitOnOpen();

    private void ConnectPorts(object? parameter)
    {
        if (parameter is not ValueTuple<object, object> { Item1: NodePort from, Item2: NodePort to })
            return;
        if (_graph.Connect(from, to))
            GraphEdited();
    }

    private void BrowseFolder(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not NodeCard node)
            return;
        var dialog = new OpenFolderDialog { Title = "Choose the source folder" };
        if (dialog.ShowDialog(this) != true)
            return;
        node.Value = dialog.FolderName;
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
        if (e.Property == Nodify.ItemContainer.LocationProperty)
            MarkDirty();
        else
            GraphEdited();
    }

    private void GraphEdited()
    {
        if (_switching || _active is null)
            return;
        MarkDirty();
        InvalidatePreview();
        QueueAutomaticPreview();
        ShowPreview();
    }

    private void QueueAutomaticPreview()
    {
        _refresh.Stop();
        if (_active is { PreviewAuthorized: true, Options.AutomaticPreview: true })
            _refresh.Start();
    }

    private async Task RefreshPreview(bool explicitlyRequested = false)
    {
        _refresh.Stop();
        if (_active is not { } tab || (!explicitlyRequested && !tab.PreviewAuthorized))
            return;
        tab.PreviewAuthorized = true;
        InvalidatePreview();
        using var request = new CancellationTokenSource();
        _currentPreview = request;
        ShowPreview();
        try
        {
            var evaluate = tab.Graph.Capture(_defaultFolder, request.Token, ProjectFolder(tab));
            var results = await _previewRunner.RunAsync(_ => evaluate(), request.Token);
            if (_currentPreview == request)
                _results = results;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // A newer graph or a closed window no longer needs these results.
        }
        catch (Exception error)
        {
            Trace.TraceError("NodeDir preview failed: {0}", error);
            if (_currentPreview == request)
                _previewError = error.GetBaseException().Message;
        }
        finally
        {
            if (_currentPreview == request)
            {
                _currentPreview = null;
                ShowPreview();
            }
        }
    }

    private void InvalidatePreview()
    {
        CancelPreview();
        _results = new Dictionary<NodeCard, NodeResult>();
        _previewError = null;
    }

    private void CancelPreview()
    {
        var request = _currentPreview;
        _currentPreview = null;
        request?.Cancel();
    }

    private void ShowPreview()
    {
        if (PreviewTitle is null)
            return;
        var node = LastSelectedNode;
        PreviewTitle.Text = node is null ? "Node output" : $"> {node.Definition.Name}";
        PreviewMessage.Text = _active?.SaveError ?? "";
        var result = node is null ? null : _results.GetValueOrDefault(node);
        if (!ReferenceEquals(_displayedPreviewPaths, result?.Files))
        {
            _displayedPreviewPaths = result?.Files;
            PreviewFiles.ItemsSource = _displayedPreviewPaths is { Count: > 0 } paths ? PreviewTree.Format(paths) : null;
        }
        if (_previewError is not null)
        {
            PreviewStatus.Text = "Preview unavailable";
            AppendMessage(_previewError);
            return;
        }
        if (node is null)
        {
            PreviewStatus.Text = "Select a node.";
            return;
        }
        if (result is null)
        {
            PreviewStatus.Text = _currentPreview is not null || _refresh.IsEnabled ? "Recalculating…" : "Choose Project → Run Preview. No files will be changed.";
            return;
        }
        PreviewStatus.Text = result.Error is not null ? "Preview unavailable" : result.Scalar is not null
            ? $"{node.VariableType}: {(result.Scalar.Length == 0 ? "\"\"" : result.Scalar)}" : result.Files.Count == 0
            ? "No matching files" : $"{result.Files.Count:N0} {(result.Files.Count == 1 ? "file" : "files")}";
        AppendMessage(result.Error ?? result.Warning);
    }

    private void AppendMessage(string? message)
    {
        if (!string.IsNullOrEmpty(message))
            PreviewMessage.Text = string.IsNullOrEmpty(PreviewMessage.Text) ? message : PreviewMessage.Text + "\n" + message;
    }

    private sealed class EditorCommand(Action<object?> execute, Predicate<object?>? canExecute = null) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;
        public void Execute(object? parameter) => execute(parameter);
    }
}